using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.Player.UI
{
    /// <summary>
    /// HVR Spatial OS 3D 影院极简播控主系统：
    /// - 极简暗色磨砂玻璃播控胶囊（大进度条 + 居中 5 颗核心播控 + 格式快捷胶囊 + 片库/3D设置入口）；
    /// - 下方统一挂载共享系统胶囊 Dock（主页/影院/3D/电脑 | 语音/透视/控制中心），与 vr-home 100% 融为一体；
    /// - 右下倾角挂载共享 HvrControlCenterPanel（快捷控制浮岛 + 二级 5 分类完整硬件设置）；
    /// - 统一响应空间鼠标「中键短按 = 全局显隐 UI / 中键长按 = 重居中 / 右键 = 收起抽屉」，纯享观影时指针自动淡隐。
    /// </summary>
    public sealed partial class VrPlayerControlBar : MonoBehaviour
    {
        private enum ActiveDrawer
        {
            None = 0,
            MediaBrowser = 1,
            ScreenSettings = 2
        }

        private const float CanvasWorldScale = 0.00122f;
        private const float OptimalReadingDistanceMeters = 1.56f;
        private const float AutoHideDelaySeconds = 6.0f;

        private IVrVideoBackend _backend;
        private VrVideoProjectionRig _projectionRig;
        private HvrCinemaPlayerController _controller;

        private IHvrInputService _inputService;
        private HvrPointerRaycaster _raycaster;
        private HvrLaserPointerView _laserView;
        private HvrDiagnosticsHud _diagHud;

        private GameObject _hudRigRoot;
        private HvrSweetSpotCanvasFollow _sweetSpotFollow;
        private GameObject _controlBarCanvasGo;
        private HvrCanvasFader _controlBarFader;
        private GameObject _drawerCanvasGo;
        private HvrCanvasFader _drawerFader;
        private GameObject _wakePillCanvasGo;
        private HvrCanvasFader _wakePillFader;
        private Text _wakePillText;

        private HvrUnifiedSystemDock _systemDock;
        private HvrControlCenterPanel _controlCenter;
        private VrMediaBrowserPanel _browserPanel;
        private VrScreenSettingsDrawer _settingsDrawer;

        private Text _titleText;
        private Text _toastText;
        private Text _currentTimeText;
        private Text _durationTimeText;

        private HvrGlassSlider _seekSlider;
        private HvrGlassSlider _volumeSlider;

        private HvrGlassTheme.GlassButtonRefs _btnFormatPill;
        private HvrGlassTheme.GlassButtonRefs _btnBrowser;
        private HvrGlassTheme.GlassButtonRefs _btnSettings;
        private HvrGlassTheme.GlassButtonRefs _btnPlayPause;
        private HvrGlassTheme.GlassButtonRefs _btnSpeed;
        private HvrGlassTheme.GlassButtonRefs _btnAbLoop;
        private HvrGlassTheme.GlassButtonRefs _btnSubtitle;
        private HvrGlassTheme.GlassButtonRefs _btnMute;

        private ActiveDrawer _activeDrawer = ActiveDrawer.None;
        private bool _isHudVisible = true;
        private bool _isTestPatternActive;
        private string _testPatternLabel = string.Empty;
        private VrVideoFormatGuess _lastGuess;
        private string _formatOriginLabel = "自动";

        private float _idleTimer;
        private float _toastRemainingSeconds;
        private float _wakePillRemainingSeconds;
        private float _uiRefreshTimer;

        public bool IsHudVisible => _isHudVisible;
        public bool HasOpenDrawer => _activeDrawer != ActiveDrawer.None || (_controlCenter != null && _controlCenter.IsOpen);
        public bool IsControlCenterOpen => _controlCenter != null && _controlCenter.IsOpen;

        public void Initialize(
            IVrVideoBackend backend,
            VrVideoProjectionRig projectionRig,
            HvrCinemaPlayerController controller)
        {
            _backend = backend;
            _projectionRig = projectionRig;
            _controller = controller;

            HvrServiceRegistry.TryResolve(out _inputService);
            HvrServiceRegistry.TryResolve(out _raycaster);
            HvrServiceRegistry.TryResolve(out _laserView);
            _diagHud = FindObjectOfType<HvrDiagnosticsHud>(true);

            BuildSpatialHudHierarchy();
            SetHudVisible(true, true);
            RefreshAllControls();
        }

        public void RebindBackend(IVrVideoBackend backend)
        {
            _backend = backend;
            RefreshAllControls();
        }

        public void RestoreLaserForExternalMode()
        {
            if (_laserView != null)
            {
                _laserView.PureCinemaAutoFadeCursor = false;
                _laserView.SuppressVisuals = false;
            }
            CloseDrawers();
            _controlCenter?.Close(immediate: true);
        }

        private void Update()
        {
            if (_hudRigRoot == null) return;

            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            if (_raycaster == null) HvrServiceRegistry.TryResolve(out _raycaster);
            if (_laserView == null) HvrServiceRegistry.TryResolve(out _laserView);

            UpdateLaserVisibilityForCinema();

            float dt = Time.unscaledDeltaTime;
            UpdateToastTimer(dt);
            UpdateWakePillTimer(dt);
            HandlePointerWakeAndUnifiedActions();
            UpdateAutoHideCountdown(dt);

            if (_isHudVisible)
            {
                _uiRefreshTimer += dt;
                if (_uiRefreshTimer >= 0.08f)
                {
                    _uiRefreshTimer = 0f;
                    RefreshDynamicPlaybackFields();
                }
            }
        }

        public void SetHudVisible(bool visible, bool snapToSweetSpot = true)
        {
            _isHudVisible = visible;
            _idleTimer = 0f;

            _controlBarFader?.SetVisible(visible);
            _systemDock?.SetVisible(visible);

            if (!visible)
            {
                _activeDrawer = ActiveDrawer.None;
                _controlCenter?.Close();
                SyncDrawerVisibility();
                ShowBriefWakeHint("沉浸观影中 · 短按中键显隐控制与设置 · 长按中键重居中");
            }
            else
            {
                HideWakeHintImmediate();
                SyncDrawerVisibility();
                if (snapToSweetSpot && _sweetSpotFollow != null)
                {
                    _sweetSpotFollow.SnapToViewImmediate();
                }
                RefreshAllControls();
            }
        }

        public void ToggleHud()
        {
            SetHudVisible(!_isHudVisible, true);
        }

        public void ToggleControlCenter()
        {
            if (!_isHudVisible)
            {
                SetHudVisible(true, true);
            }
            if (_activeDrawer != ActiveDrawer.None)
            {
                _activeDrawer = ActiveDrawer.None;
                SyncDrawerVisibility();
            }
            _controlCenter?.ToggleQuickIsland();
            ResetIdleTimer();
            RefreshDynamicPlaybackFields();
        }

        public void OpenControlCenterCategory(HvrSettingsCategory category)
        {
            if (!_isHudVisible)
            {
                SetHudVisible(true, true);
            }
            _activeDrawer = ActiveDrawer.None;
            SyncDrawerVisibility();
            _controlCenter?.OpenCategory(category);
            ResetIdleTimer();
            RefreshDynamicPlaybackFields();
        }

        public void OpenBinocularCalibrationWizard(int startStep = 0)
        {
            if (!_isHudVisible)
            {
                SetHudVisible(true, true);
            }
            _activeDrawer = ActiveDrawer.None;
            SyncDrawerVisibility();
            _controlCenter?.OpenBinocularCalibrationWizard(startStep);
            ResetIdleTimer();
            RefreshDynamicPlaybackFields();
        }

        public void SnapToSweetSpot(bool includePitch = false)
        {
            _sweetSpotFollow?.SnapToViewImmediate(includePitch);
        }

        public void ToggleBrowserDrawer()
        {
            if (!_isHudVisible) SetHudVisible(true, true);
            _controlCenter?.Close();

            _activeDrawer = _activeDrawer == ActiveDrawer.MediaBrowser
                ? ActiveDrawer.None
                : ActiveDrawer.MediaBrowser;

            if (_activeDrawer == ActiveDrawer.MediaBrowser)
            {
                _browserPanel?.RefreshCurrentView();
            }

            SyncDrawerVisibility();
            ResetIdleTimer();
        }

        public void OpenBrowserDrawerExplicit()
        {
            if (!_isHudVisible) SetHudVisible(true, true);
            _controlCenter?.Close();
            _activeDrawer = ActiveDrawer.MediaBrowser;
            _browserPanel?.RefreshCurrentView();
            SyncDrawerVisibility();
            ResetIdleTimer();
        }

        public void OpenSettingsDrawerExplicit()
        {
            if (!_isHudVisible) SetHudVisible(true, true);
            _controlCenter?.Close();
            _activeDrawer = ActiveDrawer.ScreenSettings;
            _settingsDrawer?.SyncFromRig();
            SyncDrawerVisibility();
            ResetIdleTimer();
        }

        public void ToggleSettingsDrawer()
        {
            if (!_isHudVisible) SetHudVisible(true, true);
            _controlCenter?.Close();

            _activeDrawer = _activeDrawer == ActiveDrawer.ScreenSettings
                ? ActiveDrawer.None
                : ActiveDrawer.ScreenSettings;

            if (_activeDrawer == ActiveDrawer.ScreenSettings)
            {
                _settingsDrawer?.SyncFromRig();
            }

            SyncDrawerVisibility();
            ResetIdleTimer();
        }

        public void CloseDrawers()
        {
            _activeDrawer = ActiveDrawer.None;
            _controlCenter?.Close();
            SyncDrawerVisibility();
            ResetIdleTimer();
        }

        public void ShowStatusToast(string message, bool isError = false, float durationSeconds = 3.2f)
        {
            if (_toastText == null) return;
            _toastText.text = message ?? string.Empty;
            _toastText.color = isError ? HvrGlassTheme.StatusDanger : HvrGlassTheme.TextPrimary;
            _toastText.gameObject.SetActive(!string.IsNullOrEmpty(message));
            _toastRemainingSeconds = durationSeconds;
        }

        public void NotifyFormatUpdated(VrVideoFormatGuess guess, string originLabel)
        {
            _lastGuess = guess;
            _formatOriginLabel = string.IsNullOrEmpty(originLabel) ? "自动" : originLabel;
            RefreshAllControls();
        }

        public void NotifyTestPatternActive(bool active, string label)
        {
            _isTestPatternActive = active;
            _testPatternLabel = label ?? string.Empty;
            RefreshAllControls();
        }

        public void ResetIdleTimer()
        {
            _idleTimer = 0f;
        }

        public void RefreshAllControls()
        {
            RefreshDynamicPlaybackFields();
            RefreshFormatPill();
            _settingsDrawer?.SyncFromRig();
            _controlCenter?.RefreshFromHost();
        }

        private void HandlePointerWakeAndUnifiedActions()
        {
            if (_inputService == null) return;

            HvrPointerState pointer = _inputService.PrimaryPointer;
            bool hittingAnyUi = _raycaster != null && _raycaster.IsExternalUiHovered;

            // 1. 全局统一中键语义：短按 (<0.42s) 显隐 HUD，长按 (>=0.42s) 冰蓝光环重居中
            if (pointer.ToggleHudTriggered)
            {
                ToggleHud();
                return;
            }

            if (pointer.RecenterTriggered)
            {
                HvrUiAudioFeedback.PlayRecenter();
                _controller?.TriggerRecenter();
                return;
            }

            // 2. 右键在 3D 影院中作为自然返回键：仅在实际按下右键瞬间关闭打开的抽屉/控制中心
            if (pointer.IsRightClickNative && pointer.SecondaryDown && HasOpenDrawer)
            {
                CloseDrawers();
                return;
            }

            // 3. 纯享观影下点击空白处唤出播控，或播控显示时点击空白处隐去
            if (!_isHudVisible)
            {
                if (pointer.SelectDown && !hittingAnyUi)
                {
                    SetHudVisible(true, true);
                }
            }
            else
            {
                bool isAnyDragging = (_seekSlider != null && _seekSlider.IsDragging) ||
                                     (_volumeSlider != null && _volumeSlider.IsDragging) ||
                                     (_settingsDrawer != null && _settingsDrawer.IsAnySliderDragging) ||
                                     (_controlCenter != null && _controlCenter.IsAnySliderDragging);

                if (pointer.SelectDown && !hittingAnyUi && !isAnyDragging &&
                    !HasOpenDrawer &&
                    _backend != null && _backend.IsPlaying)
                {
                    SetHudVisible(false, false);
                }
            }
        }

        private void UpdateLaserVisibilityForCinema()
        {
            if (_laserView == null) return;

            bool diagVisible = _diagHud != null && _diagHud.IsHudVisible;
            bool pureCinema = !_isHudVisible && !diagVisible;
            _laserView.PureCinemaAutoFadeCursor = pureCinema;
            _laserView.SuppressVisuals = false;
        }

        private void UpdateAutoHideCountdown(float dt)
        {
            if (!_isHudVisible) return;

            bool isPlayingVideo = _backend != null && _backend.IsPlaying;
            bool isInteracting = (_raycaster != null && _raycaster.IsExternalUiHovered) ||
                                 (_seekSlider != null && _seekSlider.IsDragging) ||
                                 (_volumeSlider != null && _volumeSlider.IsDragging) ||
                                 (_settingsDrawer != null && _settingsDrawer.IsAnySliderDragging) ||
                                 (_controlCenter != null && _controlCenter.IsAnySliderDragging);

            if (!isPlayingVideo || HasOpenDrawer || isInteracting)
            {
                _idleTimer = 0f;
                return;
            }

            _idleTimer += dt;
            if (_idleTimer >= AutoHideDelaySeconds)
            {
                SetHudVisible(false, false);
            }
        }

        private void UpdateToastTimer(float dt)
        {
            if (_toastRemainingSeconds > 0f)
            {
                _toastRemainingSeconds -= dt;
                if (_toastRemainingSeconds <= 0f && _toastText != null)
                {
                    _toastText.gameObject.SetActive(false);
                }
            }
        }

        private void UpdateWakePillTimer(float dt)
        {
            if (_wakePillRemainingSeconds > 0f)
            {
                _wakePillRemainingSeconds -= dt;
                if (_wakePillRemainingSeconds <= 0f)
                {
                    HideWakeHintImmediate();
                }
            }
        }

        private void ShowBriefWakeHint(string msg)
        {
            if (_wakePillFader == null || _wakePillText == null) return;
            _wakePillText.text = msg;
            _wakePillFader.SetVisible(true);
            _wakePillRemainingSeconds = 2.6f;
        }

        private void HideWakeHintImmediate()
        {
            _wakePillRemainingSeconds = 0f;
            _wakePillFader?.SetVisible(false, immediate: true);
        }

        private void RefreshDynamicPlaybackFields()
        {
            if (_backend == null) return;

            if (_titleText != null)
            {
                if (_isTestPatternActive)
                {
                    _titleText.text = $"{_testPatternLabel}";
                }
                else
                {
                    string playlistTag = _controller != null && _controller.Playlist != null && _controller.Playlist.HasPlaylist
                        ? $"[{_controller.Playlist.BuildPositionBadge()}] "
                        : string.Empty;
                    string resTag = (_backend.VideoWidth > 0 && _backend.VideoHeight > 0)
                        ? $"  ·  {_backend.VideoWidth}×{_backend.VideoHeight}"
                        : string.Empty;
                    string title = string.IsNullOrEmpty(_backend.DisplayTitle) ? "未加载视频 · 点【片库】选片" : _backend.DisplayTitle;
                    _titleText.text = $"{playlistTag}{TrimTitle(title, 32)}{resTag}";
                }
            }

            if (_btnPlayPause != null)
            {
                bool playing = _backend.IsPlaying;
                _btnPlayPause.SetIcon(playing ? HvrIconKind.Pause : HvrIconKind.Play);
                _btnPlayPause.SetSelected(playing);
            }

            double duration = _backend.DurationSeconds;
            double current = _backend.CurrentTimeSeconds;

            if (_seekSlider != null && !_seekSlider.IsDragging)
            {
                _seekSlider.SetNormalizedWithoutNotify(_backend.NormalizedProgress);
            }

            if (_currentTimeText != null)
            {
                double displayTime = (_seekSlider != null && _seekSlider.IsDragging && duration > 0.0)
                    ? _seekSlider.NormalizedValue * duration
                    : current;
                _currentTimeText.text = VrUiStyle.FormatTime(displayTime);
            }

            if (_durationTimeText != null)
            {
                _durationTimeText.text = VrUiStyle.FormatTime(duration);
            }

            if (_volumeSlider != null && !_volumeSlider.IsDragging)
            {
                _volumeSlider.SetValueWithoutNotify(_backend.IsMuted ? 0f : _backend.Volume);
            }

            if (_btnMute != null)
            {
                _btnMute.SetIcon(_backend.IsMuted || _backend.Volume < 0.01f ? HvrIconKind.VolumeMute : HvrIconKind.Volume);
                _btnMute.SetSelected(_backend.IsMuted);
            }

            if (_btnSpeed != null)
            {
                _btnSpeed.SetLabel($"{_backend.PlaybackSpeed:0.##}x");
                _btnSpeed.SetSelected(Mathf.Abs(_backend.PlaybackSpeed - 1f) > 0.01f);
            }

            if (_btnAbLoop != null && _controller != null && _controller.Playlist != null)
            {
                switch (_controller.Playlist.AbLoopState)
                {
                    case VrAbLoopState.PointASet:
                        _btnAbLoop.SetLabel("A点");
                        _btnAbLoop.SetSelected(true);
                        break;
                    case VrAbLoopState.Active:
                        _btnAbLoop.SetLabel("A-B");
                        _btnAbLoop.SetSelected(true);
                        break;
                    default:
                        _btnAbLoop.SetLabel("A-B");
                        _btnAbLoop.SetSelected(false);
                        break;
                }
            }

            if (_btnSubtitle != null && _controller != null)
            {
                bool hasSub = _controller.HasLoadedSubtitles;
                bool enabled = _controller.AreSubtitlesEnabled;
                _btnSubtitle.SetLabel(hasSub ? (enabled ? "字幕" : "无字") : "字幕");
                _btnSubtitle.SetSelected(hasSub && enabled);
            }

            if (_systemDock != null && _controller != null)
            {
                _systemDock.SyncSystemStates(
                    _controller.IsVoiceListening,
                    _controller.ActivePassthroughMode,
                    IsControlCenterOpen);
            }
        }

        private void RefreshFormatPill()
        {
            if (_projectionRig == null || _btnFormatPill == null) return;

            VrProjectionMode proj = _projectionRig.ProjectionMode;
            VrStereoMode stereo = _projectionRig.StereoMode;
            string modeTag = $"{VrVideoFormatGuess.FormatProjectionShort(proj)} · {VrVideoFormatGuess.FormatStereoShort(stereo)}";
            if (_projectionRig.SwapEyes && stereo != VrStereoMode.Mono) modeTag += "·RL";
            if (_projectionRig.StereoEyeOverride != VrStereoEyeOverride.AutoXrStereo) modeTag += "·单眼";

            _btnFormatPill.SetLabel($"{modeTag} ▾");
            _btnFormatPill.SetSelected(_activeDrawer == ActiveDrawer.ScreenSettings || proj != VrProjectionMode.Flat2D);
        }

        private void SyncDrawerVisibility()
        {
            bool anyDrawer = _isHudVisible && _activeDrawer != ActiveDrawer.None;
            _drawerFader?.SetVisible(anyDrawer);

            if (_browserPanel != null)
            {
                _browserPanel.gameObject.SetActive(_activeDrawer == ActiveDrawer.MediaBrowser);
            }

            if (_settingsDrawer != null)
            {
                _settingsDrawer.gameObject.SetActive(_activeDrawer == ActiveDrawer.ScreenSettings);
            }

            _btnBrowser?.SetSelected(_activeDrawer == ActiveDrawer.MediaBrowser);
            _btnSettings?.SetSelected(_activeDrawer == ActiveDrawer.ScreenSettings);
            SyncControlBarOcclusionState();
            RefreshFormatPill();
        }

        private void SyncControlBarOcclusionState()
        {
            if (_controlBarFader == null) return;
            // 当全量设置或双目黄金标定向导打开时，柔和收起底层播控栏避免文字重影透出；关闭后自动恢复
            bool hideBarForModal = _controlCenter != null &&
                                   (_controlCenter.CurrentViewState == HvrControlCenterPanel.ViewState.FullSettings ||
                                    _controlCenter.IsCalibrationWizardOpen);
            _controlBarFader.SetVisible(_isHudVisible && !hideBarForModal);
        }

    }
}
