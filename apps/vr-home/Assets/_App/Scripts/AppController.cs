using System;
using HvrApps.VrHome.Browser;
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
    public sealed class AppController : MonoBehaviour, IHvrControlCenterHost
    {
        private IHvrInputService _input;
        private HvrDisplayGovernor _displayGovernor;
        private HvrTrackingModeDetector _trackingDetector;

        private VrHomeHallEnvironment _hallEnvironment;
        private VrHomeDashboardPanel _dashboard;
        private VrEmbeddedBrowserScreen _embeddedBrowser;
        private VrCurvedDesktopScreen _virtualCinema;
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

            // Boot directly into our dignified dark frosted glass Spatial Home!
            ShowMainDesktop();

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
            _systemDock.OnCinema3DClicked += () =>
            {
                VrHomeAppEntry player = _catalog?.FindAppById("vr-player");
                if (player != null) LaunchApp(player, null);
            };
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

        public void EnterEmbeddedBrowser(string url = null)
        {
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
            if (_catalog == null) return;
            if (_catalog.RequestLaunchApp(app, optionalVideoPath, out string msg))
            {
                ShowQuietStatusChip(HvrIconKind.Cinema3D, msg, 2.4f);
                ScheduleQuitForHandoff();
            }
            else
            {
                _dashboard?.ShowToast(msg, true, 4.0f);
            }
        }

        public void LaunchPlayerWithVideo(string videoPath)
        {
            VrHomeAppEntry player = _catalog?.FindAppById("vr-player");
            if (player == null)
            {
                _dashboard?.ShowToast("未找到 VR 视频播放器条目", true, 3.5f);
                return;
            }
            LaunchApp(player, videoPath);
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

        // ==================== IHvrControlCenterHost Implementation ====================

        public HvrControlCenterSnapshot CaptureControlCenterSnapshot()
        {
            _driverBridge?.ReloadOpticsIfChangedOnDisk();
            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;
            bool deskOpen = _virtualCinema != null && _virtualCinema.IsActive;
            var opt = _driverBridge != null ? _driverBridge.OpticsConfig : new HvrOpticsProfileConfig();
            var hid = _driverBridge != null ? _driverBridge.HidConfig : new HvrHidProtocolConfig();
            var tel = _driverBridge != null ? _driverBridge.Telemetry : new HvrRuntimeTelemetrySnapshot();
            bool fresh = _driverBridge != null && _driverBridge.HasFreshTelemetry;

            string telStr = fresh
                ? $"{(tel.vio_tracking_active ? "6DoF 已锁定" : (tel.bare_glasses_mode ? "166g 裸镜 IMU" : "3DoF IMU"))} · {tel.compositor_fps:F0}Hz · 特征点 {tel.vio_features} ({tel.vio_process_ms:F1}ms)"
                : "自研驱动待机（当前桌面预览）";

            return new HvrControlCenterSnapshot
            {
                IsPlayerContext = false,
                IsBrowserContext = browserOpen,
                LightsOut = _hallEnvironment != null && _hallEnvironment.IsLightsOut,
                PassthroughMode = _activePassthroughMode,
                ReclinedMode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                BareGlasses166g = fresh && tel.bare_glasses_mode,
                WakeWordEnabled = _voiceService != null && _voiceService.AlwaysOnWakeEnabled,
                Brightness = opt.brightness,
                Volume01 = AudioListener.volume,
                ScreenDistanceM = browserOpen ? _embeddedBrowser.ScreenDistanceMeters : (deskOpen ? _virtualCinema.ScreenDistanceMeters : 2.65f),
                Sharpness01 = opt.sharpness,
                LeftDiopterDeg = opt.left_diopter_deg,
                RightDiopterDeg = opt.right_diopter_deg,
                Contrast = opt.contrast,
                Saturation = 1.0f,
                Gamma = opt.gamma,
                ScreenWidthM = browserOpen ? _embeddedBrowser.ScreenWidthMeters : 2.75f,
                ScreenCurvatureDeg = browserOpen ? _embeddedBrowser.ScreenCurvatureDeg : (deskOpen ? _virtualCinema.ScreenCurvatureDeg : 22f),
                WebZoomPercent = browserOpen ? _embeddedBrowser.CurrentWebZoomPercent : 155,
                DomeZoom = 1.0f,
                FisheyeFovDeg = 180f,
                AiConfigured = _voiceService != null && _voiceService.IsAiConfigured,
                AiStatusSummary = _voiceService != null && _voiceService.IsAiConfigured
                    ? $"已连接 {_voiceService.AiProviderLabel} ({_voiceService.AiModelLabel})"
                    : "尚未填入云端 API Key（点击下方配置）",
                EyeRenderScale = ActiveEyeRenderScale,
                IpdMm = opt.ipd_meters * 1000f,
                DistortionEnabled = opt.distortion_enabled,
                DistortionK1 = opt.k1_green,
                LensCenterX = opt.lens_center_offset_x,
                LensCenterY = opt.lens_center_offset_y,
                StereoVio6DofEnabled = hid.enable_stereo_vio_6dof,
                MountPitchDeg = hid.mount_pitch_offset_deg,
                MountRollDeg = hid.mount_roll_offset_deg,
                TelemetrySummary = telStr
            };
        }

        public void SetLightsOut(bool dimmed)
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.SetLightsOut(dimmed);
            else if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.SetLightsOut(dimmed);
            else SetHallLightsDimmed(dimmed);
        }

        public void SetWakeWordEnabled(bool enabled)
        {
            _voiceService?.SetAlwaysOnWakeEnabled(enabled);
            RefreshControlCenterUi();
        }

        public void TriggerRecenter()
        {
            HvrUiAudioFeedback.PlayRecenter();
            TriggerFullRecenter();
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.RecenterScreenToGaze();
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.RecenterScreenToGaze();
            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
        }

        public void ToggleVirtualKeyboard()
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive)
            {
                _embeddedBrowser.ToggleVirtualKeyboard();
            }
            else
            {
                EnterEmbeddedBrowser(null);
                _embeddedBrowser?.ToggleVirtualKeyboard();
            }
        }

        public void RequestExitOrHome()
        {
            bool inHome = (_embeddedBrowser == null || !_embeddedBrowser.IsActive) &&
                          (_virtualCinema == null || !_virtualCinema.IsActive);
            if (inHome) RequestExitDesktop();
            else ShowMainDesktop();
        }

        public void SetBrightness(float value)
        {
            if (_driverBridge == null) return;
            _driverBridge.SetVisualTuning(value, _driverBridge.OpticsConfig.sharpness);
        }

        public void SetVolume(float volume01)
        {
            AudioListener.volume = Mathf.Clamp01(volume01);
        }

        public void SetSharpness(float sharpness01)
        {
            if (_driverBridge == null) return;
            _driverBridge.SetVisualTuning(_driverBridge.OpticsConfig.brightness, sharpness01);
        }

        public void SetColorTuning(float contrast, float saturation, float gamma)
        {
            if (_driverBridge == null) return;
            _driverBridge.SetVisualTuning(_driverBridge.OpticsConfig.brightness, _driverBridge.OpticsConfig.sharpness, contrast, gamma);
        }

        public void SetDiopter(float leftDeg, float rightDeg) => SetDiopterPrescription(leftDeg, rightDeg, true, false);

        public void ApplyVisualPreset(int presetIndex)
        {
            if (_driverBridge == null) return;
            if (presetIndex == 0) _driverBridge.SetVisualTuning(1.10f, 0.50f, 1.02f, 0.96f);
            else if (presetIndex == 1) _driverBridge.SetVisualTuning(1.14f, 0.78f, 1.06f, 0.95f);
            else _driverBridge.SetVisualTuning(0.86f, 0.42f, 1.00f, 0.98f);
            RefreshControlCenterUi();
            ShowQuietStatusChip(HvrIconKind.Sun, presetIndex == 0 ? "已切为标准画质" : (presetIndex == 1 ? "已切为高清锐化" : "已切为夜间护眼"), 2.0f);
        }

        public void SetScreenDistance(float meters)
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.SetScreenDistance(meters);
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.SetScreenDistance(meters);
        }

        public void CycleSizePreset()
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.TriggerCycleSizePreset();
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.CycleSizePreset();
        }

        public void SetScreenCurvature(float deg)
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.SetCurveDegreesExplicit(deg);
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.SetCurvature(deg);
            RefreshControlCenterUi();
        }

        public void SetEnvironmentTheme(HvrEnvironmentTheme theme)
        {
            _hallEnvironment?.SetTheme(theme);
            RefreshControlCenterUi();
        }

        public void SetWebZoomPercent(int pct) => _embeddedBrowser?.SetWebZoomPercent(pct);

        public void SetAdvancedSpaceOffsets(float pitchDeg, float rollDeg, float domeZoom, float fisheyeFov) { }
        public void SetProjectionMode(int modeIndex) { }
        public void SetStereoMode(int stereoIndex) { }
        public void SetAutofocusEnabled(bool enabled) { }
        public void SetSingleEyeMode(bool enabled) { }
        public void ToggleSwapEyes() { }
        public void SetStereoFineTuning(float convergenceDeg, float verticalAlignDeg) { }
        public void TriggerOpticalTestPattern() { }

        public void OpenAiConfigOnDesktop()
        {
            if (HvrVoiceAssistantService.OpenAiConfigFileOnDesktop(out string cfgPath))
            {
                ShowQuietStatusChip(HvrIconKind.Settings, "已在电脑桌面打开 hvr_ai_assistant.json", 3.2f);
            }
            else
            {
                ShowQuietStatusChip(HvrIconKind.Settings, $"未找到配置文件：{cfgPath}", 3.0f);
            }
        }

        public void ClearAiMemory()
        {
            _voiceService?.ClearAiConversationMemoryAsync();
            ShowQuietStatusChip(HvrIconKind.Undo, "已清空 AI 多轮对话记忆", 2.2f);
        }

        void IHvrControlCenterHost.SetEyeRenderScale(float scale) => SetEyeRenderScale(scale);
        public void SetIpdMm(float ipdMm) => _driverBridge?.SetIpdMillimeters(ipdMm);
        public void SetDistortion(bool enabled, float k1) { _driverBridge?.SetDistortion(enabled, k1); RefreshControlCenterUi(); }
        public void SetLensCenter(float cx, float cy) => _driverBridge?.SetLensCenterOffset(cx, cy);
        public void SetStereoVio6Dof(bool enabled) { _driverBridge?.SetStereoVioEnabled(enabled); RefreshControlCenterUi(); }
        public void SetMountAngles(float pitchDeg, float rollDeg) => _driverBridge?.SetMountOffsets(pitchDeg, rollDeg);

        public void ResetToRecommendedDefaults()
        {
            _driverBridge?.ResetToCv10RecommendedPreset();
            SetEyeRenderScale(1.80f);
            _embeddedBrowser?.SetScreenDistance(2.65f);
            RefreshControlCenterUi();
            ShowQuietStatusChip(HvrIconKind.Undo, "已恢复 CV10 默认推荐画质与度数归零", 2.4f);
        }

        public void SetCalibrationBeaconVisible(bool visible)
        {
            _hallEnvironment?.SetBeaconVisible(visible);
        }

        // ==================== Voice Dual-Track & Undo Routing ====================

        private void SyncVoiceAndPassthroughUi()
        {
            bool listening = _voiceService != null && _voiceService.IsListening;
            bool aiActive = _voiceService != null && (_voiceService.IsThinking || _voiceService.IsSpeaking);
            _dashboard?.SyncVoiceAndPassthroughBadges(listening, _activePassthroughMode, aiActive);
            _systemDock?.SyncSystemStates(listening || aiActive, _activePassthroughMode, IsControlCenterOpen);
        }

        private void HandleAudioDuckingChanged(float duckRatio)
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive)
            {
                _embeddedBrowser.SetAudioDuckRatio(duckRatio);
            }
        }

        private void HandleVoiceStateChanged(HvrVoiceServiceState state, string msg)
        {
            SyncVoiceAndPassthroughUi();
        }

        private void HandleVoiceTranscriptReady(string transcript, float latencyMs)
        {
            SyncVoiceAndPassthroughUi();
            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;

            // Voice Dictation directly into active WebView2 search input!
            if (_pendingBrowserVoiceDictation)
            {
                _pendingBrowserVoiceDictation = false;
                if (browserOpen && !string.IsNullOrWhiteSpace(transcript))
                {
                    _embeddedBrowser.InjectTextIntoFocusedWebInput(transcript.Trim(), autoSubmit: true);
                    HvrUiAudioFeedback.PlaySilentVoiceAck();
                    _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Search, $"已语音填入并搜索：{HvrGlassTheme.Truncate(transcript, 18)}", null, null, 2.6f);
                }
                return;
            }

            if (HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    transcript, browserOpen, _activePassthroughMode,
                    out HvrVoiceIntent intent, out HvrAiVisualSource visualSource, out string cleanedAiQuery))
            {
                DispatchAiAssistantQuery(cleanedAiQuery, visualSource);
                return;
            }

            switch (intent.Kind)
            {
                case HvrVoiceIntentKind.DismissAssistant:
                    _voiceService?.DismissAssistantQuietly();
                    _voiceHud?.HideImmediate();
                    HvrUiAudioFeedback.PlaySilentVoiceAck();
                    break;
                case HvrVoiceIntentKind.LiveSubtitlesOn:
                case HvrVoiceIntentKind.LiveSubtitlesOff:
                {
                    bool enableLive = intent.Kind == HvrVoiceIntentKind.LiveSubtitlesOn;
                    bool prevLive = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled;
                    _voiceService?.SetLiveSubtitlesEnabled(enableLive);
                    if (enableLive) _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles,
                        enableLive ? "AI 实时双语字幕：开" : "AI 实时双语字幕：关",
                        enableLive ? "已开启实时双语翻译字幕" : "已关闭实时双语字幕",
                        null, () => _voiceService?.SetLiveSubtitlesEnabled(prevLive));
                    break;
                }
                case HvrVoiceIntentKind.LiveSubtitlesPinOn:
                case HvrVoiceIntentKind.LiveSubtitlesPinOff:
                {
                    bool pin = intent.Kind == HvrVoiceIntentKind.LiveSubtitlesPinOn;
                    if (pin && _voiceService != null && !_voiceService.IsLiveSubtitlesEnabled)
                    {
                        _voiceService.SetLiveSubtitlesEnabled(true);
                    }
                    _liveSubtitleOverlay?.SetPinned(pin);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles,
                        pin ? "双语字幕常驻显示：开" : "双语字幕自动隐藏：开",
                        pin ? "已将双语字幕设为常驻显示" : "已取消字幕常驻");
                    break;
                }
                case HvrVoiceIntentKind.BrowserClickVideoIndex:
                {
                    int idx = Mathf.Clamp(Mathf.RoundToInt(intent.FloatArgument), 1, 20);
                    if (browserOpen)
                    {
                        _embeddedBrowser.ClickVideoCardByIndex(idx);
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"已点开第 {idx} 个视频", $"正在打开第{idx}个视频");
                    }
                    else if (_catalog != null && idx - 1 < _catalog.RecentVideos.Count)
                    {
                        VrRecentVideoEntry rv = _catalog.RecentVideos[idx - 1];
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"续播第 {idx} 部：{HvrGlassTheme.Truncate(rv.DisplayTitle, 16)}", $"正在打开第{idx}部最近影片");
                        LaunchPlayerWithVideo(rv.FilePath);
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Browser, $"当前页面未找到第 {idx} 个视频", $"未找到第{idx}个视频");
                    }
                    break;
                }
                case HvrVoiceIntentKind.BrowserDanmakuOn:
                case HvrVoiceIntentKind.BrowserDanmakuOff:
                {
                    bool dmOn = intent.Kind == HvrVoiceIntentKind.BrowserDanmakuOn;
                    if (browserOpen) _embeddedBrowser.SetWebDanmakuEnabled(dmOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, dmOn ? "网页弹幕：开" : "网页弹幕：关", dmOn ? "已打开弹幕" : "已关掉弹幕", null, () => _embeddedBrowser?.SetWebDanmakuEnabled(!dmOn));
                    break;
                }
                case HvrVoiceIntentKind.BrowserHighestQuality:
                    if (browserOpen) _embeddedBrowser.SetWebHighestQuality();
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles, "已切换最高可用画质", "已尝试切换最高画质");
                    break;
                case HvrVoiceIntentKind.SkipIntro:
                    if (browserOpen) _embeddedBrowser.SkipWebIntroSeconds(90f);
                    ConfirmVoiceAction(transcript, HvrIconKind.SeekFwd, "跳过片头 +90 秒", "已跳过片头", null, () => _embeddedBrowser?.SeekWebVideoRelative(-90f));
                    break;
                case HvrVoiceIntentKind.UndoLastAction:
                    if (_voiceUndo.TryUndo(out string undone))
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Undo, $"已撤销：{undone}", "已为您撤销上一步操作");
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Undo, "暂无可撤销的最近操作", "暂无可撤销操作");
                    }
                    break;
                case HvrVoiceIntentKind.SearchBilibili:
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    _embeddedBrowser?.SearchOnBilibili(intent.QueryArgument);
                    ConfirmVoiceAction(transcript, HvrIconKind.Search, $"B站搜索：{intent.QueryArgument}", $"正在B站搜索{intent.QueryArgument}");
                    break;
                case HvrVoiceIntentKind.SearchYouTube:
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    _embeddedBrowser?.SearchOnYouTube(intent.QueryArgument);
                    ConfirmVoiceAction(transcript, HvrIconKind.Search, $"YouTube 搜索：{intent.QueryArgument}", $"正在YouTube搜索{intent.QueryArgument}");
                    break;
                case HvrVoiceIntentKind.SearchCurrentSite:
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    _embeddedBrowser?.SearchOnCurrentSite(intent.QueryArgument);
                    ConfirmVoiceAction(transcript, HvrIconKind.Search, $"搜索：{intent.QueryArgument}", $"正在搜索{intent.QueryArgument}");
                    break;
                case HvrVoiceIntentKind.PassthroughFull:
                case HvrVoiceIntentKind.PassthroughDeskPortal:
                case HvrVoiceIntentKind.PassthroughOff:
                case HvrVoiceIntentKind.PassthroughCycle:
                {
                    HvrPassthroughMode prevPt = _activePassthroughMode;
                    HvrPassthroughMode nextPt = intent.Kind == HvrVoiceIntentKind.PassthroughFull ? HvrPassthroughMode.FullStereo
                        : (intent.Kind == HvrVoiceIntentKind.PassthroughDeskPortal ? HvrPassthroughMode.DeskPortal
                        : (intent.Kind == HvrVoiceIntentKind.PassthroughOff ? HvrPassthroughMode.Off : HvrPassthroughRuntimeBridge.CycleNextMode(prevPt)));
                    SetPassthroughMode(nextPt, suppressHudBanner: true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Passthrough, $"透视：{HvrPassthroughRuntimeBridge.GetModeDisplayName(nextPt)}", $"透视已切为{HvrPassthroughRuntimeBridge.GetModeDisplayName(nextPt)}", null, () => SetPassthroughMode(prevPt, true));
                    break;
                }
                case HvrVoiceIntentKind.OpenIn3DCinema:
                    ConfirmVoiceAction(transcript, HvrIconKind.Cinema3D, "正在送入真 3D 影院", "正在打开3D影院");
                    if (browserOpen) _embeddedBrowser.OpenCurrentVideoInVr3DPlayer();
                    else LaunchPlayerFromClipboardOrPicker();
                    break;
                case HvrVoiceIntentKind.OpenLocalPlayer:
                    VrHomeAppEntry player = _catalog?.FindAppById("vr-player");
                    if (player != null) LaunchApp(player, null);
                    break;
                case HvrVoiceIntentKind.OpenDesktopMirror:
                    EnterVirtualDesktopCinema();
                    ConfirmVoiceAction(transcript, HvrIconKind.Desktop, "已切入电脑曲面屏", "已切换到电脑桌面投屏");
                    break;
                case HvrVoiceIntentKind.OpenBilibiliHome:
                    EnterEmbeddedBrowser("https://www.bilibili.com");
                    ConfirmVoiceAction(transcript, HvrIconKind.Browser, "已打开 Bilibili", "已打开B站");
                    break;
                case HvrVoiceIntentKind.OpenYouTubeHome:
                    EnterEmbeddedBrowser("https://www.youtube.com");
                    ConfirmVoiceAction(transcript, HvrIconKind.Browser, "已打开 YouTube", "已打开YouTube");
                    break;
                case HvrVoiceIntentKind.OpenYouTubeVr180:
                    EnterEmbeddedBrowser("https://www.youtube.com/results?search_query=vr180+3d+4k");
                    ConfirmVoiceAction(transcript, HvrIconKind.Browser, "已打开 VR180 专区", "已打开VR一百八十度专区");
                    break;
                case HvrVoiceIntentKind.ReturnHome:
                    ShowMainDesktop();
                    ConfirmVoiceAction(transcript, HvrIconKind.Home, "已返回空间主页", "已回到主页");
                    break;
                case HvrVoiceIntentKind.OpenSettings:
                    OpenControlCenterCategory(HvrSettingsCategory.DisplayComfort);
                    ConfirmVoiceAction(transcript, HvrIconKind.Settings, "已打开画质与护眼设置", "已打开设置");
                    break;
                case HvrVoiceIntentKind.OpenDriverCalibration:
                    OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sliders, "已打开硬件与 6DoF 标定", "已打开驱动标定");
                    break;
                case HvrVoiceIntentKind.CloseSettings:
                    CloseControlCenter();
                    ConfirmVoiceAction(transcript, HvrIconKind.Close, "已收起设置面板", "已关闭设置");
                    break;
                case HvrVoiceIntentKind.ResetOptics:
                    ResetToRecommendedDefaults();
                    ConfirmVoiceAction(transcript, HvrIconKind.Undo, "已恢复 CV10 推荐画质", "已恢复默认画质");
                    break;
                case HvrVoiceIntentKind.Recenter:
                    TriggerRecenter();
                    ConfirmVoiceAction(transcript, HvrIconKind.Recenter, "视角与巨幕已重居中", "屏幕已重居中");
                    break;
                case HvrVoiceIntentKind.ReclinedModeOn:
                case HvrVoiceIntentKind.ReclinedModeOff:
                {
                    bool prevRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
                    bool nextRec = intent.Kind == HvrVoiceIntentKind.ReclinedModeOn;
                    SetReclinedMode(nextRec, suppressHudBanner: true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Recline, nextRec ? "躺看天花板模式：开" : "已恢复坐姿水平模式", nextRec ? "已开启躺看模式" : "已恢复坐姿模式", null, () => SetReclinedMode(prevRec, true));
                    break;
                }
                case HvrVoiceIntentKind.SetDiopter:
                {
                    float prevL = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : 0f;
                    float prevR = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : 0f;
                    SetDiopterPrescription(intent.FloatArgument, intent.SecondaryFloatArgument, true, showOsd: false);
                    float nowL = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : 0f;
                    float nowR = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : 0f;
                    ConfirmVoiceAction(transcript, HvrIconKind.Sun, $"近视配平 左{nowL:F0}° / 右{nowR:F0}°", $"近视配平已设为左{nowL:F0}度右{nowR:F0}度", Mathf.Clamp01(Mathf.Max(nowL, nowR) / 700f), () => SetDiopterPrescription(prevL, prevR, true, false), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetBrightness:
                case HvrVoiceIntentKind.BrightnessUp:
                case HvrVoiceIntentKind.BrightnessDown:
                {
                    float prevBr = _driverBridge != null ? _driverBridge.OpticsConfig.brightness : 1.10f;
                    float nextBr = intent.Kind == HvrVoiceIntentKind.SetBrightness
                        ? intent.FloatArgument
                        : Mathf.Clamp(prevBr + (intent.Kind == HvrVoiceIntentKind.BrightnessUp ? +0.12f : -0.12f), 0.72f, 1.50f);
                    SetBrightness(nextBr);
                    RefreshControlCenterUi();
                    int pct = Mathf.RoundToInt(nextBr * 100f);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sun, $"亮度 {pct}%", $"亮度已调至百分之{pct}", Mathf.InverseLerp(0.72f, 1.50f, nextBr), () => { SetBrightness(prevBr); RefreshControlCenterUi(); }, openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetSharpness:
                case HvrVoiceIntentKind.SharpnessUp:
                case HvrVoiceIntentKind.SharpnessDown:
                {
                    float prevSh = _driverBridge != null ? _driverBridge.OpticsConfig.sharpness : 0.55f;
                    float nextSh = intent.Kind == HvrVoiceIntentKind.SetSharpness
                        ? intent.FloatArgument
                        : Mathf.Clamp01(prevSh + (intent.Kind == HvrVoiceIntentKind.SharpnessUp ? +0.15f : -0.15f));
                    SetSharpness(nextSh);
                    RefreshControlCenterUi();
                    int pct = Mathf.RoundToInt(nextSh * 100f);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles, $"CAS 锐化 {pct}%", $"锐化已调至百分之{pct}", nextSh, () => { SetSharpness(prevSh); RefreshControlCenterUi(); }, openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetRenderScale:
                case HvrVoiceIntentKind.RenderScaleUp:
                case HvrVoiceIntentKind.RenderScaleDown:
                {
                    float prevRs = ActiveEyeRenderScale;
                    float targetRs = intent.Kind == HvrVoiceIntentKind.SetRenderScale
                        ? intent.FloatArgument
                        : Mathf.Clamp(prevRs + (intent.Kind == HvrVoiceIntentKind.RenderScaleUp ? +0.20f : -0.20f), 0.80f, 2.25f);
                    float appliedRs = SetEyeRenderScale(targetRs);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, $"超采样 {appliedRs:F2}x ({Mathf.RoundToInt(1600f * appliedRs)}px)", $"超采样已调至{appliedRs:F2}倍", Mathf.InverseLerp(0.80f, 2.25f, appliedRs), () => SetEyeRenderScale(prevRs), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetIpd:
                case HvrVoiceIntentKind.IpdUp:
                case HvrVoiceIntentKind.IpdDown:
                {
                    float prevIpd = _driverBridge != null ? (_driverBridge.OpticsConfig.ipd_meters * 1000f) : 64.0f;
                    float nextIpd = intent.Kind == HvrVoiceIntentKind.SetIpd
                        ? intent.FloatArgument
                        : Mathf.Clamp(prevIpd + (intent.Kind == HvrVoiceIntentKind.IpdUp ? +1.0f : -1.0f), 54f, 74f);
                    SetIpdMm(nextIpd);
                    RefreshControlCenterUi();
                    ConfirmVoiceAction(transcript, HvrIconKind.Passthrough, $"双目瞳距 {nextIpd:F1} mm", $"瞳距已调至{nextIpd:F1}毫米", Mathf.InverseLerp(54f, 74f, nextIpd), () => { SetIpdMm(prevIpd); RefreshControlCenterUi(); }, openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.DistortionOn:
                case HvrVoiceIntentKind.DistortionOff:
                {
                    bool prevDist = _driverBridge == null || _driverBridge.OpticsConfig.distortion_enabled;
                    bool nextDist = intent.Kind == HvrVoiceIntentKind.DistortionOn;
                    SetDistortion(nextDist, _driverBridge != null ? _driverBridge.OpticsConfig.k1_green : 0.048f);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, nextDist ? "短焦反畸变：开" : "直通锐利：开", nextDist ? "已开启反畸变" : "已切为直通锐利", null, () => SetDistortion(prevDist, _driverBridge != null ? _driverBridge.OpticsConfig.k1_green : 0.048f));
                    break;
                }
                case HvrVoiceIntentKind.WebZoomIn:
                case HvrVoiceIntentKind.WebZoomOut:
                case HvrVoiceIntentKind.SetWebZoom:
                {
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    int prevPct = _embeddedBrowser != null ? _embeddedBrowser.CurrentWebZoomPercent : 155;
                    int nextPct = _embeddedBrowser != null
                        ? (intent.Kind == HvrVoiceIntentKind.SetWebZoom ? _embeddedBrowser.SetWebZoomPercent(Mathf.RoundToInt(intent.FloatArgument)) : _embeddedBrowser.StepWebZoom(intent.Kind == HvrVoiceIntentKind.WebZoomIn ? +1 : -1))
                        : 155;
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, $"网页字号 {nextPct}%", $"字号已调至百分之{nextPct}", Mathf.InverseLerp(85f, 220f, nextPct), () => _embeddedBrowser?.SetWebZoomPercent(prevPct), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.ScreenFlat:
                case HvrVoiceIntentKind.ScreenCurved:
                {
                    float prevC = _embeddedBrowser != null ? _embeddedBrowser.ScreenCurvatureDeg : 22f;
                    float nextC = intent.Kind == HvrVoiceIntentKind.ScreenFlat ? 0f : 24f;
                    SetScreenCurvature(nextC);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, nextC < 1f ? "平面巨幕" : "环绕曲面巨幕", nextC < 1f ? "已切为平面屏" : "已切为曲面屏", null, () => SetScreenCurvature(prevC));
                    break;
                }
                case HvrVoiceIntentKind.WakeWordOn:
                case HvrVoiceIntentKind.WakeWordOff:
                    SetWakeWordEnabled(intent.Kind == HvrVoiceIntentKind.WakeWordOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles, intent.Kind == HvrVoiceIntentKind.WakeWordOn ? "免唤醒语音：开" : "免唤醒语音：关", intent.Kind == HvrVoiceIntentKind.WakeWordOn ? "已开启语音唤醒" : "已关闭语音唤醒");
                    break;
                case HvrVoiceIntentKind.LightsOut:
                case HvrVoiceIntentKind.LightsOn:
                {
                    bool prevL = _hallEnvironment != null && _hallEnvironment.IsLightsOut;
                    bool nextL = intent.Kind == HvrVoiceIntentKind.LightsOut;
                    SetLightsOut(nextL);
                    ConfirmVoiceAction(transcript, HvrIconKind.Moon, nextL ? "影院熄灯：纯黑" : "影院环境光：开", nextL ? "已开启影院熄灯" : "已打开环境光", null, () => SetLightsOut(prevL));
                    break;
                }
                case HvrVoiceIntentKind.WebFullscreen:
                    if (browserOpen) _embeddedBrowser.ToggleWebFullscreen();
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, "已切换网页全屏", "已切换全屏");
                    break;
                case HvrVoiceIntentKind.ScreenCloser:
                case HvrVoiceIntentKind.ScreenFarther:
                {
                    float prevD = _embeddedBrowser != null ? _embeddedBrowser.ScreenDistanceMeters : 2.65f;
                    float delta = intent.Kind == HvrVoiceIntentKind.ScreenCloser ? -0.35f : +0.35f;
                    SetScreenDistance(prevD + delta);
                    float nowD = _embeddedBrowser != null ? _embeddedBrowser.ScreenDistanceMeters : 2.65f;
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, $"巨幕距离 {nowD:F2} m", $"屏幕距离{nowD:F1}米", Mathf.InverseLerp(1.45f, 4.80f, nowD), () => SetScreenDistance(prevD), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.ScreenCycleSize:
                    CycleSizePreset();
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, "已切换巨幕尺寸", "已切换巨幕尺寸");
                    break;
                case HvrVoiceIntentKind.HideHud:
                    if (browserOpen) _embeddedBrowser.SetHudVisible(false);
                    ConfirmVoiceAction(transcript, HvrIconKind.Close, "已隐藏界面栏（中键短按唤出）", "已隐藏控制栏");
                    break;
                case HvrVoiceIntentKind.ShowHud:
                    if (browserOpen) _embeddedBrowser.SetHudVisible(true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, "已显示界面栏", "已显示控制栏");
                    break;
                case HvrVoiceIntentKind.Pause:
                    if (browserOpen) _embeddedBrowser.ToggleWebVideoPlayPause(-1);
                    ConfirmVoiceAction(transcript, HvrIconKind.Pause, "已暂停", "已暂停");
                    break;
                case HvrVoiceIntentKind.Play:
                case HvrVoiceIntentKind.TogglePlayPause:
                    if (browserOpen)
                    {
                        _embeddedBrowser.ToggleWebVideoPlayPause(1);
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, "继续播放", "继续播放");
                    }
                    else if (_catalog != null && _catalog.RecentVideos.Count > 0)
                    {
                        VrRecentVideoEntry latest = _catalog.RecentVideos[0];
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"续播：{HvrGlassTheme.Truncate(latest.DisplayTitle, 18)}", "正在继续播放上次看的影片");
                        LaunchPlayerWithVideo(latest.FilePath);
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, "暂无最近观看记录，请先挑选影片", "暂无最近观看记录");
                    }
                    break;
                case HvrVoiceIntentKind.SeekForward:
                case HvrVoiceIntentKind.SeekBackward:
                {
                    float sec = intent.FloatArgument > 0f ? intent.FloatArgument : (intent.Kind == HvrVoiceIntentKind.SeekForward ? 15f : 10f);
                    float signed = intent.Kind == HvrVoiceIntentKind.SeekForward ? sec : -sec;
                    if (browserOpen) _embeddedBrowser.SeekWebVideoRelative(signed);
                    ConfirmVoiceAction(transcript, signed >= 0 ? HvrIconKind.SeekFwd : HvrIconKind.SeekBack, signed >= 0 ? $"快进 {sec:F0} 秒" : $"快退 {sec:F0} 秒", signed >= 0 ? $"已快进{sec:F0}秒" : $"已后退{sec:F0}秒", null, () => _embeddedBrowser?.SeekWebVideoRelative(-signed));
                    break;
                }
                case HvrVoiceIntentKind.Mute:
                    if (browserOpen) _embeddedBrowser.SetMutedExplicit(true);
                    ConfirmVoiceAction(transcript, HvrIconKind.VolumeMute, "已静音", "已静音", null, () => _embeddedBrowser?.SetMutedExplicit(false));
                    break;
                case HvrVoiceIntentKind.Unmute:
                    if (browserOpen) _embeddedBrowser.SetMutedExplicit(false);
                    ConfirmVoiceAction(transcript, HvrIconKind.Volume, "已恢复声音", "已恢复声音");
                    break;
                case HvrVoiceIntentKind.PlayRecentVideo:
                    if (_catalog != null && _catalog.RecentVideos.Count > 0)
                    {
                        VrRecentVideoEntry latest = _catalog.RecentVideos[0];
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"续播：{HvrGlassTheme.Truncate(latest.DisplayTitle, 18)}", "正在续播最近看过的影片");
                        LaunchPlayerWithVideo(latest.FilePath);
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, "暂无最近观看记录", "暂无最近观看记录");
                    }
                    break;
                case HvrVoiceIntentKind.PlayClipboardUrl:
                    LaunchPlayerFromClipboardUrl();
                    break;
                case HvrVoiceIntentKind.OpenFilePicker:
                    PickVideoAndLaunchPlayer();
                    break;
                case HvrVoiceIntentKind.BrowserBack:
                    _embeddedBrowser?.GoBackInBrowser();
                    ConfirmVoiceAction(transcript, HvrIconKind.Back, "网页后退", "已返回上一页");
                    break;
                case HvrVoiceIntentKind.BrowserForward:
                    _embeddedBrowser?.GoForwardInBrowser();
                    ConfirmVoiceAction(transcript, HvrIconKind.Forward, "网页前进", "已前进一页");
                    break;
                case HvrVoiceIntentKind.BrowserReload:
                    _embeddedBrowser?.ReloadBrowser();
                    ConfirmVoiceAction(transcript, HvrIconKind.Reload, "正在刷新网页", "正在刷新");
                    break;
                case HvrVoiceIntentKind.ScrollTop:
                    _embeddedBrowser?.ScrollWebPageToTop();
                    ConfirmVoiceAction(transcript, HvrIconKind.ChevronDown, "已回到网页顶部", string.Empty);
                    break;
                case HvrVoiceIntentKind.ScrollDown:
                    _embeddedBrowser?.ScrollWebPage(-420);
                    ConfirmVoiceAction(transcript, HvrIconKind.ChevronDown, "向下滚动", string.Empty);
                    break;
                case HvrVoiceIntentKind.ScrollUp:
                    _embeddedBrowser?.ScrollWebPage(+420);
                    ConfirmVoiceAction(transcript, HvrIconKind.ChevronDown, "向上滚动", string.Empty);
                    break;
                case HvrVoiceIntentKind.Vio6DofOn:
                case HvrVoiceIntentKind.Vio6DofOff:
                    SetStereoVio6Dof(intent.Kind == HvrVoiceIntentKind.Vio6DofOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Recenter, intent.Kind == HvrVoiceIntentKind.Vio6DofOn ? "6DoF VIO：开" : "纯 3DoF IMU", intent.Kind == HvrVoiceIntentKind.Vio6DofOn ? "已开启6DoF" : "已切为3DoF");
                    break;
                case HvrVoiceIntentKind.DiagnosticsOn:
                case HvrVoiceIntentKind.DiagnosticsOff:
                    FindObjectOfType<HvrDiagnosticsHud>(true)?.SetHudVisible(intent.Kind == HvrVoiceIntentKind.DiagnosticsOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sliders, intent.Kind == HvrVoiceIntentKind.DiagnosticsOn ? "帧率诊断：开" : "帧率诊断：关", string.Empty);
                    break;
                case HvrVoiceIntentKind.ExitVrSystem:
                    RequestExitDesktop();
                    break;
                default:
                    if (!string.IsNullOrWhiteSpace(intent.CleanText))
                    {
                        DispatchAiAssistantQuery(intent.CleanText, HvrAiVisualSource.None);
                    }
                    break;
            }
        }

        /// <summary>
        /// 双轨语音反馈：
        /// - 默认沉浸静默风：清脆极轻“哒”声 + 眼前极简磨砂数值胶囊（含可点击撤销），绝不压低电影声音！
        /// - 可选语音播报风：在设置中切换后，播报晓晓柔和语音确认。
        /// </summary>
        private void ConfirmVoiceAction(
            string recognizedTranscript,
            HvrIconKind icon,
            string visualSummary,
            string spokenSummary,
            float? numeric01 = null,
            Action undoAction = null,
            bool openFineTuneWindow = false)
        {
            if (undoAction != null)
            {
                _voiceUndo.Record(visualSummary, undoAction);
            }

            if (!string.IsNullOrWhiteSpace(visualSummary))
            {
                _lastSystemNotice = visualSummary.Trim();
            }

            _voiceHud?.ShowSilentControlFeedback(icon, visualSummary, numeric01, undoAction, openFineTuneWindow ? 4.5f : 2.8f);

            if (HvrUiPreferences.IsImmersiveSilentVoice)
            {
                HvrUiAudioFeedback.PlaySilentVoiceAck();
            }
            else if (!string.IsNullOrWhiteSpace(spokenSummary))
            {
                _voiceService?.SpeakQuickFeedbackAsync(spokenSummary);
            }

            // 同步本地 <1ms 操作写入 AI 多轮上下文，并对连续参数类调节自动开启 5 秒免唤醒微调窗！
            _voiceService?.RecordLocalActionContext(visualSummary, openFineTuneWindow);
        }

        private void DispatchAiAssistantQuery(string query, HvrAiVisualSource visualSource)
        {
            if (_voiceService == null) _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);

            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;
            bool desktopOpen = _virtualCinema != null && _virtualCinema.IsActive;
            string imageB64 = string.Empty;

            if (visualSource == HvrAiVisualSource.ActiveScreen)
            {
                if (browserOpen) imageB64 = _embeddedBrowser.CaptureBrowserFrameJpegBase64();
                else if (desktopOpen) imageB64 = _virtualCinema.CaptureDesktopFrameJpegBase64();
            }

            var ctx = new HvrAiAppContext
            {
                app = "vr-home",
                active_view = browserOpen ? "browser" : (desktopOpen ? "desktop_cinema" : "dashboard"),
                current_url = browserOpen ? (_embeddedBrowser.CurrentUrl ?? string.Empty) : string.Empty,
                current_title = browserOpen ? (_embeddedBrowser.CurrentTitle ?? string.Empty) : "HVR 空间主页",
                reclined_mode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                bare_glasses_166g = _driverBridge != null && _driverBridge.HasFreshTelemetry
                    ? _driverBridge.Telemetry.bare_glasses_mode
                    : HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                passthrough_mode = (int)_activePassthroughMode,
                left_diopter_deg = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : HvrPassthroughRuntimeBridge.LeftDiopterDeg,
                right_diopter_deg = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : HvrPassthroughRuntimeBridge.RightDiopterDeg,
                brightness = _driverBridge != null ? _driverBridge.OpticsConfig.brightness : 1.12f,
                sharpness = _driverBridge != null ? _driverBridge.OpticsConfig.sharpness : 0.55f,
                render_scale = ActiveEyeRenderScale,
                eye_pixel_size = Mathf.RoundToInt(1600f * ActiveEyeRenderScale),
                ipd_mm = _driverBridge != null ? (_driverBridge.OpticsConfig.ipd_meters * 1000f) : 64.0f,
                distortion_enabled = _driverBridge == null || _driverBridge.OpticsConfig.distortion_enabled,
                screen_distance_m = browserOpen ? _embeddedBrowser.ScreenDistanceMeters : 2.65f,
                web_zoom_pct = browserOpen ? _embeddedBrowser.CurrentWebZoomPercent : 155,
                comfort_panel_open = IsControlCenterOpen,
                is_playing = browserOpen,
                recent_video_count = _catalog != null ? _catalog.RecentVideos.Count : 0,
                recent_video_titles = BuildRecentVideosSummary(),
                compositor_fps = _driverBridge != null && _driverBridge.HasFreshTelemetry && _driverBridge.Telemetry.compositor_fps > 1f
                    ? _driverBridge.Telemetry.compositor_fps
                    : (1f / Mathf.Max(0.001f, Time.smoothDeltaTime)),
                vio_tracking_active = _driverBridge != null && _driverBridge.HasFreshTelemetry && _driverBridge.Telemetry.vio_tracking_active,
                tracking_mode = _driverBridge != null && _driverBridge.HasFreshTelemetry
                    ? _driverBridge.GetFriendlyTrackingModeLabel()
                    : (_trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "Desktop"),
                video_resolution = browserOpen ? "2560x1440 (WebView2)" : (desktopOpen ? "Desktop Mirror" : string.Empty),
                live_subtitles_enabled = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled,
                last_system_notice = _lastSystemNotice ?? string.Empty
            };

            _voiceService.AskAiAssistant(query, visualSource, imageB64, ctx);
        }

        private string BuildRecentVideosSummary()
        {
            if (_catalog == null || _catalog.RecentVideos.Count == 0) return string.Empty;
            var sb = new System.Text.StringBuilder(256);
            int max = Mathf.Min(6, _catalog.RecentVideos.Count);
            for (int i = 0; i < max; i++)
            {
                VrRecentVideoEntry v = _catalog.RecentVideos[i];
                if (i > 0) sb.Append("; ");
                sb.Append(i + 1).Append('.').Append(v.DisplayTitle);
                if (v.DurationSeconds > 1.0)
                {
                    int pct = Mathf.RoundToInt(Mathf.Clamp01((float)(v.LastPositionSeconds / v.DurationSeconds)) * 100f);
                    sb.Append('(').Append(pct).Append("%)");
                }
            }
            return sb.ToString();
        }

        private void HandleAiResponseReady(HvrAiAssistantResponse resp)
        {
            SyncVoiceAndPassthroughUi();
            if (resp != null && resp.actions != null && resp.actions.Length > 0)
            {
                ExecuteAiAgentActions(resp.actions);
            }
        }

        public int ExecuteAiAgentActions(HvrAiAgentAction[] actions)
        {
            if (actions == null || actions.Length == 0) return 0;

            // 快照可逆硬件/场景状态，使多步场景宏（如“睡觉看片了”）支持一键完整撤销！
            float snapBr = _driverBridge != null ? _driverBridge.OpticsConfig.brightness : 1.12f;
            float snapSh = _driverBridge != null ? _driverBridge.OpticsConfig.sharpness : 0.55f;
            float snapIpd = _driverBridge != null ? (_driverBridge.OpticsConfig.ipd_meters * 1000f) : 64.0f;
            bool snapDist = _driverBridge == null || _driverBridge.OpticsConfig.distortion_enabled;
            float snapK1 = _driverBridge != null ? _driverBridge.OpticsConfig.k1_green : 0.048f;
            bool snapVio = _driverBridge == null || _driverBridge.HidConfig.enable_stereo_vio_6dof;
            float snapRs = ActiveEyeRenderScale;
            bool snapRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
            HvrPassthroughMode snapPt = _activePassthroughMode;
            bool snapLights = _hallEnvironment != null && _hallEnvironment.IsLightsOut;
            float snapDistM = _embeddedBrowser != null ? _embeddedBrowser.ScreenDistanceMeters : 2.65f;
            float snapCurve = _embeddedBrowser != null ? _embeddedBrowser.ScreenCurvatureDeg : 22f;
            int snapZoom = _embeddedBrowser != null ? _embeddedBrowser.CurrentWebZoomPercent : 175;
            float snapDiopL = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : HvrPassthroughRuntimeBridge.LeftDiopterDeg;
            float snapDiopR = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : HvrPassthroughRuntimeBridge.RightDiopterDeg;
            bool snapLiveSub = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled;
            bool anyReversibleChanged = false;

            int executed = 0;
            for (int i = 0; i < actions.Length; i++)
            {
                HvrAiAgentAction act = actions[i];
                if (act == null || string.IsNullOrWhiteSpace(act.tool)) continue;

                string tool = act.tool.Trim().ToLowerInvariant();
                bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;

                switch (tool)
                {
                    case "search_bilibili":
                        if (!string.IsNullOrWhiteSpace(act.query))
                        {
                            if (!browserOpen) EnterEmbeddedBrowser(null);
                            _embeddedBrowser?.SearchOnBilibili(act.query);
                            executed++;
                        }
                        break;
                    case "search_youtube":
                        if (!string.IsNullOrWhiteSpace(act.query))
                        {
                            if (!browserOpen) EnterEmbeddedBrowser(null);
                            _embeddedBrowser?.SearchOnYouTube(act.query);
                            executed++;
                        }
                        break;
                    case "navigate_url":
                        if (string.Equals(act.url, "desktop_mirror", StringComparison.OrdinalIgnoreCase)) { EnterVirtualDesktopCinema(); executed++; }
                        else if (string.Equals(act.url, "browser", StringComparison.OrdinalIgnoreCase)) { EnterEmbeddedBrowser(null); executed++; }
                        else if (IsSupportedOnlineUrl(act.url)) { EnterEmbeddedBrowser(act.url.Trim()); executed++; }
                        break;
                    case "browser_action":
                    {
                        string bcmd = (act.command ?? string.Empty).Trim().ToLowerInvariant();
                        if (bcmd == "open") { EnterEmbeddedBrowser(null); executed++; }
                        else if (browserOpen)
                        {
                            if (bcmd == "back") _embeddedBrowser.GoBackInBrowser();
                            else if (bcmd == "forward") _embeddedBrowser.GoForwardInBrowser();
                            else if (bcmd == "reload") _embeddedBrowser.ReloadBrowser();
                            else if (bcmd == "scroll_down") _embeddedBrowser.ScrollWebPage(-420 * Mathf.Max(1, act.scroll_steps));
                            else if (bcmd == "scroll_up") _embeddedBrowser.ScrollWebPage(+420 * Mathf.Max(1, act.scroll_steps));
                            else if (bcmd == "scroll_top") _embeddedBrowser.ScrollWebPageToTop();
                            else if (bcmd == "click_video") _embeddedBrowser.ClickVideoCardByIndex(Mathf.Max(1, act.index));
                            else if (bcmd == "danmaku_on") _embeddedBrowser.SetWebDanmakuEnabled(true);
                            else if (bcmd == "danmaku_off") _embeddedBrowser.SetWebDanmakuEnabled(false);
                            else if (bcmd == "highest_quality") _embeddedBrowser.SetWebHighestQuality();
                            else if (bcmd == "skip_intro") _embeddedBrowser.SkipWebIntroSeconds(act.seek_delta_sec > 5f ? act.seek_delta_sec : 90f);
                            executed++;
                        }
                        break;
                    }
                    case "set_live_subtitles":
                        _voiceService?.SetLiveSubtitlesEnabled(act.enabled, act.target_lang);
                        if (act.enabled)
                        {
                            if (act.pinned) _liveSubtitleOverlay?.SetPinned(true);
                            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
                        }
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_diagnostics_hud":
                        FindObjectOfType<HvrDiagnosticsHud>(true)?.SetHudVisible(act.enabled);
                        executed++;
                        break;
                    case "open_settings_panel":
                        if (act.enabled) OpenControlCenterCategory(HvrSettingsCategory.DisplayComfort);
                        else CloseControlCenter();
                        executed++;
                        break;
                    case "open_calibration_panel":
                        if (act.enabled) OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
                        else CloseControlCenter();
                        executed++;
                        break;
                    case "reset_optics":
                        ResetToRecommendedDefaults();
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "open_in_3d_cinema":
                        if (browserOpen) _embeddedBrowser.OpenCurrentVideoInVr3DPlayer();
                        else LaunchPlayerFromClipboardOrPicker();
                        executed++;
                        break;
                    case "return_home":
                        ShowMainDesktop();
                        executed++;
                        break;
                    case "set_passthrough":
                    {
                        string m = (act.mode ?? string.Empty).Trim().ToLowerInvariant();
                        HvrPassthroughMode pt = m == "full" ? HvrPassthroughMode.FullStereo
                            : (m == "desk" ? HvrPassthroughMode.DeskPortal : HvrPassthroughMode.Off);
                        SetPassthroughMode(pt, suppressHudBanner: true);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    }
                    case "set_reclined_mode":
                        SetReclinedMode(act.enabled, suppressHudBanner: true);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_diopter":
                        SetDiopterPrescription(act.left_deg, act.right_deg, true, showOsd: false);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_lights_out":
                        SetLightsOut(act.enabled);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_optics_tuning":
                        if (_driverBridge != null)
                        {
                            _driverBridge.LoadConfigs();
                            float br = act.brightness > 0.1f ? act.brightness : _driverBridge.OpticsConfig.brightness;
                            float sh = act.sharpness >= 0f ? act.sharpness : _driverBridge.OpticsConfig.sharpness;
                            _driverBridge.SetVisualTuning(br, sh);
                            if (act.ipd_mm >= 54f && act.ipd_mm <= 74f) _driverBridge.SetIpdMillimeters(act.ipd_mm);
                            if (act.distortion_mode == 0 || act.distortion_mode == 1) _driverBridge.SetDistortion(act.distortion_mode == 1, _driverBridge.OpticsConfig.k1_green);
                            if (act.vio_6dof_mode == 0 || act.vio_6dof_mode == 1) _driverBridge.SetStereoVioEnabled(act.vio_6dof_mode == 1);
                            if (act.render_scale >= 0.80f && act.render_scale <= 2.25f) SetEyeRenderScale(act.render_scale);
                            RefreshControlCenterUi();
                            anyReversibleChanged = true;
                            executed++;
                        }
                        break;
                    case "adjust_screen":
                        if (act.distance_m >= 1.40f && act.distance_m <= 4.80f) SetScreenDistance(act.distance_m);
                        else if (Mathf.Abs(act.distance_delta_m) > 0.01f && _embeddedBrowser != null) _embeddedBrowser.StepScreenDistance(act.distance_delta_m);
                        if (!string.IsNullOrWhiteSpace(act.size_preset)) _embeddedBrowser?.SetSizePresetByName(act.size_preset);
                        else if (act.cycle_size) CycleSizePreset();
                        if (act.curve_deg >= 0f) SetScreenCurvature(act.curve_deg);
                        if (act.web_zoom_pct >= 80 && act.web_zoom_pct <= 220) SetWebZoomPercent(act.web_zoom_pct);
                        if (act.recenter) TriggerRecenter();
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "launch_media":
                    {
                        string src = (act.source ?? string.Empty).Trim().ToLowerInvariant();
                        if (src == "recent")
                        {
                            if (_catalog != null && _catalog.RecentVideos.Count > 0)
                            {
                                int idx = Mathf.Clamp(act.recent_index, 0, _catalog.RecentVideos.Count - 1);
                                LaunchPlayerWithVideo(_catalog.RecentVideos[idx].FilePath);
                                executed++;
                            }
                        }
                        else if (src == "clipboard")
                        {
                            LaunchPlayerFromClipboardUrl();
                            executed++;
                        }
                        else if (src == "file_picker")
                        {
                            PickVideoAndLaunchPlayer();
                            executed++;
                        }
                        else if (src == "local_player")
                        {
                            VrHomeAppEntry player = _catalog?.FindAppById("vr-player");
                            if (player != null) { LaunchApp(player, null); executed++; }
                        }
                        break;
                    }
                    case "playback_control":
                    {
                        string cmd = (act.command ?? string.Empty).Trim().ToLowerInvariant();
                        if (browserOpen)
                        {
                            if (cmd == "pause") _embeddedBrowser.ToggleWebVideoPlayPause(-1);
                            else if (cmd == "play") _embeddedBrowser.ToggleWebVideoPlayPause(1);
                            else if (cmd == "toggle") _embeddedBrowser.ToggleWebVideoPlayPause(0);
                            else if (cmd == "mute") _embeddedBrowser.SetMutedExplicit(true);
                            else if (cmd == "unmute") _embeddedBrowser.SetMutedExplicit(false);
                            else if (cmd == "web_fullscreen") _embeddedBrowser.ToggleWebFullscreen();
                            if (Mathf.Abs(act.seek_delta_sec) > 0.5f) _embeddedBrowser.SeekWebVideoRelative(act.seek_delta_sec);
                            executed++;
                        }
                        else if ((cmd == "play" || cmd == "toggle") && _catalog != null && _catalog.RecentVideos.Count > 0)
                        {
                            LaunchPlayerWithVideo(_catalog.RecentVideos[0].FilePath);
                            executed++;
                        }
                        break;
                    }
                    case "open_ai_config":
                        OpenAiConfigOnDesktop();
                        executed++;
                        break;
                    case "exit_vr_system":
                        RequestExitDesktop();
                        executed++;
                        break;
                }
            }

            if (anyReversibleChanged)
            {
                Action compositeUndo = () =>
                {
                    SetBrightness(snapBr);
                    SetSharpness(snapSh);
                    SetIpdMm(snapIpd);
                    SetDistortion(snapDist, snapK1);
                    SetStereoVio6Dof(snapVio);
                    SetEyeRenderScale(snapRs);
                    SetReclinedMode(snapRec, suppressHudBanner: true);
                    SetPassthroughMode(snapPt, suppressHudBanner: true);
                    SetLightsOut(snapLights);
                    SetScreenDistance(snapDistM);
                    SetScreenCurvature(snapCurve);
                    SetWebZoomPercent(snapZoom);
                    SetDiopterPrescription(snapDiopL, snapDiopR, true, showOsd: false);
                    _voiceService?.SetLiveSubtitlesEnabled(snapLiveSub);
                    RefreshControlCenterUi();
                };
                _voiceUndo.Record("AI 场景调整", compositeUndo);
                _voiceHud?.AttachUndoToActiveCard(compositeUndo);
            }

            return executed;
        }

        private void PollVoicePassthroughAndRemoteActions()
        {
            if (_input == null) return;

            if (_input.VoiceTriggerDown) { ToggleVoiceListening(); return; }
            if (_input.PassthroughToggleDown) { CyclePassthroughMode(); return; }

            HvrRemoteActionFlags acts = _input.RemoteActionsDown;
            if (acts == HvrRemoteActionFlags.None) return;

            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;
            if ((acts & HvrRemoteActionFlags.HomeMenu) != 0)
            {
                if (browserOpen || (_virtualCinema != null && _virtualCinema.IsActive)) ShowMainDesktop();
                else ToggleControlCenter();
            }
            if ((acts & HvrRemoteActionFlags.Back) != 0)
            {
                if (_voiceService != null && _voiceService.IsSpeaking) _voiceService.StopSpeaking();
                else if (_vrMediaPicker != null && _vrMediaPicker.IsOpen) _vrMediaPicker.Close();
                else if (IsControlCenterOpen) CloseControlCenter();
                else if (browserOpen && _embeddedBrowser.IsVirtualKeyboardOpen) _embeddedBrowser.ToggleVirtualKeyboard();
                else if (browserOpen) _embeddedBrowser.ToggleHudVisible();
            }
            if ((acts & HvrRemoteActionFlags.PlayPause) != 0 && browserOpen) _embeddedBrowser.ToggleWebVideoPlayPause(0);
        }

        private void UpdateSixDofVisualFeedback()
        {
            if (_hallEnvironment == null) return;
            if (_driverBridge != null && _driverBridge.HasFreshTelemetry)
            {
                var t = _driverBridge.Telemetry;
                Vector3 delta = new Vector3(t.head_x, t.head_y - _driverBridge.OpticsConfig.standing_eye_height_meters, t.head_z);
                _hallEnvironment.UpdateSixDofBeacon(delta, t.vio_tracking_active);
            }
            else if (_input != null)
            {
                _hallEnvironment.UpdateSixDofBeacon(_input.HeadWorldPosition - new Vector3(0f, 1.25f, 0f), false);
            }
        }

        private bool IsSelfOrEmbeddedBrowserForeground()
        {
            if (Application.isFocused) return true;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                GetWindowThreadProcessId(fg, out uint pid);
                return pid != 0 && pid == _selfProcessId;
            }
            catch { return false; }
        }

        private void PollShortcuts()
        {
            bool canReadWin32Keys = IsSelfOrEmbeddedBrowserForeground();
            bool rawEsc = canReadWin32Keys && (HvrDesktopCaptureNative.GetAsyncKeyState(0x1B) & 0x8000) != 0;
            bool rawHome = canReadWin32Keys && (HvrDesktopCaptureNative.GetAsyncKeyState(0x24) & 0x8000) != 0;
            bool escTriggered = Input.GetKeyDown(KeyCode.Escape) || (rawEsc && !_prevGlobalEscDown);
            bool homeTriggered = Input.GetKeyDown(KeyCode.Home) || (rawHome && !_prevGlobalHomeDown);
            _prevGlobalEscDown = rawEsc;
            _prevGlobalHomeDown = rawHome;

            if (homeTriggered) { ShowMainDesktop(); return; }

            if (escTriggered)
            {
                if (_voiceService != null && _voiceService.IsSpeaking) _voiceService.StopSpeaking();
                else if (_vrMediaPicker != null && _vrMediaPicker.IsOpen) _vrMediaPicker.Close();
                else if (IsControlCenterOpen) CloseControlCenter();
                else if (_embeddedBrowser != null && _embeddedBrowser.IsActive) ShowMainDesktop();
                else if (_virtualCinema != null && _virtualCinema.IsActive) ShowMainDesktop();
                else RequestExitDesktop();
                return;
            }

            if (HvrUnifiedInputManager.SuppressKeyboardSelect) return;

            if (Input.GetKeyDown(KeyCode.R)) TriggerRecenter();
            else if (Input.GetKeyDown(KeyCode.U)) ToggleReclinedMode();
            else if (Input.GetKeyDown(KeyCode.Alpha1))
            {
                VrHomeAppEntry player = _catalog?.FindAppById("vr-player");
                if (player != null) LaunchApp(player, null);
            }
            else if (Input.GetKeyDown(KeyCode.Alpha2)) EnterEmbeddedBrowser(null);
            else if (Input.GetKeyDown(KeyCode.O)) PickVideoAndLaunchPlayer();
            else if (Input.GetKeyDown(KeyCode.V)) LaunchPlayerFromClipboardUrl();
            else if (Input.GetKeyDown(KeyCode.C)) OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
            else if (Input.GetKeyDown(KeyCode.F5)) _dashboard?.RefreshCatalogLists();
        }

        private void PollGlobalCinemaHotkeys()
        {
            if (_virtualCinema == null || !_virtualCinema.IsActive)
            {
                _prevF4Down = _prevF6Down = _prevF7Down = _prevF8Down = false;
                return;
            }

            bool altHeld = (HvrDesktopCaptureNative.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool f4 = !altHeld && (HvrDesktopCaptureNative.GetAsyncKeyState(0x73) & 0x8000) != 0;
            bool f6 = (HvrDesktopCaptureNative.GetAsyncKeyState(0x75) & 0x8000) != 0;
            bool f7 = (HvrDesktopCaptureNative.GetAsyncKeyState(0x76) & 0x8000) != 0;
            bool f8 = (HvrDesktopCaptureNative.GetAsyncKeyState(0x77) & 0x8000) != 0;

            if (f4 && !_prevF4Down) TriggerRecenter();
            if (f6 && !_prevF6Down) ShowMainDesktop();
            if (f7 && !_prevF7Down) _virtualCinema.ToggleLightsOut();
            if (f8 && !_prevF8Down) LaunchPlayerFromClipboardUrl();

            _prevF4Down = f4; _prevF6Down = f6; _prevF7Down = f7; _prevF8Down = f8;
        }

        private void ScheduleQuitForHandoff()
        {
            if (Application.isEditor) return;
            _pendingQuitDelay = 0.18f;
        }

        private static void PerformSafeQuit()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        private void HandleTrackingModeChanged(HvrTrackingMode previous, HvrTrackingMode current)
        {
            Debug.Log($"[HVR Spatial OS] 追踪模式切换：{previous} -> {current}");
        }
    }
}
