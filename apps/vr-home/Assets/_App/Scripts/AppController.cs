using System;
using HvrApps.VrHome.Browser;
using HvrApps.VrHome.Cinema;
using HvrApps.VrHome.Desktop;
using HvrApps.VrHome.Driver;
using HvrApps.VrHome.Launcher;
using HvrApps.VrHome.Spatial;
using HvrApps.VrHome.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrHome
{
    /// <summary>
    /// 【HVR Spatial OS 空间桌面】总控制器：
    /// - 开机直入暗色磨砂玻璃「空间主页（Spatial Home）」与柔和影院光晕大厅；
    /// - 挂载全系统共享的底部胶囊 Dock（HvrUnifiedSystemDock）、一级快捷浮岛 + 二级 5 分类控制中心（HvrControlCenterPanel）、
    ///   以及双轨伴随式语音 AI 与 8 秒撤销安全网（HvrVoiceUndoManager）；
    /// - 与 tools\hvr-shell-host.ps1 无缝接力切换本地 3D 影院（vr-player）。
    /// </summary>
    public sealed partial class AppController : MonoBehaviour, IHvrControlCenterHost
    {
        private IHvrInputService _input;
        private HvrDisplayGovernor _displayGovernor;
        private HvrTrackingModeDetector _trackingDetector;

        private VrHomeHallEnvironment _hallEnvironment;
        private VrHomeDashboardPanel _dashboard;
        private VrEmbeddedBrowserScreen _embeddedBrowser;
        private VrCurvedDesktopScreen _virtualCinema;
        private VrSpatialTransitionFader _transitionFader;
        private VrHomeEmbeddedCinemaHost _embeddedCinema;
        private VrHomeAppCatalog _catalog;
        private HvrNativeDriverBridge _driverBridge;

        // Shared OS Chrome
        private GameObject _systemOverlayRig;
        private HvrSweetSpotCanvasFollow _systemOverlayFollow;
        private HvrUnifiedSystemDock _systemDock;
        private HvrControlCenterPanel _controlCenter;
        private HvrInVrMediaPickerPanel _vrMediaPicker;

        // Dual-track Voice & Undo
        private HvrVoiceAssistantService _voiceService;
        private HvrVoiceFloatingHud _voiceHud;
        private HvrLiveSubtitleOverlay _liveSubtitleOverlay;
        private readonly HvrVoiceUndoManager _voiceUndo = new HvrVoiceUndoManager();
        private bool _pendingBrowserVoiceDictation;
        private string _lastSystemNotice = string.Empty;

        private HvrPassthroughMode _activePassthroughMode = HvrPassthroughMode.Off;
        private bool _wasBareGlasses166gMode;
        private bool _bareModeSnapshotInitialized;
        private float _lastDiopterOsdTime = -10f;
        private float _cachedRenderScale = 1.80f;

        private bool _prevF4Down;
        private bool _prevF6Down;
        private bool _prevF7Down;
        private bool _prevF8Down;
        private bool _prevGlobalEscDown;
        private bool _prevGlobalHomeDown;
        private uint _selfProcessId;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        private float _telemetryPollTimer;
        private float _pendingQuitDelay = -1f;
        private float _postBootSnapTimer = 0.45f;

        private readonly object _pickerLock = new object();
        private bool _hasPickedVideoResult;
        private string _pickedVideoResult;

        public VrHomeAppCatalog Catalog => _catalog;
        public HvrNativeDriverBridge DriverBridge => _driverBridge;
        public VrHomeDashboardPanel Dashboard => _dashboard;
        public HvrControlCenterPanel ControlCenter => _controlCenter;
        public VrHomeEmbeddedCinemaHost EmbeddedCinema => _embeddedCinema;
        public bool IsEmbeddedCinemaActive => _embeddedCinema != null && _embeddedCinema.IsCinemaActive;
        public bool IsControlCenterOpen => _controlCenter != null && _controlCenter.IsOpen;
        public float ActiveEyeRenderScale => _displayGovernor != null ? _displayGovernor.ActiveRenderScale : _cachedRenderScale;

        public float SetEyeRenderScale(float scale)
        {
            float clamped = Mathf.Clamp(Mathf.Round(scale * 20f) / 20f, 0.80f, 2.25f);
            _cachedRenderScale = clamped;
            _displayGovernor?.SetRenderScale(clamped);
            HvrUiPreferences.EyeRenderScale = clamped;
            PlayerPrefs.SetFloat("HvrHomeEyeRenderScale", clamped);
            PlayerPrefs.Save();
            RefreshControlCenterUi();
            return clamped;
        }

        private void Start()
        {
            _selfProcessId = GetCurrentProcessId();
            HvrUiPreferences.Load();

            HvrServiceRegistry.TryResolve(out _input);
            HvrServiceRegistry.TryResolve(out _displayGovernor);
            if (HvrServiceRegistry.TryResolve(out _trackingDetector))
            {
                _trackingDetector.OnTrackingModeChanged += HandleTrackingModeChanged;
            }

            _cachedRenderScale = Mathf.Clamp(HvrUiPreferences.EyeRenderScale, 0.80f, 2.25f);
            _displayGovernor?.SetRenderScale(_cachedRenderScale);

            _catalog = new VrHomeAppCatalog();
            _driverBridge = new HvrNativeDriverBridge();

            // 1. Ambient Cinema Lounge Environment
            var hallGo = new GameObject("VrHomeHallEnvironment");
            hallGo.transform.SetParent(transform, false);
            _hallEnvironment = hallGo.AddComponent<VrHomeHallEnvironment>();
            _hallEnvironment.SetTheme(HvrUiPreferences.EnvironmentTheme);

            // 2. Spatial Home Dashboard
            var uiGo = new GameObject("VrHomeDashboardPanel");
            uiGo.transform.SetParent(transform, false);
            _dashboard = uiGo.AddComponent<VrHomeDashboardPanel>();
            _dashboard.Initialize(this, _catalog, _driverBridge);

            // 3. Shared Foreground System Overlay Rig (Unified Dock + Two-Level Control Center)
            BuildSharedSystemOverlay();

            // 4. Native WebView2 Cinema Browser
            var browserGo = new GameObject("VrEmbeddedBrowserScreen");
            browserGo.transform.SetParent(transform, false);
            _embeddedBrowser = browserGo.AddComponent<VrEmbeddedBrowserScreen>();
            _embeddedBrowser.Initialize(this, _driverBridge);

            // 5. Optional 90Hz Curved PC Desktop Mirror
            var cinemaGo = new GameObject("VrCurvedDesktopScreen");
            cinemaGo.transform.SetParent(transform, false);
            _virtualCinema = cinemaGo.AddComponent<VrCurvedDesktopScreen>();
            _virtualCinema.Initialize(this);

            // 6. Dual-Track Companion Voice & Multimodal AI
            _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            _voiceService.OnTranscriptReady += HandleVoiceTranscriptReady;
            _voiceService.OnAiResponseReady += HandleAiResponseReady;
            _voiceService.OnAudioDuckingChanged += HandleAudioDuckingChanged;
            _voiceService.OnStateChanged += HandleVoiceStateChanged;
            _voiceHud = HvrVoiceFloatingHud.EnsureInstalled(transform, _voiceService);
            _liveSubtitleOverlay = HvrLiveSubtitleOverlay.EnsureInstalled(transform, _voiceService);
            SyncVoiceAndPassthroughUi();

            // 7. In-Process 3D Cinema Host + Spatial Transition Fader (zero OpenXR/voice teardown!)
            var faderGo = new GameObject("VrSpatialTransitionFader");
            faderGo.transform.SetParent(transform, false);
            _transitionFader = faderGo.AddComponent<VrSpatialTransitionFader>();
            _transitionFader.Initialize();

            var cinemaHostGo = new GameObject("VrHomeEmbeddedCinemaHost");
            cinemaHostGo.transform.SetParent(transform, false);
            _embeddedCinema = cinemaHostGo.AddComponent<VrHomeEmbeddedCinemaHost>();
            _embeddedCinema.Initialize(this, _transitionFader, _voiceService, _voiceHud, _liveSubtitleOverlay);

            // Restore prior view if returning from an external standalone VR game, else boot into Spatial Home
            if (VrHomeSessionSnapshot.TryConsumeResumeSnapshot(_catalog.WorkspaceRoot, out VrHomeResumeSnapshot resume))
            {
                if (string.Equals(resume.surface, "Browser", StringComparison.OrdinalIgnoreCase))
                {
                    EnterEmbeddedBrowser(string.IsNullOrWhiteSpace(resume.browser_url) ? null : resume.browser_url);
                }
                else if (string.Equals(resume.surface, "DesktopMirror", StringComparison.OrdinalIgnoreCase))
                {
                    EnterVirtualDesktopCinema();
                }
                else
                {
                    ShowMainDesktop();
                }
            }
            else
            {
                ShowMainDesktop();
            }

            Debug.Log($"[HVR Spatial OS] 空间主页启动完成 | 工作区: {_catalog.WorkspaceRoot} | 已发现应用: {_catalog.Apps.Count} | 最近影片: {_catalog.RecentVideos.Count}");
        }

        private void OnDestroy()
        {
            if (_trackingDetector != null) _trackingDetector.OnTrackingModeChanged -= HandleTrackingModeChanged;
            if (_voiceService != null)
            {
                _voiceService.OnTranscriptReady -= HandleVoiceTranscriptReady;
                _voiceService.OnAiResponseReady -= HandleAiResponseReady;
                _voiceService.OnAudioDuckingChanged -= HandleAudioDuckingChanged;
                _voiceService.OnStateChanged -= HandleVoiceStateChanged;
            }
        }

        private void BuildSharedSystemOverlay()
        {
            _systemOverlayRig = new GameObject("HvrSharedSystemOverlayRig");
            _systemOverlayRig.transform.SetParent(transform, false);
            _systemOverlayFollow = _systemOverlayRig.AddComponent<HvrSweetSpotCanvasFollow>();
            _systemOverlayFollow.SetCustomDistance(1.50f);

            // Foreground floating pill Dock comfortably inside CV10 optical sweet spot
            _systemDock = HvrUnifiedSystemDock.Create(
                _systemOverlayRig.transform,
                new Vector3(0f, -0.375f, -0.06f),
                new Vector3(-8f, 0f, 0f),
                0.00124f,
                36);

            _systemDock.OnHomeClicked += ShowMainDesktop;
            _systemDock.OnBrowserClicked += () => EnterEmbeddedBrowser(null);
            _systemDock.OnCinema3DClicked += () => EnterEmbeddedCinema(null, fromBrowser: false, openBrowserDrawerIfEmpty: true);
            _systemDock.OnDesktopMirrorClicked += EnterVirtualDesktopCinema;
            _systemDock.OnVoiceClicked += ToggleVoiceListening;
            _systemDock.OnPassthroughClicked += CyclePassthroughMode;
            _systemDock.OnControlCenterClicked += ToggleControlCenter;

            // Global Two-Level Control Center (Level 1 Island + Level 2 Categorized Settings)
            _controlCenter = HvrControlCenterPanel.Create(_systemOverlayRig.transform, this, 0.00122f);
            _controlCenter.OnViewStateChanged += state =>
            {
                bool open = state != HvrControlCenterPanel.ViewState.Closed || _controlCenter.IsCalibrationWizardOpen;
                _dashboard?.SyncControlCenterBadge(open);

                // 全屏设置或双目标定打开时，如果在空间主页则柔和淡出背景大卡片，避免两层面板重叠透字
                bool inHome = (_embeddedBrowser == null || !_embeddedBrowser.IsActive) &&
                              (_virtualCinema == null || !_virtualCinema.IsActive);
                if (inHome && _dashboard != null)
                {
                    bool occludeHome = state == HvrControlCenterPanel.ViewState.FullSettings ||
                                       _controlCenter.IsCalibrationWizardOpen;
                    _dashboard.SetDashboardVisible(!occludeHome, immediate: false);
                }
                SyncVoiceAndPassthroughUi();
            };

            // Pure In-VR Local Video Picker (never requires taking off glasses!)
            _vrMediaPicker = HvrInVrMediaPickerPanel.Create(_systemOverlayRig.transform, new Vector3(0f, 0.03f, -0.04f), 0.00124f, 44);
            _vrMediaPicker.OnVideoSelected += LaunchPlayerWithVideo;
            _vrMediaPicker.OnFallbackWindowsDialogRequested += OpenWindowsSystemFileDialogFallback;
        }

        public void SetSystemDockVisible(bool visible, bool immediate = false)
        {
            _systemDock?.SetVisible(visible, immediate);
        }

        public void ToggleControlCenter()
        {
            if (_controlCenter == null) return;
            _systemOverlayFollow?.SnapToViewImmediate();
            _controlCenter.ToggleQuickIsland();
        }

        public void OpenControlCenterQuick()
        {
            if (_controlCenter == null) return;
            _systemOverlayFollow?.SnapToViewImmediate();
            _controlCenter.SetViewState(HvrControlCenterPanel.ViewState.QuickIsland);
        }

        public void OpenControlCenterCategory(HvrSettingsCategory cat)
        {
            if (_controlCenter == null) return;
            _systemOverlayFollow?.SnapToViewImmediate();
            _controlCenter.OpenCategory(cat);
        }

        public void CloseControlCenter(bool immediate = false)
        {
            _controlCenter?.Close(immediate);
        }

        public void RefreshControlCenterUi()
        {
            if (_controlCenter != null && _controlCenter.IsOpen)
            {
                _controlCenter.RefreshFromHost();
            }
        }

        public void FeedAmbientScreenGlow(Texture screenTex, Vector3 screenDir)
        {
            _hallEnvironment?.SampleAmbientFromScreenTexture(screenTex, screenDir);
        }

        public void ShowQuietStatusChip(HvrIconKind icon, string msg, float durationSec = 2.6f)
        {
            if (!string.IsNullOrWhiteSpace(msg)) _lastSystemNotice = msg.Trim();
            _voiceHud?.ShowSilentControlFeedback(icon, msg, null, null, durationSec);
        }

        public void NotifyActiveMediaContextChanged(string title, string url = "")
        {
            _voiceService?.UpdateDynamicAsrContext(title, string.Empty);
        }

        public void StartVoiceDictationToBrowser()
        {
            _pendingBrowserVoiceDictation = true;
            if (_voiceService == null) _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            _voiceService.StartListening();
            SyncVoiceAndPassthroughUi();
        }

        private void Update()
        {
            if (_input == null) HvrServiceRegistry.TryResolve(out _input);
            float dt = Time.unscaledDeltaTime;

            if (_pendingQuitDelay >= 0f)
            {
                _pendingQuitDelay -= dt;
                if (_pendingQuitDelay <= 0f)
                {
                    _pendingQuitDelay = -1f;
                    PerformSafeQuit();
                }
                return;
            }

            if (_postBootSnapTimer > 0f)
            {
                _postBootSnapTimer -= dt;
                if (_postBootSnapTimer <= 0f)
                {
                    _dashboard?.SnapToSweetSpot();
                    _systemOverlayFollow?.SnapToViewImmediate();
                }
            }

            bool hasPickerRes = false;
            string pickedPath = null;
            lock (_pickerLock)
            {
                if (_hasPickedVideoResult)
                {
                    hasPickerRes = true;
                    pickedPath = _pickedVideoResult;
                    _hasPickedVideoResult = false;
                    _pickedVideoResult = null;
                }
            }
            if (hasPickerRes)
            {
                if (string.IsNullOrEmpty(pickedPath)) _dashboard?.ShowToast("已取消选片", false, 2.0f);
                else { LaunchPlayerWithVideo(pickedPath); return; }
            }

            _telemetryPollTimer += dt;
            if (_telemetryPollTimer >= 0.25f)
            {
                _telemetryPollTimer = 0f;
                _driverBridge?.PollTelemetry();
                if (_driverBridge != null)
                {
                    HvrPassthroughMode livePt = _driverBridge.GetActivePassthroughMode();
                    if (livePt != _activePassthroughMode)
                    {
                        _activePassthroughMode = livePt;
                        SyncVoiceAndPassthroughUi();
                    }

                    if (_driverBridge.HasFreshTelemetry)
                    {
                        bool bareNow = _driverBridge.Telemetry.bare_glasses_mode;
                        if (!_bareModeSnapshotInitialized)
                        {
                            _wasBareGlasses166gMode = bareNow;
                            _bareModeSnapshotInitialized = true;
                        }
                        else if (bareNow != _wasBareGlasses166gMode)
                        {
                            _wasBareGlasses166gMode = bareNow;
                            SyncVoiceAndPassthroughUi();
                            _voiceHud?.ShowSilentControlFeedback(
                                bareNow ? HvrIconKind.Recline : HvrIconKind.Recenter,
                                bareNow ? "已切入 166g 裸镜模式 · 长按中键可吸天花板" : "检测到 6DoF 摄像头接入 · 已恢复空间追踪",
                                null, null, 3.4f);
                        }
                    }
                }
            }

            UpdateSixDofVisualFeedback();
            if (IsEmbeddedCinemaActive)
            {
                return;
            }
            PollHomeUnifiedPointerGestures();
            PollVoicePassthroughAndRemoteActions();
            PollShortcuts();
            PollGlobalCinemaHotkeys();
        }

        private void PollHomeUnifiedPointerGestures()
        {
            // When in Spatial Home (browser and desktop screen inactive), handle middle-click long/short uniformly
            bool inHome = (_embeddedBrowser == null || !_embeddedBrowser.IsActive) &&
                          (_virtualCinema == null || !_virtualCinema.IsActive);
            if (!inHome || _input == null || !_input.PrimaryPointer.IsConnected) return;

            HvrPointerState ptr = _input.PrimaryPointer;
            if (ptr.RecenterTriggered)
            {
                HvrUiAudioFeedback.PlayRecenter();
                TriggerFullRecenter();
            }
            else if (ptr.ToggleHudTriggered)
            {
                if (IsControlCenterOpen) CloseControlCenter();
                else ToggleControlCenter();
            }
        }

        public void EnterEmbeddedCinema(string optionalVideoPath = null, bool fromBrowser = false, bool openBrowserDrawerIfEmpty = false)
        {
            if (_embeddedCinema == null) return;
            CloseControlCenter(immediate: true);
            _vrMediaPicker?.Close(immediate: true);
            bool sourceIsBrowser = fromBrowser || (_embeddedBrowser != null && _embeddedBrowser.IsActive);
            _embeddedCinema.EnterCinema(optionalVideoPath, sourceIsBrowser, openBrowserDrawerIfEmpty);
        }

        public void OnBeforeEnterEmbeddedCinema(bool fromBrowser, out bool browserWasMuted)
        {
            browserWasMuted = false;
            CloseControlCenter(immediate: true);
            _vrMediaPicker?.Close(immediate: true);
            _systemDock?.SetVisible(false, immediate: true);
            _dashboard?.SetDashboardVisible(false, immediate: true);
            _virtualCinema?.SetCinemaActive(false);

            if (fromBrowser && _embeddedBrowser != null)
            {
                _embeddedBrowser.SuspendForBackgroundCinema(out browserWasMuted);
            }
            else
            {
                _embeddedBrowser?.SetBrowserActive(false);
            }

            if (_hallEnvironment != null)
            {
                _hallEnvironment.gameObject.SetActive(false);
            }
        }

        public void OnExitedEmbeddedCinemaToHome()
        {
            if (_hallEnvironment != null) _hallEnvironment.gameObject.SetActive(true);
            ShowMainDesktop();
        }

        public void OnExitedEmbeddedCinemaToBrowser(bool restoreMuted, string optionalUrl = null)
        {
            if (_hallEnvironment != null) _hallEnvironment.gameObject.SetActive(true);
            CloseControlCenter(immediate: true);
            _vrMediaPicker?.Close(immediate: true);
            _virtualCinema?.SetCinemaActive(false);
            _dashboard?.SetDashboardVisible(false, immediate: true);
            _hallEnvironment?.SetBeaconVisible(false);
            _embeddedBrowser?.ResumeFromBackgroundCinema(restoreMuted, optionalUrl);
            _systemDock?.SetActiveApp(HvrActiveAppSlot.Browser);
            _systemDock?.SetVisible(true);
            _systemOverlayFollow?.SnapToViewImmediate();
        }

        public void OnExitedEmbeddedCinemaToDesktopMirror()
        {
            if (_hallEnvironment != null) _hallEnvironment.gameObject.SetActive(true);
            EnterVirtualDesktopCinema();
        }

        public void EnterEmbeddedBrowser(string url = null)
        {
            if (IsEmbeddedCinemaActive)
            {
                _embeddedCinema.ExitCinema(VrHomeEmbeddedCinemaHost.ExitDestination.Browser, url);
                return;
            }
            CloseControlCenter(immediate: true);
            _vrMediaPicker?.Close(immediate: true);
            _virtualCinema?.SetCinemaActive(false);
            _dashboard?.SetDashboardVisible(false);
            _hallEnvironment?.SetBeaconVisible(false);
            _embeddedBrowser?.SetBrowserActive(true, url);
            _systemDock?.SetActiveApp(HvrActiveAppSlot.Browser);
            _systemDock?.SetVisible(true);
            _systemOverlayFollow?.SnapToViewImmediate();
        }

        public void EnterVirtualDesktopCinema()
        {
            if (IsEmbeddedCinemaActive)
            {
                _embeddedCinema.ExitCinema(VrHomeEmbeddedCinemaHost.ExitDestination.DesktopMirror);
                return;
            }
            CloseControlCenter(immediate: true);
            _vrMediaPicker?.Close(immediate: true);
            _embeddedBrowser?.SetBrowserActive(false);
            _dashboard?.SetDashboardVisible(false);
            _hallEnvironment?.SetBeaconVisible(false);
            _virtualCinema?.SetCinemaActive(true);
            _systemDock?.SetActiveApp(HvrActiveAppSlot.DesktopMirror);
            _systemDock?.SetVisible(true);
            _systemOverlayFollow?.SnapToViewImmediate();
        }

        public void ShowMainDesktop()
        {
            if (IsEmbeddedCinemaActive)
            {
                _embeddedCinema.ExitCinema(VrHomeEmbeddedCinemaHost.ExitDestination.Home);
                return;
            }
            CloseControlCenter(immediate: true);
            _vrMediaPicker?.Close(immediate: true);
            _embeddedBrowser?.SetBrowserActive(false);
            _virtualCinema?.SetCinemaActive(false);
            _hallEnvironment?.SetLightsDimmed(false);
            _hallEnvironment?.SetBeaconVisible(false);
            _hallEnvironment?.SetAmbientGlowColor(new Color(0.26f, 0.54f, 0.86f, 1f));
            _dashboard?.SetDashboardVisible(true);
            _dashboard?.RefreshCatalogLists();
            _systemDock?.SetActiveApp(HvrActiveAppSlot.Home);
            _systemDock?.SetVisible(true);
            _systemOverlayFollow?.SnapToViewImmediate();
        }

        public void SetHallLightsDimmed(bool dimmed)
        {
            _hallEnvironment?.SetLightsDimmed(dimmed);
            RefreshControlCenterUi();
        }

        public void LaunchPlayerFromClipboardUrl()
        {
            string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
            if (IsSupportedOnlineUrl(clip)) LaunchPlayerWithVideo(clip);
            else ShowQuietStatusChip(HvrIconKind.Browser, "剪贴板未检测到网址（请先复制链接）", 3.0f);
        }

        public void LaunchPlayerFromClipboardOrPicker()
        {
            string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
            if (IsSupportedOnlineUrl(clip)) LaunchPlayerWithVideo(clip);
            else PickVideoAndLaunchPlayer();
        }

        public static bool IsSupportedOnlineUrl(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        public void LaunchApp(VrHomeAppEntry app, string optionalVideoPath)
        {
            if (app != null && string.Equals(app.Id, "vr-player", StringComparison.OrdinalIgnoreCase))
            {
                EnterEmbeddedCinema(
                    optionalVideoPath,
                    fromBrowser: _embeddedBrowser != null && _embeddedBrowser.IsActive,
                    openBrowserDrawerIfEmpty: string.IsNullOrWhiteSpace(optionalVideoPath));
                return;
            }

            if (_catalog == null) return;
            SaveCurrentSurfaceSnapshotBeforeExternalLaunch();
            if (_catalog.RequestLaunchApp(app, optionalVideoPath, out string msg))
            {
                ShowQuietStatusChip(HvrIconKind.Cinema3D, msg, 1.8f);
                ScheduleQuitForHandoff();
            }
            else
            {
                _dashboard?.ShowToast(msg, true, 4.0f);
            }
        }

        private void SaveCurrentSurfaceSnapshotBeforeExternalLaunch()
        {
            if (_catalog == null) return;
            string surface = "Home";
            string url = string.Empty;
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive)
            {
                surface = "Browser";
                url = _embeddedBrowser.CurrentUrl ?? string.Empty;
            }
            else if (_virtualCinema != null && _virtualCinema.IsActive)
            {
                surface = "DesktopMirror";
            }
            VrHomeSessionSnapshot.SaveBeforeExternalLaunch(_catalog.WorkspaceRoot, surface, url);
        }

        public void LaunchPlayerWithVideo(string videoPath)
        {
            EnterEmbeddedCinema(
                videoPath,
                fromBrowser: _embeddedBrowser != null && _embeddedBrowser.IsActive,
                openBrowserDrawerIfEmpty: string.IsNullOrWhiteSpace(videoPath));
        }

        public void PickVideoAndLaunchPlayer()
        {
            // 直接在 VR 空间内展开本地选片抽屉，彻底免摘眼镜、零卡顿！
            if (_vrMediaPicker != null)
            {
                CloseControlCenter(immediate: true);
                _systemOverlayFollow?.SnapToViewImmediate();
                _vrMediaPicker.Open();
                return;
            }
            OpenWindowsSystemFileDialogFallback();
        }

        public void OpenWindowsSystemFileDialogFallback()
        {
            if (VrHomeFilePicker.IsDialogOpen)
            {
                _dashboard?.ShowToast("选片窗口已在电脑屏幕打开", false, 2.5f);
                return;
            }

            _dashboard?.ShowToast("已在电脑屏幕打开备用选片窗口（头显保持 90Hz 运行）", false, 4.5f);
            HvrUnifiedInputManager.SuppressCursorParking = true;
            VrHomeFilePicker.OpenVideoFileDialogAsync(selected =>
            {
                HvrUnifiedInputManager.SuppressCursorParking = false;
                lock (_pickerLock)
                {
                    _pickedVideoResult = selected;
                    _hasPickedVideoResult = true;
                }
            });
        }

        public void TriggerFullRecenter()
        {
            bool hasLiveHwDriver = _driverBridge != null && _driverBridge.HasFreshTelemetry;
            bool hwOk = _driverBridge != null && _driverBridge.TriggerHardwareRecenter();
            if (hasLiveHwDriver && hwOk) _displayGovernor?.NotifyHardwareRecentered();
            else _displayGovernor?.Recenter();

            _dashboard?.SnapToSweetSpot(includePitch: true);
            _systemOverlayFollow?.SnapToViewImmediate(includePitch: true);
            ShowQuietStatusChip(HvrIconKind.Recenter, "已对齐当前视线（水平 + 高低）", 2.2f);
        }

        public void RequestExitDesktop()
        {
            if (_catalog != null && _catalog.RequestExitVrDesktop(out string msg))
            {
                ShowQuietStatusChip(HvrIconKind.Exit, msg, 1.8f);
                ScheduleQuitForHandoff();
            }
        }

        public void ToggleVoiceListening()
        {
            _pendingBrowserVoiceDictation = false;
            if (_voiceService == null) _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            _voiceService.ToggleListening();
            SyncVoiceAndPassthroughUi();
        }

        public void SetPassthroughMode(HvrPassthroughMode mode, bool suppressHudBanner = false)
        {
            _activePassthroughMode = mode;
            if (_driverBridge != null) _driverBridge.SetPassthroughMode(mode);
            else HvrPassthroughRuntimeBridge.SetMode(mode);

            SyncVoiceAndPassthroughUi();
            RefreshControlCenterUi();
            if (!suppressHudBanner)
            {
                ShowQuietStatusChip(HvrIconKind.Passthrough, $"实景透视：{HvrPassthroughRuntimeBridge.GetModeDisplayName(mode)}", 2.4f);
            }
        }

        public void CyclePassthroughMode()
        {
            HvrPassthroughMode cur = _driverBridge != null ? _driverBridge.GetActivePassthroughMode() : _activePassthroughMode;
            SetPassthroughMode(HvrPassthroughRuntimeBridge.CycleNextMode(cur));
        }

        public void SetReclinedMode(bool enabled, bool suppressHudBanner = false)
        {
            if (_driverBridge != null) _driverBridge.SetReclinedMode(enabled);
            else HvrPassthroughRuntimeBridge.SetReclinedMode(enabled);

            if (_input is HvrUnifiedInputManager uim) uim.RecenterSpatialMouseToHead();
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.RecenterScreenToGaze();
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.RecenterScreenToGaze();
            _dashboard?.SnapToSweetSpot();
            _systemOverlayFollow?.SnapToViewImmediate();
            SyncVoiceAndPassthroughUi();
            RefreshControlCenterUi();

            if (!suppressHudBanner)
            {
                ShowQuietStatusChip(HvrIconKind.Recline, enabled ? "躺看天花板模式已开启" : "已恢复坐姿水平模式", 2.4f);
            }
        }

        public void ToggleReclinedMode() => SetReclinedMode(!HvrPassthroughRuntimeBridge.IsReclinedMode);

        public void SetDiopterPrescription(float leftDeg, float rightDeg, bool autoBalance = true, bool showOsd = true)
        {
            float curL = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : HvrPassthroughRuntimeBridge.LeftDiopterDeg;
            float curR = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : HvrPassthroughRuntimeBridge.RightDiopterDeg;
            float finalL = leftDeg >= 0f ? Mathf.Clamp(leftDeg, 0f, 700f) : curL;
            float finalR = rightDeg >= 0f ? Mathf.Clamp(rightDeg, 0f, 700f) : curR;

            if (_driverBridge != null) _driverBridge.SetDiopterPrescription(finalL, finalR, autoBalance);
            else HvrPassthroughRuntimeBridge.SetDiopterPrescription(finalL, finalR, autoBalance);

            RefreshControlCenterUi();

            if (showOsd && (Time.unscaledTime - _lastDiopterOsdTime >= 0.20f))
            {
                _lastDiopterOsdTime = Time.unscaledTime;
                ShowQuietStatusChip(HvrIconKind.Sun, $"近视配平 左{finalL:F0}° / 右{finalR:F0}°", 2.0f);
            }
        }

    }
}
