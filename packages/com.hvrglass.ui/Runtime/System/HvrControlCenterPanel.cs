using System;
using System.Collections.Generic;
using HvrGlass.Core;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// HVR Spatial OS 全局统一控制中心（vr-home 与 vr-player 100% 共用同一组件）：
    /// - 一级「快捷控制浮岛（Control Island）」：停靠于画面右下方，绝不遮挡画面正中，仅呈现 4 场景磁贴 + 2 高频滑块 + 4 底部轻胶囊；
    /// - 二级「完整分级设置（Full Settings）」：左侧 5 分类栏 + 右侧极简基础项 + 可折叠「高级微调 ▾」，全部 30+ 能力 0 删减；
    /// - 支持「双眼同步 / 左右眼独立」近视度数切换、拖动滑块自动触发 16% 幽灵透视模式，以及仅进入硬件标定页才显现 6DoF 空间晶格。
    /// </summary>
    public sealed class HvrControlCenterPanel : MonoBehaviour
    {
        public enum ViewState
        {
            Closed = 0,
            QuickIsland = 1,
            FullSettings = 2
        }

        private IHvrControlCenterHost _host;
        private ViewState _viewState = ViewState.Closed;
        private HvrSettingsCategory _activeCategory = HvrSettingsCategory.DisplayComfort;

        private GameObject _islandCanvasGo;
        private HvrCanvasFader _islandFader;
        private HvrStaggeredRevealGroup _islandReveal;

        private GameObject _fullCanvasGo;
        private HvrCanvasFader _fullFader;
        private HvrSlidingPillIndicator _catIndicator;
        private bool _catIndicatorSnapped;
        private HvrBinocularCalibrationWizard _calWizard;

        // Level 1: Control Island refs
        private HvrGlassToggleTile _tileLights;
        private HvrGlassToggleTile _tilePassthrough;
        private HvrGlassToggleTile _tileRecline;
        private HvrGlassToggleTile _tileWakeWord;
        private HvrGlassSlider _islandBrightSlider;
        private Text _islandBrightVal;
        private HvrGlassSlider _islandSecondSlider;
        private Text _islandSecondTitle;
        private Text _islandSecondVal;

        // Level 2: Category rail + Panes
        private readonly Dictionary<HvrSettingsCategory, HvrGlassTheme.GlassButtonRefs> _catButtons =
            new Dictionary<HvrSettingsCategory, HvrGlassTheme.GlassButtonRefs>();
        private readonly Dictionary<HvrSettingsCategory, GameObject> _catPanes =
            new Dictionary<HvrSettingsCategory, GameObject>();

        // Display & Comfort Pane refs
        private HvrGlassSlider _setBrightSlider;
        private Text _setBrightVal;
        private HvrGlassSlider _setSharpSlider;
        private Text _setSharpVal;
        private HvrGlassTheme.GlassButtonRefs _btnDiopterModeToggle;
        private GameObject _diopterSyncGroup;
        private HvrGlassSlider _diopterSyncSlider;
        private Text _diopterSyncVal;
        private GameObject _diopterSplitGroup;
        private HvrGlassSlider _diopterLeftSlider;
        private Text _diopterLeftVal;
        private HvrGlassSlider _diopterRightSlider;
        private Text _diopterRightVal;
        private HvrGlassSlider _contrastSlider;
        private Text _contrastVal;
        private HvrGlassSlider _saturationSlider;
        private Text _saturationVal;
        private HvrGlassSlider _gammaSlider;
        private Text _gammaVal;

        // Screen & Space Pane refs
        private HvrGlassSlider _distSlider;
        private Text _distVal;
        private HvrGlassTheme.GlassButtonRefs _btnCurveFlat;
        private HvrGlassTheme.GlassButtonRefs _btnCurveMild;
        private HvrGlassTheme.GlassButtonRefs _btnCurveWrap;
        private HvrGlassTheme.GlassButtonRefs _btnEnvLounge;
        private HvrGlassTheme.GlassButtonRefs _btnEnvStars;
        private HvrGlassTheme.GlassButtonRefs _btnEnvBlack;
        private HvrGlassSlider _webZoomSlider;
        private Text _webZoomVal;
        private HvrGlassSlider _pitchSlider;
        private Text _pitchVal;
        private HvrGlassSlider _rollSlider;
        private Text _rollVal;
        private HvrGlassSlider _domeZoomSlider;
        private Text _domeZoomVal;
        private HvrGlassSlider _fisheyeFovSlider;
        private Text _fisheyeFovVal;

        // Stereo 3D Pane refs
        private readonly HvrGlassTheme.GlassButtonRefs[] _projBtns = new HvrGlassTheme.GlassButtonRefs[5];
        private readonly HvrGlassTheme.GlassButtonRefs[] _stereoBtns = new HvrGlassTheme.GlassButtonRefs[3];
        private HvrGlassTheme.GlassButtonRefs _btnAutofocus;
        private HvrGlassTheme.GlassButtonRefs _btnSingleEye;
        private HvrGlassTheme.GlassButtonRefs _btnSwapEyes;
        private HvrGlassSlider _convSlider;
        private Text _convVal;
        private HvrGlassSlider _vertAlignSlider;
        private Text _vertAlignVal;

        // Voice & AI Pane refs
        private HvrGlassTheme.GlassButtonRefs _btnVoiceWake;
        private HvrGlassTheme.GlassButtonRefs _btnVoiceSilent;
        private HvrGlassTheme.GlassButtonRefs _btnVoiceSpoken;
        private HvrGlassTheme.GlassButtonRefs _btnKbBarMode;
        private HvrGlassTheme.GlassButtonRefs _btnKbAutoMode;
        private HvrGlassTheme.GlassButtonRefs _btnUiAudio;
        private Text _aiStatusText;

        // Hardware & Calibration Pane refs
        private HvrGlassSlider _renderScaleSlider;
        private Text _renderScaleVal;
        private HvrGlassSlider _ipdSlider;
        private Text _ipdVal;
        private HvrGlassTheme.GlassButtonRefs _btnDistortion;
        private HvrGlassTheme.GlassButtonRefs _btnControllerHaptics;
        private HvrGlassTheme.GlassButtonRefs _btnVioQuick;
        private HvrGlassTheme.GlassButtonRefs _btnVio6Dof;
        private HvrGlassSlider _k1Slider;
        private Text _k1Val;
        private HvrGlassSlider _lensXSlider;
        private Text _lensXVal;
        private HvrGlassSlider _lensYSlider;
        private Text _lensYVal;
        private HvrGlassSlider _mountPitchSlider;
        private Text _mountPitchVal;
        private HvrGlassSlider _mountRollSlider;
        private Text _mountRollVal;
        private Text _telemetrySummaryText;

        private float _liveRefreshTimer;
        private bool _isAnySliderDragging;
        private HvrControlCenterSnapshot _lastSnap;

        public ViewState CurrentViewState => _viewState;
        public HvrSettingsCategory ActiveCategory => _activeCategory;
        public bool IsCalibrationWizardOpen => _calWizard != null && _calWizard.IsOpen;
        public bool IsOpen => _viewState != ViewState.Closed || IsCalibrationWizardOpen;
        public bool IsAnySliderDragging => _isAnySliderDragging;

        public event Action<ViewState> OnViewStateChanged;

        public static HvrControlCenterPanel Create(Transform parent, IHvrControlCenterHost host, float worldScale = 0.00124f)
        {
            var rootGo = new GameObject("HvrControlCenterRoot");
            rootGo.transform.SetParent(parent, false);

            var panel = rootGo.AddComponent<HvrControlCenterPanel>();
            panel._host = host;
            panel.BuildQuickIsland(worldScale);
            panel.BuildFullSettings(worldScale);
            panel._calWizard = HvrBinocularCalibrationWizard.Create(rootGo.transform);
            panel._calWizard.OnOpticsChanged += panel.RefreshFromHost;
            panel._calWizard.OnClosed += () => panel.OnViewStateChanged?.Invoke(panel._viewState);
            panel.SetViewState(ViewState.Closed, immediate: true);
            return panel;
        }

        public void OpenBinocularCalibrationWizard(int startStep = 0)
        {
            _viewState = ViewState.Closed;
            _islandFader?.SetVisible(false, immediate: false);
            _fullFader?.SetVisible(false, immediate: false);
            _host?.SetCalibrationBeaconVisible(false);
            _calWizard?.Open(startStep);
            OnViewStateChanged?.Invoke(_viewState);
        }

        public void SetViewState(ViewState next, bool immediate = false)
        {
            if (next != ViewState.Closed && _calWizard != null && _calWizard.IsOpen)
            {
                _calWizard.Close(immediate: true);
            }
            ViewState prev = _viewState;
            _viewState = next;
            _islandFader?.SetVisible(next == ViewState.QuickIsland, immediate);
            _fullFader?.SetVisible(next == ViewState.FullSettings, immediate);
            if (next == ViewState.QuickIsland && prev != ViewState.QuickIsland)
            {
                if (immediate) _islandReveal?.RevealImmediate();
                else _islandReveal?.PlayReveal(0.22f);
            }

            bool showCalBeacon = next == ViewState.FullSettings && _activeCategory == HvrSettingsCategory.HardwareCalibration;
            _host?.SetCalibrationBeaconVisible(showCalBeacon);

            if (next != ViewState.Closed)
            {
                RefreshFromHost();
            }

            OnViewStateChanged?.Invoke(next);
        }

        public void ToggleQuickIsland()
        {
            if (IsCalibrationWizardOpen)
            {
                _calWizard.Close();
                return;
            }
            SetViewState(_viewState == ViewState.Closed ? ViewState.QuickIsland : ViewState.Closed);
        }

        public void OpenCategory(HvrSettingsCategory category)
        {
            SwitchCategory(category);
            SetViewState(ViewState.FullSettings);
        }

        public void Close(bool immediate = false)
        {
            _calWizard?.Close(immediate);
            SetViewState(ViewState.Closed, immediate);
        }

        private void Update()
        {
            if (_viewState == ViewState.Closed) return;
            _liveRefreshTimer += Time.unscaledDeltaTime;
            if (_liveRefreshTimer >= 0.35f)
            {
                _liveRefreshTimer = 0f;
                RefreshFromHost();
            }
        }

        public void RefreshFromHost()
        {
            if (_host == null) return;
            HvrControlCenterSnapshot s = _host.CaptureControlCenterSnapshot();
            _lastSnap = s;

            // Level 1 Island
            _tileLights?.SetState(s.LightsOut, s.LightsOut ? "已熄灯 · 纯黑" : "柔光影院");
            string ptSub = s.PassthroughMode == HvrPassthroughMode.FullStereo
                ? "全景 3D"
                : (s.PassthroughMode == HvrPassthroughMode.DeskPortal ? "低头桌窗" : "已关闭");
            _tilePassthrough?.SetState(s.PassthroughMode != HvrPassthroughMode.Off, ptSub);
            _tileRecline?.SetState(
                s.ReclinedMode,
                s.ReclinedMode ? (s.BareGlasses166g ? "166g 天花板" : "天花板仰看") : (s.BareGlasses166g ? "166g 裸镜" : "坐姿水平"));
            _tileWakeWord?.SetState(s.WakeWordEnabled, s.WakeWordEnabled ? "小艺常驻开" : "仅按键唤醒");

            if (_islandBrightSlider != null && !_islandBrightSlider.IsDragging)
            {
                _islandBrightSlider.SetValueWithoutNotify(s.Brightness);
                _islandBrightVal.text = $"{Mathf.RoundToInt(s.Brightness * 100f)}%";
            }

            if (_islandSecondSlider != null && !_islandSecondSlider.IsDragging)
            {
                if (s.IsPlayerContext)
                {
                    _islandSecondTitle.text = "影院音量";
                    _islandSecondSlider.SetNormalizedWithoutNotify(s.Volume01);
                    _islandSecondVal.text = $"{Mathf.RoundToInt(s.Volume01 * 100f)}%";
                }
                else
                {
                    _islandSecondTitle.text = "巨幕距离";
                    float normDist = Mathf.InverseLerp(1.50f, 4.60f, s.ScreenDistanceM);
                    _islandSecondSlider.SetNormalizedWithoutNotify(normDist);
                    _islandSecondVal.text = $"{s.ScreenDistanceM:F2} m";
                }
            }

            // Level 2: Display & Comfort
            if (_setBrightSlider != null && !_setBrightSlider.IsDragging)
            {
                _setBrightSlider.SetValueWithoutNotify(s.Brightness);
                _setBrightVal.text = $"{Mathf.RoundToInt(s.Brightness * 100f)}%";
            }
            if (_setSharpSlider != null && !_setSharpSlider.IsDragging)
            {
                _setSharpSlider.SetValueWithoutNotify(s.Sharpness01);
                _setSharpVal.text = $"{Mathf.RoundToInt(s.Sharpness01 * 100f)}%";
            }

            bool syncDiopter = HvrUiPreferences.SyncBothEyesDiopter;
            if (_diopterSyncGroup != null) _diopterSyncGroup.SetActive(syncDiopter);
            if (_diopterSplitGroup != null) _diopterSplitGroup.SetActive(!syncDiopter);
            _btnDiopterModeToggle?.SetLabel(syncDiopter ? "左右眼独立" : "双眼同步");

            if (_diopterSyncSlider != null && !_diopterSyncSlider.IsDragging)
            {
                float avg = Mathf.Round((s.LeftDiopterDeg + s.RightDiopterDeg) * 0.5f / 5f) * 5f;
                _diopterSyncSlider.SetValueWithoutNotify(avg);
                _diopterSyncVal.text = FormatDiopter(avg);
            }
            if (_diopterLeftSlider != null && !_diopterLeftSlider.IsDragging)
            {
                _diopterLeftSlider.SetValueWithoutNotify(s.LeftDiopterDeg);
                _diopterLeftVal.text = FormatDiopter(s.LeftDiopterDeg);
            }
            if (_diopterRightSlider != null && !_diopterRightSlider.IsDragging)
            {
                _diopterRightSlider.SetValueWithoutNotify(s.RightDiopterDeg);
                _diopterRightVal.text = FormatDiopter(s.RightDiopterDeg);
            }
            if (_contrastSlider != null && !_contrastSlider.IsDragging)
            {
                _contrastSlider.SetValueWithoutNotify(s.Contrast);
                _contrastVal.text = $"{s.Contrast:F2}";
            }
            if (_saturationSlider != null && !_saturationSlider.IsDragging)
            {
                _saturationSlider.SetValueWithoutNotify(s.Saturation);
                _saturationVal.text = $"{s.Saturation:F2}";
            }
            if (_gammaSlider != null && !_gammaSlider.IsDragging)
            {
                _gammaSlider.SetValueWithoutNotify(s.Gamma);
                _gammaVal.text = $"{s.Gamma:F2}";
            }

            // Screen & Space
            if (_distSlider != null && !_distSlider.IsDragging)
            {
                _distSlider.SetValueWithoutNotify(Mathf.Clamp(s.ScreenDistanceM, 1.50f, 6.0f));
                _distVal.text = $"{s.ScreenDistanceM:F2} m";
            }
            _btnCurveFlat?.SetSelected(s.ScreenCurvatureDeg < 2f);
            _btnCurveMild?.SetSelected(s.ScreenCurvatureDeg >= 2f && s.ScreenCurvatureDeg < 34f);
            _btnCurveWrap?.SetSelected(s.ScreenCurvatureDeg >= 34f);

            HvrEnvironmentTheme env = HvrUiPreferences.EnvironmentTheme;
            _btnEnvLounge?.SetSelected(env == HvrEnvironmentTheme.DarkCinemaGlow);
            _btnEnvStars?.SetSelected(env == HvrEnvironmentTheme.StarryVoid);
            _btnEnvBlack?.SetSelected(env == HvrEnvironmentTheme.PureBlack);

            if (_webZoomSlider != null && !_webZoomSlider.IsDragging)
            {
                _webZoomSlider.SetValueWithoutNotify(s.WebZoomPercent > 0 ? s.WebZoomPercent : 155);
                _webZoomVal.text = $"{(s.WebZoomPercent > 0 ? s.WebZoomPercent : 155)}%";
            }
            if (_pitchSlider != null && !_pitchSlider.IsDragging)
            {
                _pitchSlider.SetValueWithoutNotify(s.PitchOffsetDeg);
                _pitchVal.text = $"{s.PitchOffsetDeg:+0;-0;0}°";
            }
            if (_rollSlider != null && !_rollSlider.IsDragging)
            {
                _rollSlider.SetValueWithoutNotify(s.RollOffsetDeg);
                _rollVal.text = $"{s.RollOffsetDeg:+0.0;-0.0;0.0}°";
            }
            if (_domeZoomSlider != null && !_domeZoomSlider.IsDragging)
            {
                _domeZoomSlider.SetValueWithoutNotify(s.DomeZoom > 0.1f ? s.DomeZoom : 1.0f);
                _domeZoomVal.text = $"{(s.DomeZoom > 0.1f ? s.DomeZoom : 1.0f):F2}x";
            }
            if (_fisheyeFovSlider != null && !_fisheyeFovSlider.IsDragging)
            {
                _fisheyeFovSlider.SetValueWithoutNotify(s.FisheyeFovDeg > 100f ? s.FisheyeFovDeg : 180f);
                _fisheyeFovVal.text = $"{(s.FisheyeFovDeg > 100f ? s.FisheyeFovDeg : 180f):F0}°";
            }

            // Stereo 3D
            for (int i = 0; i < _projBtns.Length; i++) _projBtns[i]?.SetSelected(s.ProjectionModeIndex == i);
            for (int i = 0; i < _stereoBtns.Length; i++) _stereoBtns[i]?.SetSelected(s.StereoModeIndex == i);
            _btnAutofocus?.SetSelected(s.AutofocusEnabled);
            _btnSingleEye?.SetSelected(s.SingleEyeMode);
            _btnSwapEyes?.SetSelected(s.SwapEyes);
            _btnSwapEyes?.SetLabel(s.SwapEyes ? "眼序: R/L" : "眼序: L/R");
            if (_convSlider != null && !_convSlider.IsDragging)
            {
                _convSlider.SetValueWithoutNotify(s.ConvergenceDeg);
                _convVal.text = $"{s.ConvergenceDeg:+0.0;-0.0;0.0}°";
            }
            if (_vertAlignSlider != null && !_vertAlignSlider.IsDragging)
            {
                _vertAlignSlider.SetValueWithoutNotify(s.VerticalAlignDeg);
                _vertAlignVal.text = $"{s.VerticalAlignDeg:+0.0;-0.0;0.0}°";
            }

            // Voice & AI
            _btnVoiceWake?.SetSelected(s.WakeWordEnabled);
            _btnVoiceWake?.SetLabel(s.WakeWordEnabled ? "常驻唤醒：开" : "常驻唤醒：关");
            _btnVoiceSilent?.SetSelected(HvrUiPreferences.IsImmersiveSilentVoice);
            _btnVoiceSpoken?.SetSelected(!HvrUiPreferences.IsImmersiveSilentVoice);
            _btnKbBarMode?.SetSelected(!HvrUiPreferences.AutoPopupVirtualKeyboard);
            _btnKbAutoMode?.SetSelected(HvrUiPreferences.AutoPopupVirtualKeyboard);
            _btnUiAudio?.SetSelected(HvrUiPreferences.UiAudioEnabled);
            _btnUiAudio?.SetLabel(HvrUiPreferences.UiAudioEnabled ? "空间音效：开" : "空间音效：关");
            if (_aiStatusText != null)
            {
                _aiStatusText.text = string.IsNullOrEmpty(s.AiStatusSummary)
                    ? (s.AiConfigured ? "云端多模态 AI 已就绪" : "尚未填入 API Key（点击右侧配置）")
                    : s.AiStatusSummary;
            }

            // Hardware & Calibration
            if (_renderScaleSlider != null && !_renderScaleSlider.IsDragging)
            {
                float rs = s.EyeRenderScale >= 0.8f ? s.EyeRenderScale : 1.80f;
                _renderScaleSlider.SetValueWithoutNotify(rs);
                _renderScaleVal.text = $"{rs:F2}x ({Mathf.RoundToInt(1600f * rs)}px)";
            }
            if (_ipdSlider != null && !_ipdSlider.IsDragging)
            {
                float ipd = s.IpdMm >= 50f ? s.IpdMm : 64f;
                _ipdSlider.SetValueWithoutNotify(ipd);
                _ipdVal.text = $"{ipd:F1} mm";
            }
            _btnDistortion?.SetSelected(s.DistortionEnabled);
            _btnDistortion?.SetLabel(s.DistortionEnabled ? "短焦反畸变：开" : "直通锐利：开");
            _btnControllerHaptics?.SetSelected(s.ControllerHapticsEnabled);
            _btnControllerHaptics?.SetLabel(s.ControllerHapticsEnabled ? "手柄震动：开" : "手柄震动：关");
            _btnVioQuick?.SetSelected(s.StereoVio6DofEnabled);
            _btnVioQuick?.SetLabel(s.StereoVio6DofEnabled ? "6DoF VIO：开" : "纯 3DoF IMU");
            _btnVio6Dof?.SetSelected(s.StereoVio6DofEnabled);
            _btnVio6Dof?.SetLabel(s.StereoVio6DofEnabled ? "6DoF VIO：开" : "纯 3DoF IMU");
            if (_k1Slider != null && !_k1Slider.IsDragging)
            {
                _k1Slider.SetValueWithoutNotify(s.DistortionK1);
                _k1Val.text = $"{s.DistortionK1:F3}";
            }
            if (_lensXSlider != null && !_lensXSlider.IsDragging)
            {
                _lensXSlider.SetValueWithoutNotify(s.LensCenterX);
                _lensXVal.text = $"{s.LensCenterX:+0.000;-0.000;0.000}";
            }
            if (_lensYSlider != null && !_lensYSlider.IsDragging)
            {
                _lensYSlider.SetValueWithoutNotify(s.LensCenterY);
                _lensYVal.text = $"{s.LensCenterY:+0.000;-0.000;0.000}";
            }
            if (_mountPitchSlider != null && !_mountPitchSlider.IsDragging)
            {
                _mountPitchSlider.SetValueWithoutNotify(s.MountPitchDeg);
                _mountPitchVal.text = $"{s.MountPitchDeg:+0.0;-0.0;0.0}°";
            }
            if (_mountRollSlider != null && !_mountRollSlider.IsDragging)
            {
                _mountRollSlider.SetValueWithoutNotify(s.MountRollDeg);
                _mountRollVal.text = $"{s.MountRollDeg:+0.0;-0.0;0.0}°";
            }
            if (_telemetrySummaryText != null)
            {
                _telemetrySummaryText.text = string.IsNullOrEmpty(s.TelemetrySummary)
                    ? "驱动遥测待机中（支持无头显桌面调试）"
                    : s.TelemetrySummary;
            }
        }

        private void HandleSliderGhostState(bool dragging)
        {
            _isAnySliderDragging = dragging;
            _islandFader?.SetGhostTransparent(dragging);
            _fullFader?.SetGhostTransparent(dragging);
        }

        private void SwitchCategory(HvrSettingsCategory cat)
        {
            _activeCategory = cat;
            foreach (var kv in _catButtons) kv.Value?.SetSelected(kv.Key == cat);
            foreach (var kv in _catPanes) if (kv.Value != null) kv.Value.SetActive(kv.Key == cat);
            if (_catIndicator != null && _catButtons.TryGetValue(cat, out var activeBtn) && activeBtn != null)
            {
                _catIndicator.MoveTo(activeBtn.Rect, immediate: !_catIndicatorSnapped);
                _catIndicatorSnapped = true;
            }

            bool showBeacon = _viewState == ViewState.FullSettings && cat == HvrSettingsCategory.HardwareCalibration;
            _host?.SetCalibrationBeaconVisible(showBeacon);
            RefreshFromHost();
        }

        private void BuildQuickIsland(float worldScale)
        {
            _islandCanvasGo = new GameObject("HvrControlIslandCanvas");
            _islandCanvasGo.transform.SetParent(transform, false);
            // Dock cleanly to the upper-right angled 11 deg inward (zero overlap with center video, ControlBar, or Dock!)
            _islandCanvasGo.transform.localPosition = new Vector3(0.49f, 0.06f, -0.28f);
            _islandCanvasGo.transform.localRotation = Quaternion.Euler(-2f, 11f, 0f);

            var canvas = _islandCanvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 40;
            _islandCanvasGo.AddComponent<CanvasScaler>().dynamicPixelsPerUnit = 4.0f;
            _islandCanvasGo.AddComponent<GraphicRaycaster>();
            _islandCanvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = _islandCanvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(396f, 534f);
            rt.localScale = Vector3.one * worldScale;
            _islandFader = _islandCanvasGo.AddComponent<HvrCanvasFader>();
            _islandFader.EnsureInit(rt, disableWhenHidden: true);

            // Linear color space requires ~0.996 alpha so bright white text behind the panel never ghosts through after gamma encoding
            Color richObsidian = new Color(0.036f, 0.048f, 0.072f, 0.996f);
            RectTransform card = HvrGlassTheme.CreateGlassPanel(rt, "IslandGlassCard", Vector2.zero, new Vector2(396f, 534f), HvrGlassTheme.RadiusCard, richObsidian);

            HvrGlassTheme.CreateLabel(card, "IslandTitle", "快捷控制", new Vector2(-68f, 236f), new Vector2(210f, 30f), 20, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            HvrGlassTheme.CreateButton(card, "BtnIslandClose", string.Empty, HvrIconKind.Close, new Vector2(162f, 236f), new Vector2(36f, 36f), 16, () => Close(), HvrButtonStyle.Borderless);
            HvrGlassTheme.CreateDivider(card, "IslTopDiv", new Vector2(0f, 208f), new Vector2(354f, 1f));

            // 2x2 Scenario Tiles (clean breathing room + UI Atlas #58 Staggered Reveal)
            _tileLights = HvrGlassToggleTile.Create(card, "TileLights", HvrIconKind.Moon, "影院熄灯", "柔光影院", new Vector2(-91f, 150f), new Vector2(170f, 92f), () => _host?.SetLightsOut(!_lastSnap.LightsOut));
            _tilePassthrough = HvrGlassToggleTile.Create(card, "TilePt", HvrIconKind.Passthrough, "实景透视", "已关闭", new Vector2(91f, 150f), new Vector2(170f, 92f), () => _host?.CyclePassthroughMode());
            _tileRecline = HvrGlassToggleTile.Create(card, "TileRecline", HvrIconKind.Recline, "躺看模式", "坐姿水平", new Vector2(-91f, 46f), new Vector2(170f, 92f), () => _host?.ToggleReclinedMode(), HvrGlassTheme.StatusEmerald);
            _tileWakeWord = HvrGlassToggleTile.Create(card, "TileWake", HvrIconKind.Sparkles, "免唤醒语音", "小艺常驻开", new Vector2(91f, 46f), new Vector2(170f, 92f), () => _host?.SetWakeWordEnabled(!_lastSnap.WakeWordEnabled), HvrGlassTheme.StatusEmerald);

            _islandReveal = card.gameObject.AddComponent<HvrStaggeredRevealGroup>();
            _islandReveal.RegisterItem(_tileLights.transform, 0.036f);
            _islandReveal.RegisterItem(_tilePassthrough.transform, 0.036f);
            _islandReveal.RegisterItem(_tileRecline.transform, 0.036f);
            _islandReveal.RegisterItem(_tileWakeWord.transform, 0.036f);

            // 2 Rounded High-Frequency Sliders (ghost-fade panel while dragging!)
            HvrGlassTheme.CreateLabel(card, "LblIslBright", "入眼亮度", new Vector2(-88f, -20f), new Vector2(174f, 24f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _islandBrightVal = HvrGlassTheme.CreateLabel(card, "ValIslBright", "100%", new Vector2(114f, -20f), new Vector2(124f, 24f), 16, TextAnchor.MiddleRight, HvrGlassTheme.AccentSoftText);
            _islandBrightSlider = HvrGlassSlider.Create(card, "SlIslBright", new Vector2(0f, -48f), new Vector2(352f, 32f), 8f, 0.72f, 1.50f, 1.10f);
            _islandBrightSlider.OnDragStateChanged += HandleSliderGhostState;
            _islandBrightSlider.OnValueChanged += v =>
            {
                _islandBrightVal.text = $"{Mathf.RoundToInt(v * 100f)}%";
                _host?.SetBrightness(v);
            };

            _islandSecondTitle = HvrGlassTheme.CreateLabel(card, "LblIslSec", "巨幕距离", new Vector2(-88f, -88f), new Vector2(174f, 24f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _islandSecondVal = HvrGlassTheme.CreateLabel(card, "ValIslSec", "2.65 m", new Vector2(114f, -88f), new Vector2(124f, 24f), 16, TextAnchor.MiddleRight, HvrGlassTheme.AccentSoftText);
            _islandSecondSlider = HvrGlassSlider.Create(card, "SlIslSec", new Vector2(0f, -116f), new Vector2(352f, 32f), 8f, 0f, 1f, 0.5f);
            _islandSecondSlider.OnDragStateChanged += HandleSliderGhostState;
            _islandSecondSlider.OnValueChanged += n =>
            {
                if (_lastSnap.IsPlayerContext)
                {
                    _islandSecondVal.text = $"{Mathf.RoundToInt(n * 100f)}%";
                    _host?.SetVolume(n);
                }
                else
                {
                    float dist = Mathf.Lerp(1.50f, 4.60f, n);
                    _islandSecondVal.text = $"{dist:F2} m";
                    _host?.SetScreenDistance(dist);
                }
            };

            HvrGlassTheme.CreateDivider(card, "IslMidDiv", new Vector2(0f, -146f), new Vector2(354f, 1f));

            // Bottom quick action bar (generous spacing, zero overlap, zero Chinese truncation!)
            HvrGlassTheme.CreateButton(card, "BtnIslRecenter", "重居中", HvrIconKind.Recenter, new Vector2(-124f, -176f), new Vector2(108f, 40f), 15, () => _host?.TriggerRecenter(), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(card, "BtnIslBinoCal", "双目标定", HvrIconKind.Sparkles, new Vector2(0f, -176f), new Vector2(126f, 40f), 15, () => OpenBinocularCalibrationWizard(1), HvrButtonStyle.AccentPill);
            HvrGlassTheme.CreateButton(card, "BtnIslKb", "软键盘", HvrIconKind.Keyboard, new Vector2(124f, -176f), new Vector2(108f, 40f), 15, () => { Close(); _host?.ToggleVirtualKeyboard(); }, HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateDivider(card, "IslBotDiv", new Vector2(0f, -208f), new Vector2(354f, 1f));

            HvrGlassTheme.CreateButton(card, "BtnAllSettings", "全部设置", HvrIconKind.ChevronRight, new Vector2(-56f, -236f), new Vector2(236f, 40f), 16, () => SetViewState(ViewState.FullSettings), HvrButtonStyle.Borderless);
            var btnExit = HvrGlassTheme.CreateButton(card, "BtnExitQuick", "退出", HvrIconKind.Exit, new Vector2(124f, -236f), new Vector2(104f, 40f), 15, () => _host?.RequestExitOrHome(), HvrButtonStyle.Borderless);
            btnExit.SetIconColor(HvrGlassTheme.StatusDanger);
        }

        private void BuildFullSettings(float worldScale)
        {
            _fullCanvasGo = new GameObject("HvrFullSettingsCanvas");
            _fullCanvasGo.transform.SetParent(transform, false);
            // Position cleanly above the bottom System Dock so Dock and Settings NEVER collide!
            _fullCanvasGo.transform.localPosition = new Vector3(0f, 0.06f, -0.32f);
            _fullCanvasGo.transform.localRotation = Quaternion.Euler(-2f, 0f, 0f);

            var canvas = _fullCanvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 42;
            _fullCanvasGo.AddComponent<CanvasScaler>().dynamicPixelsPerUnit = 4.0f;
            _fullCanvasGo.AddComponent<GraphicRaycaster>();
            _fullCanvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = _fullCanvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(780f, 520f);
            rt.localScale = Vector3.one * worldScale;
            _fullFader = _fullCanvasGo.AddComponent<HvrCanvasFader>();
            _fullFader.EnsureInit(rt, disableWhenHidden: true);

            Color richObsidian = new Color(0.036f, 0.048f, 0.072f, 0.996f);
            RectTransform card = HvrGlassTheme.CreateGlassPanel(rt, "FullSettingsGlass", Vector2.zero, new Vector2(780f, 520f), HvrGlassTheme.RadiusCard, richObsidian);

            // Header
            HvrGlassTheme.CreateButton(card, "BtnBackIsland", "快捷浮岛", HvrIconKind.Back, new Vector2(-304f, 224f), new Vector2(126f, 38f), 16, () => SetViewState(ViewState.QuickIsland), HvrButtonStyle.Borderless);
            HvrGlassTheme.CreateLabel(card, "FullSettingsTitle", "系统与影院设置", new Vector2(0f, 224f), new Vector2(300f, 34f), 21, TextAnchor.MiddleCenter, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            HvrGlassTheme.CreateButton(card, "BtnFullClose", string.Empty, HvrIconKind.Close, new Vector2(354f, 224f), new Vector2(38f, 38f), 16, () => Close(), HvrButtonStyle.Borderless);
            HvrGlassTheme.CreateDivider(card, "HdrDiv", new Vector2(0f, 194f), new Vector2(736f, 1f));

            // Left 5-Category Navigation Rail (+ UI Atlas #84 Sliding Tab Indicator behind buttons)
            HvrGlassTheme.CreateDivider(card, "RailDiv", new Vector2(-178f, -24f), new Vector2(1f, 412f));
            _catIndicator = HvrSlidingPillIndicator.Create(card, "CatSlideIndicator", 23f, null, null, -1);
            AddCategoryButton(card, HvrSettingsCategory.DisplayComfort, "画面与护眼", HvrIconKind.Sun, 148f);
            AddCategoryButton(card, HvrSettingsCategory.ScreenSpace, "屏幕与空间", HvrIconKind.Display, 92f);
            AddCategoryButton(card, HvrSettingsCategory.Stereo3D, "3D 与立体", HvrIconKind.Cinema3D, 36f);
            AddCategoryButton(card, HvrSettingsCategory.VoiceAi, "语音与 AI", HvrIconKind.Mic, -20f);
            AddCategoryButton(card, HvrSettingsCategory.HardwareCalibration, "硬件与标定", HvrIconKind.Sliders, -76f);

            // Right Scrollable Pane Host (552 x 426)
            RectTransform paneHost = CreatePaneContainer(card, "RightPaneHost", new Vector2(100f, -24f), new Vector2(544f, 424f));

            BuildDisplayComfortPane(paneHost);
            BuildScreenSpacePane(paneHost);
            BuildStereo3DPane(paneHost);
            BuildVoiceAiPane(paneHost);
            BuildHardwareCalibrationPane(paneHost);

            SwitchCategory(HvrSettingsCategory.DisplayComfort);
        }

        private void AddCategoryButton(Transform parent, HvrSettingsCategory cat, string label, HvrIconKind icon, float y)
        {
            var btn = HvrGlassTheme.CreateButton(
                parent, $"Cat_{cat}", label, icon,
                new Vector2(-282f, y), new Vector2(174f, 46f), 17,
                () => SwitchCategory(cat),
                HvrButtonStyle.Borderless,
                false,
                TextAnchor.MiddleLeft);
            btn.Button.UseExternalSelectionPill = true;
            _catButtons[cat] = btn;
        }

        private static RectTransform CreatePaneContainer(Transform parent, string name, Vector2 pos, Vector2 size)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return rt;
        }

        private HvrGlassScrollView CreateCategoryScrollPane(Transform parent, HvrSettingsCategory cat, float contentHeight)
        {
            var sv = HvrGlassScrollView.Create(parent, $"Pane_{cat}", Vector2.zero, new Vector2(544f, 424f));
            sv.SetContentHeight(contentHeight, true);
            _catPanes[cat] = sv.gameObject;
            return sv;
        }

        private void BuildDisplayComfortPane(Transform host)
        {
            var sv = CreateCategoryScrollPane(host, HvrSettingsCategory.DisplayComfort, 560f);
            Transform c = sv.Content;
            float top = -28f;

            // Presets row
            HvrGlassTheme.CreateLabel(c, "LblPresets", "一键画质预设", new Vector2(-150f, top), new Vector2(190f, 30f), 17, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            HvrGlassTheme.CreateButton(c, "PreStd", "标准", HvrIconKind.None, new Vector2(18f, top), new Vector2(82f, 36f), 15, () => _host?.ApplyVisualPreset(0), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(c, "PreSharp", "高清锐化", HvrIconKind.None, new Vector2(112f, top), new Vector2(92f, 36f), 15, () => _host?.ApplyVisualPreset(1), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(c, "PreNight", "夜间护眼", HvrIconKind.None, new Vector2(210f, top), new Vector2(92f, 36f), 15, () => _host?.ApplyVisualPreset(2), HvrButtonStyle.FilledPill);

            // Brightness & CAS Sharpness
            AddLabeledSlider(c, "入眼亮度", top - 56f, 0.72f, 1.50f, 1.10f, out _setBrightSlider, out _setBrightVal,
                v => { _setBrightVal.text = $"{Mathf.RoundToInt(v * 100f)}%"; _host?.SetBrightness(v); });
            AddLabeledSlider(c, "AMD CAS 清晰锐化", top - 118f, 0f, 1f, 0.55f, out _setSharpSlider, out _setSharpVal,
                v => { _setSharpVal.text = $"{Mathf.RoundToInt(v * 100f)}%"; _host?.SetSharpness(v); });

            // Myopia Diopter Balance Card (Synced by default, expandable to Split L/R!)
            RectTransform dioCard = HvrGlassTheme.CreateGlassPanel(c, "DiopterCard", new Vector2(0f, top - 216f), new Vector2(510f, 118f), 16f, new Color(1f, 1f, 1f, 0.045f));
            HvrGlassTheme.CreateLabel(dioCard, "DioTitle", "近视旋钮电子光学配平 (0~700°)", new Vector2(-92f, 38f), new Vector2(296f, 26f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            _btnDiopterModeToggle = HvrGlassTheme.CreateButton(dioCard, "BtnDioSplit", "左右眼独立", HvrIconKind.None, new Vector2(180f, 38f), new Vector2(114f, 30f), 14, () =>
            {
                HvrUiPreferences.SyncBothEyesDiopter = !HvrUiPreferences.SyncBothEyesDiopter;
                RefreshFromHost();
            }, HvrButtonStyle.Borderless);

            // Synced single slider
            _diopterSyncGroup = new GameObject("DiopterSync");
            _diopterSyncGroup.transform.SetParent(dioCard, false);
            var dsgRt = _diopterSyncGroup.AddComponent<RectTransform>();
            dsgRt.sizeDelta = new Vector2(480f, 64f);
            dsgRt.anchoredPosition = new Vector2(0f, -14f);
            HvrGlassTheme.CreateLabel(dsgRt, "LblDSync", "双眼同步度数", new Vector2(-140f, 16f), new Vector2(180f, 22f), 15, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _diopterSyncVal = HvrGlassTheme.CreateLabel(dsgRt, "ValDSync", "0°", new Vector2(142f, 16f), new Vector2(180f, 22f), 15, TextAnchor.MiddleRight, HvrGlassTheme.AccentSoftText);
            _diopterSyncSlider = HvrGlassSlider.Create(dsgRt, "SlDSync", new Vector2(0f, -12f), new Vector2(468f, 30f), 8f, 0f, 700f, 0f);
            _diopterSyncSlider.OnDragStateChanged += HandleSliderGhostState;
            _diopterSyncSlider.OnValueChanged += v =>
            {
                float snapped = Mathf.Round(v / 5f) * 5f;
                _diopterSyncVal.text = FormatDiopter(snapped);
                _host?.SetDiopter(snapped, snapped);
            };

            // Split L/R sliders
            _diopterSplitGroup = new GameObject("DiopterSplit");
            _diopterSplitGroup.transform.SetParent(dioCard, false);
            var dsplRt = _diopterSplitGroup.AddComponent<RectTransform>();
            dsplRt.sizeDelta = new Vector2(480f, 68f);
            dsplRt.anchoredPosition = new Vector2(0f, -14f);
            HvrGlassTheme.CreateLabel(dsplRt, "LblDL", "左眼", new Vector2(-212f, 16f), new Vector2(54f, 22f), 15, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _diopterLeftSlider = HvrGlassSlider.Create(dsplRt, "SlDL", new Vector2(-14f, 16f), new Vector2(310f, 26f), 7f, 0f, 700f, 0f);
            _diopterLeftVal = HvrGlassTheme.CreateLabel(dsplRt, "ValDL", "0°", new Vector2(190f, 16f), new Vector2(96f, 22f), 14, TextAnchor.MiddleRight, HvrGlassTheme.AccentSoftText);
            _diopterLeftSlider.OnDragStateChanged += HandleSliderGhostState;
            _diopterLeftSlider.OnValueChanged += v =>
            {
                float sL = Mathf.Round(v / 5f) * 5f;
                _diopterLeftVal.text = FormatDiopter(sL);
                _host?.SetDiopter(sL, _lastSnap.RightDiopterDeg);
            };

            HvrGlassTheme.CreateLabel(dsplRt, "LblDR", "右眼", new Vector2(-212f, -16f), new Vector2(54f, 22f), 15, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _diopterRightSlider = HvrGlassSlider.Create(dsplRt, "SlDR", new Vector2(-14f, -16f), new Vector2(310f, 26f), 7f, 0f, 700f, 0f);
            _diopterRightVal = HvrGlassTheme.CreateLabel(dsplRt, "ValDR", "0°", new Vector2(190f, -16f), new Vector2(96f, 22f), 14, TextAnchor.MiddleRight, HvrGlassTheme.AccentSoftText);
            _diopterRightSlider.OnDragStateChanged += HandleSliderGhostState;
            _diopterRightSlider.OnValueChanged += v =>
            {
                float sR = Mathf.Round(v / 5f) * 5f;
                _diopterRightVal.text = FormatDiopter(sR);
                _host?.SetDiopter(_lastSnap.LeftDiopterDeg, sR);
            };

            // Collapsible Advanced Color Tuning
            var advColor = HvrGlassDisclosureGroup.Create(c, "AdvColor", "色彩精细调校（对比度 / 饱和度 / 伽马）", new Vector2(0f, top - 304f), 510f, 186f, false);
            advColor.OnExpandedChanged += expanded => sv.SetContentHeight(expanded ? 580f : 424f);
            sv.SetContentHeight(424f, true);
            Transform ac = advColor.ContentRoot.transform;
            AddLabeledSlider(ac, "对比度", 64f, 0.5f, 2.0f, 1.0f, out _contrastSlider, out _contrastVal,
                v => { _contrastVal.text = $"{v:F2}"; _host?.SetColorTuning(v, _lastSnap.Saturation, _lastSnap.Gamma); });
            AddLabeledSlider(ac, "饱和度", 4f, 0.0f, 2.0f, 1.0f, out _saturationSlider, out _saturationVal,
                v => { _saturationVal.text = $"{v:F2}"; _host?.SetColorTuning(_lastSnap.Contrast, v, _lastSnap.Gamma); });
            AddLabeledSlider(ac, "伽马 (Gamma)", -56f, 0.5f, 2.0f, 1.0f, out _gammaSlider, out _gammaVal,
                v => { _gammaVal.text = $"{v:F2}"; _host?.SetColorTuning(_lastSnap.Contrast, _lastSnap.Saturation, v); });
        }

        private void BuildScreenSpacePane(Transform host)
        {
            var sv = CreateCategoryScrollPane(host, HvrSettingsCategory.ScreenSpace, 620f);
            Transform c = sv.Content;
            float top = -28f;

            AddLabeledSlider(c, "巨幕距离", top, 1.50f, 6.0f, 2.65f, out _distSlider, out _distVal,
                v => { _distVal.text = $"{v:F2} m"; _host?.SetScreenDistance(v); });

            // Curvature & Size
            HvrGlassTheme.CreateLabel(c, "LblCurve", "屏幕曲率与尺寸", new Vector2(-150f, top - 68f), new Vector2(180f, 28f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _btnCurveFlat = HvrGlassTheme.CreateButton(c, "CurveFlat", "平面", HvrIconKind.None, new Vector2(-16f, top - 68f), new Vector2(72f, 36f), 15, () => _host?.SetScreenCurvature(0f), HvrButtonStyle.FilledPill);
            _btnCurveMild = HvrGlassTheme.CreateButton(c, "CurveMild", "微曲", HvrIconKind.None, new Vector2(64f, top - 68f), new Vector2(72f, 36f), 15, () => _host?.SetScreenCurvature(24f), HvrButtonStyle.FilledPill);
            _btnCurveWrap = HvrGlassTheme.CreateButton(c, "CurveWrap", "环绕", HvrIconKind.None, new Vector2(144f, top - 68f), new Vector2(72f, 36f), 15, () => _host?.SetScreenCurvature(45f), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(c, "BtnSizeCyc", "切尺寸", HvrIconKind.None, new Vector2(226f, top - 68f), new Vector2(76f, 36f), 15, () => _host?.CycleSizePreset(), HvrButtonStyle.FilledPill);

            // Spatial Environment Theme (3 themes)
            HvrGlassTheme.CreateLabel(c, "LblEnv", "空间环境氛围", new Vector2(-150f, top - 122f), new Vector2(180f, 28f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _btnEnvLounge = HvrGlassTheme.CreateButton(c, "EnvLounge", "暗夜光晕", HvrIconKind.None, new Vector2(12f, top - 122f), new Vector2(96f, 36f), 15, () => { HvrUiPreferences.EnvironmentTheme = HvrEnvironmentTheme.DarkCinemaGlow; _host?.SetEnvironmentTheme(HvrEnvironmentTheme.DarkCinemaGlow); }, HvrButtonStyle.FilledPill);
            _btnEnvStars = HvrGlassTheme.CreateButton(c, "EnvStars", "静谧星空", HvrIconKind.None, new Vector2(114f, top - 122f), new Vector2(96f, 36f), 15, () => { HvrUiPreferences.EnvironmentTheme = HvrEnvironmentTheme.StarryVoid; _host?.SetEnvironmentTheme(HvrEnvironmentTheme.StarryVoid); }, HvrButtonStyle.FilledPill);
            _btnEnvBlack = HvrGlassTheme.CreateButton(c, "EnvBlack", "纯黑熄灯", HvrIconKind.None, new Vector2(214f, top - 122f), new Vector2(96f, 36f), 15, () => { HvrUiPreferences.EnvironmentTheme = HvrEnvironmentTheme.PureBlack; _host?.SetEnvironmentTheme(HvrEnvironmentTheme.PureBlack); }, HvrButtonStyle.FilledPill);

            AddLabeledSlider(c, "浏览器矢量字号", top - 180f, 100f, 200f, 155f, out _webZoomSlider, out _webZoomVal,
                v => { int pct = Mathf.RoundToInt(v / 5f) * 5; _webZoomVal.text = $"{pct}%"; _host?.SetWebZoomPercent(pct); });

            // Collapsible Advanced Space Fine-Tuning
            var advSpace = HvrGlassDisclosureGroup.Create(c, "AdvSpace", "高级空间微调（仰角 / 水平歪斜 / 球幕缩放 / 鱼眼 FOV）", new Vector2(0f, top - 248f), 510f, 246f, false);
            advSpace.OnExpandedChanged += expanded => sv.SetContentHeight(expanded ? 580f : 424f);
            sv.SetContentHeight(424f, true);
            Transform asp = advSpace.ContentRoot.transform;
            AddLabeledSlider(asp, "画面高低仰角 (躺看)", 94f, -60f, 89f, 0f, out _pitchSlider, out _pitchVal,
                v => { _pitchVal.text = $"{v:+0;-0;0}°"; _host?.SetAdvancedSpaceOffsets(v, _lastSnap.RollOffsetDeg, _lastSnap.DomeZoom, _lastSnap.FisheyeFovDeg); });
            AddLabeledSlider(asp, "水平歪斜校正", 34f, -15f, 15f, 0f, out _rollSlider, out _rollVal,
                v => { _rollVal.text = $"{v:+0.0;-0.0;0.0}°"; _host?.SetAdvancedSpaceOffsets(_lastSnap.PitchOffsetDeg, v, _lastSnap.DomeZoom, _lastSnap.FisheyeFovDeg); });
            AddLabeledSlider(asp, "球幕视野缩放", -26f, 0.55f, 1.40f, 1.0f, out _domeZoomSlider, out _domeZoomVal,
                v => { _domeZoomVal.text = $"{v:F2}x"; _host?.SetAdvancedSpaceOffsets(_lastSnap.PitchOffsetDeg, _lastSnap.RollOffsetDeg, v, _lastSnap.FisheyeFovDeg); });
            AddLabeledSlider(asp, "鱼眼镜头 FOV", -86f, 140f, 230f, 180f, out _fisheyeFovSlider, out _fisheyeFovVal,
                v => { _fisheyeFovVal.text = $"{v:F0}°"; _host?.SetAdvancedSpaceOffsets(_lastSnap.PitchOffsetDeg, _lastSnap.RollOffsetDeg, _lastSnap.DomeZoom, v); });
        }

        private void BuildStereo3DPane(Transform host)
        {
            var sv = CreateCategoryScrollPane(host, HvrSettingsCategory.Stereo3D, 520f);
            Transform c = sv.Content;
            float top = -30f;

            HvrGlassTheme.CreateLabel(c, "LblProj", "投影几何", new Vector2(-180f, top), new Vector2(140f, 28f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            string[] projNames = { "2D", "180°", "360°", "鱼眼", "EAC" };
            for (int i = 0; i < 5; i++)
            {
                int idx = i;
                _projBtns[i] = HvrGlassTheme.CreateButton(c, $"Proj_{i}", projNames[i], HvrIconKind.None, new Vector2(-72f + i * 74f, top), new Vector2(68f, 38f), 15, () => _host?.SetProjectionMode(idx), HvrButtonStyle.FilledPill);
            }

            HvrGlassTheme.CreateLabel(c, "LblStereo", "立体分屏", new Vector2(-180f, top - 56f), new Vector2(140f, 28f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            string[] stereoNames = { "单目 2D", "左右 SBS", "上下 TB" };
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                _stereoBtns[i] = HvrGlassTheme.CreateButton(c, $"Stereo_{i}", stereoNames[i], HvrIconKind.None, new Vector2(-42f + i * 116f, top - 56f), new Vector2(106f, 38f), 15, () => _host?.SetStereoMode(idx), HvrButtonStyle.FilledPill);
            }

            // Comfort Toggles
            _btnAutofocus = HvrGlassTheme.CreateButton(c, "BtnAf", "自动防斗鸡眼 (NCC)", HvrIconKind.Check, new Vector2(-128f, top - 118f), new Vector2(244f, 44f), 16, () => _host?.SetAutofocusEnabled(!_lastSnap.AutofocusEnabled), HvrButtonStyle.FilledPill);
            _btnSingleEye = HvrGlassTheme.CreateButton(c, "BtnSingle", "防晕单眼模式", HvrIconKind.Passthrough, new Vector2(128f, top - 118f), new Vector2(244f, 44f), 16, () => _host?.SetSingleEyeMode(!_lastSnap.SingleEyeMode), HvrButtonStyle.FilledPill);

            // Collapsible Stereo Fine Tuning
            var advStereo = HvrGlassDisclosureGroup.Create(c, "AdvStereo", "立体深度微调（手动汇聚 / 眼高对齐 / L-R 互换 / 测试图）", new Vector2(0f, top - 182f), 510f, 188f, false);
            advStereo.OnExpandedChanged += expanded => sv.SetContentHeight(expanded ? 460f : 424f);
            sv.SetContentHeight(424f, true);
            Transform ast = advStereo.ContentRoot.transform;
            AddLabeledSlider(ast, "手动防斗鸡眼汇聚", 64f, -12f, 12f, 0f, out _convSlider, out _convVal,
                v => { _convVal.text = $"{v:+0.0;-0.0;0.0}°"; _host?.SetStereoFineTuning(v, _lastSnap.VerticalAlignDeg); });
            AddLabeledSlider(ast, "双目眼高垂直对齐", 4f, -4f, 4f, 0f, out _vertAlignSlider, out _vertAlignVal,
                v => { _vertAlignVal.text = $"{v:+0.0;-0.0;0.0}°"; _host?.SetStereoFineTuning(_lastSnap.ConvergenceDeg, v); });
            _btnSwapEyes = HvrGlassTheme.CreateButton(ast, "BtnSwap", "眼序: L/R", HvrIconKind.None, new Vector2(-128f, -56f), new Vector2(236f, 40f), 15, () => _host?.ToggleSwapEyes(), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(ast, "BtnTestPat", "打开光学测试图", HvrIconKind.Display, new Vector2(128f, -56f), new Vector2(236f, 40f), 15, () => _host?.TriggerOpticalTestPattern(), HvrButtonStyle.FilledPill);
        }

        private void BuildVoiceAiPane(Transform host)
        {
            var sv = CreateCategoryScrollPane(host, HvrSettingsCategory.VoiceAi, 440f);
            Transform c = sv.Content;
            float top = -32f;

            _btnVoiceWake = HvrGlassTheme.CreateButton(c, "BtnVWake", "常驻唤醒：开", HvrIconKind.Sparkles, new Vector2(-128f, top), new Vector2(246f, 44f), 16, () => _host?.SetWakeWordEnabled(!_lastSnap.WakeWordEnabled), HvrButtonStyle.FilledPill);
            _btnUiAudio = HvrGlassTheme.CreateButton(c, "BtnUiSfx", "空间音效：开", HvrIconKind.Volume, new Vector2(128f, top), new Vector2(246f, 44f), 16, () => { HvrUiPreferences.UiAudioEnabled = !HvrUiPreferences.UiAudioEnabled; RefreshFromHost(); }, HvrButtonStyle.FilledPill);

            // Dual-track feedback style
            HvrGlassTheme.CreateLabel(c, "LblVStyle", "快捷控机反馈风格", new Vector2(-148f, top - 64f), new Vector2(204f, 28f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _btnVoiceSilent = HvrGlassTheme.CreateButton(c, "BtnVSilent", "沉浸静默(默认)", HvrIconKind.None, new Vector2(36f, top - 64f), new Vector2(142f, 38f), 15, () => { HvrUiPreferences.VoiceFeedbackStyle = HvrVoiceFeedbackStyle.ImmersiveSilent; RefreshFromHost(); }, HvrButtonStyle.FilledPill);
            _btnVoiceSpoken = HvrGlassTheme.CreateButton(c, "BtnVSpoken", "全语音播报", HvrIconKind.None, new Vector2(186f, top - 64f), new Vector2(132f, 38f), 15, () => { HvrUiPreferences.VoiceFeedbackStyle = HvrVoiceFeedbackStyle.SpokenConfirmation; RefreshFromHost(); }, HvrButtonStyle.FilledPill);

            // Virtual keyboard trigger mode
            HvrGlassTheme.CreateLabel(c, "LblKbMode", "点击输入框时", new Vector2(-148f, top - 122f), new Vector2(204f, 28f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _btnKbBarMode = HvrGlassTheme.CreateButton(c, "BtnKbBar", "先浮输入微条", HvrIconKind.None, new Vector2(36f, top - 122f), new Vector2(142f, 38f), 15, () => { HvrUiPreferences.AutoPopupVirtualKeyboard = false; RefreshFromHost(); }, HvrButtonStyle.FilledPill);
            _btnKbAutoMode = HvrGlassTheme.CreateButton(c, "BtnKbAuto", "自动弹软键盘", HvrIconKind.None, new Vector2(186f, top - 122f), new Vector2(132f, 38f), 15, () => { HvrUiPreferences.AutoPopupVirtualKeyboard = true; RefreshFromHost(); }, HvrButtonStyle.FilledPill);

            // AI Config & Memory card
            RectTransform aiCard = HvrGlassTheme.CreateGlassPanel(c, "AiCfgCard", new Vector2(0f, top - 216f), new Vector2(510f, 114f), 16f, new Color(1f, 1f, 1f, 0.045f));
            _aiStatusText = HvrGlassTheme.CreateLabel(aiCard, "AiStatus", "云端多模态 AI 状态检查中...", new Vector2(0f, 24f), new Vector2(470f, 28f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary);
            HvrGlassTheme.CreateButton(aiCard, "BtnOpenAiCfg", "打开 AI 配置文件", HvrIconKind.Settings, new Vector2(-122f, -24f), new Vector2(226f, 40f), 15, () => _host?.OpenAiConfigOnDesktop(), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(aiCard, "BtnClearAiMem", "清空多轮对话记忆", HvrIconKind.Undo, new Vector2(122f, -24f), new Vector2(226f, 40f), 15, () => _host?.ClearAiMemory(), HvrButtonStyle.FilledPill);
        }

        private void BuildHardwareCalibrationPane(Transform host)
        {
            var sv = CreateCategoryScrollPane(host, HvrSettingsCategory.HardwareCalibration, 760f);
            Transform c = sv.Content;
            float top = -30f;

            // Prominent 1-click entry to 4-step Dichoptic Nonius Binocular Calibration Wizard
            HvrGlassTheme.CreateButton(
                c, "BtnLaunchBinocularWizard", "双目黄金标定向导（4步零眼压调到最佳）", HvrIconKind.Sparkles,
                new Vector2(0f, top), new Vector2(506f, 46f), 16,
                () => OpenBinocularCalibrationWizard(0),
                HvrButtonStyle.AccentPill);

            top -= 60f;

            AddLabeledSlider(c, "RTX 4070S 超采样倍率", top, 1.00f, 2.25f, 1.80f, out _renderScaleSlider, out _renderScaleVal,
                v => { float sn = Mathf.Round(v * 20f) / 20f; _renderScaleVal.text = $"{sn:F2}x ({Mathf.RoundToInt(1600f * sn)}px)"; _host?.SetEyeRenderScale(sn); });
            AddLabeledSlider(c, "双目瞳距 IPD", top - 62f, 54f, 74f, 64f, out _ipdSlider, out _ipdVal,
                v => { _ipdVal.text = $"{v:F1} mm"; _host?.SetIpdMm(v); });

            _btnDistortion = HvrGlassTheme.CreateButton(c, "BtnDist", "短焦反畸变：开", HvrIconKind.Display, new Vector2(-128f, top - 126f), new Vector2(246f, 44f), 16, () => _host?.SetDistortion(!_lastSnap.DistortionEnabled, _lastSnap.DistortionK1), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(c, "BtnResetCv10", "恢复 CV10 推荐值", HvrIconKind.Undo, new Vector2(128f, top - 126f), new Vector2(246f, 44f), 16, () => { _host?.ResetToRecommendedDefaults(); RefreshFromHost(); }, HvrButtonStyle.FilledPill);

            _btnControllerHaptics = HvrGlassTheme.CreateButton(c, "BtnCtrlHaptics", "手柄震动：关", HvrIconKind.Settings, new Vector2(-128f, top - 180f), new Vector2(246f, 44f), 16, () => { _host?.SetControllerHapticsEnabled(!_lastSnap.ControllerHapticsEnabled); RefreshFromHost(); }, HvrButtonStyle.FilledPill);
            _btnVioQuick = HvrGlassTheme.CreateButton(c, "BtnVioQuick", "6DoF VIO：开", HvrIconKind.Recenter, new Vector2(128f, top - 180f), new Vector2(246f, 44f), 16, () => { _host?.SetStereoVio6Dof(!_lastSnap.StereoVio6DofEnabled); RefreshFromHost(); }, HvrButtonStyle.FilledPill);

            // Collapsible 6DoF & Optics Engineering Calibration (shows 3D beacon when this category is open!)
            var advHw = HvrGlassDisclosureGroup.Create(c, "AdvHw", "6DoF 驱动与光学精校（倾角 / k1 / 光心 / 实时遥测）", new Vector2(0f, top - 244f), 510f, 420f, false);
            advHw.OnExpandedChanged += expanded => sv.SetContentHeight(expanded ? 814f : 424f);
            sv.SetContentHeight(424f, true);
            Transform ah = advHw.ContentRoot.transform;

            _telemetrySummaryText = HvrGlassTheme.CreateLabel(ah, "TelSummary", "读取自研驱动遥测...", new Vector2(0f, 184f), new Vector2(496f, 34f), 15, TextAnchor.MiddleLeft, HvrGlassTheme.StatusEmerald);
            _btnVio6Dof = HvrGlassTheme.CreateButton(ah, "BtnVio", "6DoF VIO：开", HvrIconKind.Recenter, new Vector2(-128f, 134f), new Vector2(240f, 40f), 15, () => _host?.SetStereoVio6Dof(!_lastSnap.StereoVio6DofEnabled), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(ah, "BtnHwZero", "6DoF 硬件归零", HvrIconKind.Recenter, new Vector2(128f, 134f), new Vector2(240f, 40f), 15, () => _host?.TriggerRecenter(), HvrButtonStyle.FilledPill);

            AddLabeledSlider(ah, "反畸变强度 k1", 78f, 0f, 0.16f, 0.021f, out _k1Slider, out _k1Val,
                v => { _k1Val.text = $"{v:F3}"; _host?.SetDistortion(_lastSnap.DistortionEnabled, v); });
            AddLabeledSlider(ah, "镜片光心水平 X", 18f, -0.10f, 0.10f, 0f, out _lensXSlider, out _lensXVal,
                v => { _lensXVal.text = $"{v:+0.000;-0.000;0.000}"; _host?.SetLensCenter(v, _lastSnap.LensCenterY); });
            AddLabeledSlider(ah, "镜片光心垂直 Y", -42f, -0.10f, 0.10f, 0f, out _lensYSlider, out _lensYVal,
                v => { _lensYVal.text = $"{v:+0.000;-0.000;0.000}"; _host?.SetLensCenter(_lastSnap.LensCenterX, v); });
            AddLabeledSlider(ah, "安装俯仰角 Pitch", -102f, -20f, 25f, 11f, out _mountPitchSlider, out _mountPitchVal,
                v => { _mountPitchVal.text = $"{v:+0.0;-0.0;0.0}°"; _host?.SetMountAngles(v, _lastSnap.MountRollDeg); });
            AddLabeledSlider(ah, "安装横滚角 Roll", -162f, -10f, 10f, 0f, out _mountRollSlider, out _mountRollVal,
                v => { _mountRollVal.text = $"{v:+0.0;-0.0;0.0}°"; _host?.SetMountAngles(_lastSnap.MountPitchDeg, v); });
        }

        private void AddLabeledSlider(
            Transform parent,
            string title,
            float y,
            float min,
            float max,
            float initial,
            out HvrGlassSlider slider,
            out Text valLabel,
            Action<float> onChanged)
        {
            HvrGlassTheme.CreateLabel(parent, "Lbl_" + title, title, new Vector2(-94f, y + 14f), new Vector2(310f, 24f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            valLabel = HvrGlassTheme.CreateLabel(parent, "Val_" + title, initial.ToString("F2"), new Vector2(158f, y + 14f), new Vector2(190f, 24f), 16, TextAnchor.MiddleRight, HvrGlassTheme.AccentSoftText);
            slider = HvrGlassSlider.Create(parent, "Sl_" + title, new Vector2(0f, y - 14f), new Vector2(506f, 32f), 8f, min, max, initial);
            slider.OnDragStateChanged += HandleSliderGhostState;
            if (onChanged != null) slider.OnValueChanged += onChanged;
        }

        private static string FormatDiopter(float deg)
        {
            int d = Mathf.RoundToInt(Mathf.Clamp(deg, 0f, 700f));
            return d == 0 ? "0° (平光)" : $"{d}° ({-d / 100f:0.00}D)";
        }
    }
}
