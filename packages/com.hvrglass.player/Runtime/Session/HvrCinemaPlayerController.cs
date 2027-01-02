using System;
using System.IO;
using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Player.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;

namespace HvrGlass.Player
{
    /// <summary>
    /// 【VR视频播放器 V2】全栈业务总控制器（对标 HereSphere / SKYBOX / DeoVR）：
    /// - 严格复用 com.hvrglass.core / input / ui 共享框架（90Hz 总管、3DoF/6DoF/桌面三模输入、±25° 甜区 UI、F12 诊断）；
    /// - 解耦解码层 IVrVideoBackend（默认 Unity WMF 硬解，预留 VLC-Unity / FFmpeg 扩展模板）；
    /// - 集成 MP4 sv3d/st3d/XMP 容器解析、单片记忆与自动断点续播、实时视线中心 NCC 自动防斗鸡眼对焦、
    ///   AMD CAS 对比度自适应锐化、外挂 .srt/.vtt/.ass 甜区字幕、同目录播放列表与 A-B 片段循环。
    /// </summary>
    public sealed partial class HvrCinemaPlayerController : MonoBehaviour, IHvrControlCenterHost
    {
        private static readonly float[] PlaybackSpeedSteps = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f };

        [Header("Decoding Backend (预留未来扩展至 libVLC / FFmpeg)")]
        [SerializeField]
        private VrVideoBackendKind _preferredBackend = VrVideoBackendKind.UnityNative;

        [Header("Startup Options")]
        [SerializeField]
        private string _initialVideoPath = string.Empty;

        [SerializeField]
        private bool _showCalibrationPatternOnIdle = true;

        private IHvrInputService _input;
        private HvrDisplayGovernor _displayGovernor;
        private HvrTrackingModeDetector _trackingDetector;

        private IVrVideoBackend _backend;
        private VrVideoProjectionRig _projectionRig;
        private VrStereoAutofocusEngine _autofocusEngine;
        private VrPlayerControlBar _controlBar;
        private VrSubtitleOverlay _subtitleOverlay;
        private HvrVoiceAssistantService _voiceService;
        private HvrVoiceFloatingHud _voiceHud;
        private HvrLiveSubtitleOverlay _liveSubtitleOverlay;
        private readonly HvrVoiceUndoManager _voiceUndo = new HvrVoiceUndoManager();
        private string _lastSystemNotice = string.Empty;
        private HvrPassthroughMode _passthroughMode = HvrPassthroughMode.Off;
        private float _passthroughPollTimer;
        private bool _wasBareGlasses166gMode;
        private bool _bareSnapshotInitialized;
        private float _lastDiopterOsdTime = -10f;

        private VrVideoMemoryStore _memoryStore;
        private VrOnlineStreamResolver _onlineResolver;
        private readonly VrSubtitleEngine _subtitleEngine = new VrSubtitleEngine();
        private readonly VrPlaylistManager _playlist = new VrPlaylistManager();
        private VrOnlineResolvedMedia _pendingOnlineMetadata;

        private Texture2D _activeTestPatternTex;
        private bool _isTestPatternActive;
        private VrVideoFormatGuess _currentFormatGuess;
        private bool _isManualFormatOverride;
        private bool _loadedFromMemory;
        private double _pendingResumeSeconds;
        private string _activeMediaPath = string.Empty;

        private int _speedIndex = 2; // 1.0x
        private float _thumbstickSeekCooldown;
        private float _progressSaveTimer;

        private readonly object _pickerLock = new object();
        private bool _hasPickedFileResult;
        private string _pickedFileResult;

        private IHvrCinemaPlayerHost _host;
        private bool _isEmbeddedMode;
        private bool _isSessionActive = true;
        private bool _ownsVoiceSubscriptions = true;
        private bool _initialized;
        private GameObject _cinemaVisualRoot;

        public IVrVideoBackend VideoBackend => _backend;
        public VrVideoProjectionRig ProjectionRig => _projectionRig;
        public VrPlayerControlBar ControlBar => _controlBar;
        public VrVideoMemoryStore MemoryStore => _memoryStore;
        public VrOnlineStreamResolver OnlineResolver => _onlineResolver;
        public VrPlaylistManager Playlist => _playlist;
        public bool IsEmbeddedMode => _isEmbeddedMode;
        public bool IsCinemaSessionActive => _isSessionActive;
        public bool IsTestPatternActive => _isTestPatternActive;
        public bool IsManualFormatOverride => _isManualFormatOverride;
        public bool IsAutofocusEnabled => _autofocusEngine != null && _autofocusEngine.AutofocusEnabled;
        public bool HasLoadedSubtitles => _subtitleEngine.HasSubtitles;
        public bool AreSubtitlesEnabled => _subtitleOverlay != null && _subtitleOverlay.SubtitlesEnabled;
        public bool IsVoiceListening => _voiceService != null && _voiceService.IsListening;
        public HvrPassthroughMode ActivePassthroughMode => _passthroughMode;

        /// <summary>
        /// 同进程嵌入初始化（由 vr-home 调用）：复用宿主已连好的语音 WebSocket、悬浮 HUD 与 OpenXR 会话，
        /// 初始处于休眠状态且不创建视频解码器，等用户真正进入 3D 影院时再按需热启。
        /// </summary>
        public void ConfigureEmbedded(
            IHvrCinemaPlayerHost host,
            HvrVoiceAssistantService sharedVoice,
            HvrVoiceFloatingHud sharedVoiceHud,
            HvrLiveSubtitleOverlay sharedLiveSubtitles)
        {
            _host = host;
            _isEmbeddedMode = host != null && host.IsEmbeddedMode;
            _isSessionActive = false;
            _voiceService = sharedVoice;
            _voiceHud = sharedVoiceHud;
            _liveSubtitleOverlay = sharedLiveSubtitles;
            _ownsVoiceSubscriptions = false;
            EnsureCoreComponentsInitialized();
            SetVisualSubtreeActive(false);
        }

        private void Start()
        {
            if (_isEmbeddedMode)
            {
                EnsureCoreComponentsInitialized();
                if (!_isSessionActive) SetVisualSubtreeActive(false);
                return;
            }

            EnsureCoreComponentsInitialized();
            _isSessionActive = true;
            SetVisualSubtreeActive(true);
            EnsureBackendCreated();

            // 7. 检查命令行传参（支持直接将视频拖到桌面快捷方式或 vr-player.exe 上打开）
            string startupMedia = ResolveStartupMediaPath();
            if (!string.IsNullOrEmpty(startupMedia))
            {
                OpenVideo(startupMedia);
            }
            else if (_showCalibrationPatternOnIdle)
            {
                ActivateTestPattern();
                _controlBar.ShowStatusToast("已加载光学测试图 · 按 [O] 选片或点击【片库 / 最近播放】", false, 6.0f);
            }

            Debug.Log($"[VR视频播放器] V2 启动完成 | 后端: {(_backend != null ? _backend.BackendDisplayName : "None")} | 超采样: {_memoryStore.Global.EyeRenderScale:F2}x | 追踪模式: {(_trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "DesktopSimulator")}");
        }

        private void EnsureCoreComponentsInitialized()
        {
            if (_initialized) return;
            _initialized = true;

            HvrServiceRegistry.TryResolve(out _input);
            HvrServiceRegistry.TryResolve(out _displayGovernor);
            if (HvrServiceRegistry.TryResolve(out _trackingDetector))
            {
                _trackingDetector.OnTrackingModeChanged += HandleTrackingModeChanged;
            }

            // 1. 加载全局光学偏好、单片记忆库与 YouTube/Bilibili 在线解析器
            _memoryStore = new VrVideoMemoryStore();
            _onlineResolver = new VrOnlineStreamResolver();
            if (!_isEmbeddedMode && _displayGovernor != null && _memoryStore.Global.EyeRenderScale >= 0.8f)
            {
                _displayGovernor.SetRenderScale(_memoryStore.Global.EyeRenderScale);
            }

            _cinemaVisualRoot = new GameObject("HvrCinemaVisualRoot");
            _cinemaVisualRoot.transform.SetParent(transform, false);

            // 3. 创建投影、CAS 锐化与立体舒适度渲染系统
            GameObject projGo = new GameObject("VrVideoProjectionRig");
            projGo.transform.SetParent(_cinemaVisualRoot.transform, false);
            _projectionRig = projGo.AddComponent<VrVideoProjectionRig>();
            _projectionRig.SetCinemaEnvironmentEnabled(_memoryStore.Global.CinemaEnvironmentEnabled);

            VrImageSettings initImg = VrImageSettings.Default;
            initImg.Sharpness = _memoryStore.Global.DefaultSharpness;
            _projectionRig.SetImageSettings(initImg);

            // 4. 创建实时视线中心 NCC 自动防斗鸡眼引擎
            GameObject afGo = new GameObject("VrStereoAutofocusEngine");
            afGo.transform.SetParent(_cinemaVisualRoot.transform, false);
            _autofocusEngine = afGo.AddComponent<VrStereoAutofocusEngine>();
            _autofocusEngine.Initialize(_projectionRig, _backend);
            _autofocusEngine.SetEnabled(_memoryStore.Global.AutofocusEnabled);

            // 5. 创建华为 VR Glass 甜区外挂字幕叠加层
            GameObject subGo = new GameObject("VrSubtitleOverlay");
            subGo.transform.SetParent(_cinemaVisualRoot.transform, false);
            _subtitleOverlay = subGo.AddComponent<VrSubtitleOverlay>();
            _subtitleOverlay.Initialize(_backend, _subtitleEngine);
            _subtitleOverlay.SetEnabled(_memoryStore.Global.SubtitlesEnabled);
            _subtitleOverlay.SetFontSize(_memoryStore.Global.SubtitleFontSize);
            _subtitleOverlay.SetVerticalOffset(_memoryStore.Global.SubtitleVerticalOffset);

            // 6. 创建华为 VR Glass ±25° 光学甜区播控 UI
            GameObject uiGo = new GameObject("VrPlayerControlBar");
            uiGo.transform.SetParent(_cinemaVisualRoot.transform, false);
            _controlBar = uiGo.AddComponent<VrPlayerControlBar>();
            _controlBar.Initialize(_backend, _projectionRig, this);

            // 6b. 独立进程模式挂载语音服务；同进程嵌入模式由宿主复用同一 WebSocket
            if (_ownsVoiceSubscriptions)
            {
                _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
                _voiceService.OnTranscriptReady += HandleVoiceTranscriptReady;
                _voiceService.OnAiResponseReady += HandleAiResponseReady;
                _voiceService.OnStateChanged += HandleVoiceStateChanged;
                _voiceHud = HvrVoiceFloatingHud.EnsureInstalled(transform, _voiceService);
                _liveSubtitleOverlay = HvrLiveSubtitleOverlay.EnsureInstalled(transform, _voiceService);
            }
            HvrPassthroughRuntimeBridge.PollLiveMode(out _passthroughMode);
        }

        private void EnsureBackendCreated()
        {
            if (_backend != null) return;
            _backend = VrVideoBackendFactory.Create(_preferredBackend, transform);
            _backend.Volume = _memoryStore != null ? _memoryStore.Global.Volume : 0.85f;
            SubscribeBackendEvents();
            _autofocusEngine?.RebindBackend(_backend);
            _subtitleOverlay?.RebindBackend(_backend);
            _controlBar?.RebindBackend(_backend);
        }

        private void DisposeBackendAndReleaseDecoder()
        {
            _onlineResolver?.Cancel();
            UnsubscribeBackendEvents();
            if (_backend != null)
            {
                _backend.Dispose();
                _backend = null;
            }
            _autofocusEngine?.RebindBackend(null);
            _subtitleOverlay?.RebindBackend(null);
            _controlBar?.RebindBackend(null);
            _projectionRig?.SetVideoTexture(null, 16f / 9f);
            ReleaseTestPatternTexture();
            _isTestPatternActive = false;
            _activeMediaPath = string.Empty;
        }

        private void SetVisualSubtreeActive(bool active)
        {
            if (_cinemaVisualRoot != null && _cinemaVisualRoot.activeSelf != active)
            {
                _cinemaVisualRoot.SetActive(active);
            }
        }

        public void ActivateEmbeddedSession(string optionalMediaPath, bool openBrowserDrawerIfEmpty = false)
        {
            EnsureCoreComponentsInitialized();
            _memoryStore?.Load();
            _isSessionActive = true;
            SetVisualSubtreeActive(true);
            EnsureBackendCreated();
            HvrPassthroughRuntimeBridge.PollLiveMode(out _passthroughMode);

            _projectionRig?.RecenterDisplay(false);
            _controlBar?.SetHudVisible(true, snapToSweetSpot: true);
            _subtitleOverlay?.SnapToSweetSpot();

            if (!string.IsNullOrWhiteSpace(optionalMediaPath))
            {
                OpenVideo(optionalMediaPath);
            }
            else
            {
                ActivateTestPattern();
                if (openBrowserDrawerIfEmpty)
                {
                    _controlBar?.OpenBrowserDrawerExplicit();
                }
                _controlBar?.ShowStatusToast("已切入同进程 3D 影院 · 选择片库影片或按 [O] 选片", false, 3.6f);
            }
            _controlBar?.RefreshAllControls();
        }

        public void DeactivateEmbeddedSessionAndReleaseDecoder()
        {
            if (!_isSessionActive && _backend == null) return;
            SaveCurrentPlaybackProgress(true);
            _isSessionActive = false;
            _controlBar?.RestoreLaserForExternalMode();
            DisposeBackendAndReleaseDecoder();
            SetVisualSubtreeActive(false);
        }

        public void HandleExternalVoiceTranscript(string transcript, float latencyMs)
        {
            if (!_isSessionActive) return;
            HandleVoiceTranscriptReady(transcript, latencyMs);
        }

        public void HandleExternalAiResponse(HvrAiAssistantResponse resp)
        {
            if (!_isSessionActive) return;
            HandleAiResponseReady(resp);
        }

        public void NotifyExternalVoiceStateChanged(HvrVoiceServiceState state, string msg)
        {
            if (!_isSessionActive) return;
            HandleVoiceStateChanged(state, msg);
        }

        private void OnDestroy()
        {
            SaveCurrentPlaybackProgress(true);

            if (_trackingDetector != null)
            {
                _trackingDetector.OnTrackingModeChanged -= HandleTrackingModeChanged;
            }
            if (_ownsVoiceSubscriptions && _voiceService != null)
            {
                _voiceService.OnTranscriptReady -= HandleVoiceTranscriptReady;
                _voiceService.OnAiResponseReady -= HandleAiResponseReady;
                _voiceService.OnStateChanged -= HandleVoiceStateChanged;
            }

            DisposeBackendAndReleaseDecoder();
            _onlineResolver?.Dispose();
            _onlineResolver = null;
        }

        private void OnApplicationQuit()
        {
            SaveCurrentPlaybackProgress(true);
        }

        private void Update()
        {
            if (_isEmbeddedMode && !_isSessionActive)
            {
                return;
            }

            if (_input == null)
            {
                HvrServiceRegistry.TryResolve(out _input);
            }

            float dt = Time.unscaledDeltaTime;
            _backend?.Tick(dt);

            // A-B 片段循环监控
            if (_playlist.AbLoopState == VrAbLoopState.Active && _backend != null && _backend.IsPlaying)
            {
                if (_backend.CurrentTimeSeconds >= _playlist.PointBSeconds)
                {
                    _backend.SeekSeconds(_playlist.PointASeconds);
                }
            }

            // 每 8 秒自动保存一次断点进度，防止异常退出丢进度
            if (_backend != null && _backend.IsPlaying && !string.IsNullOrEmpty(_activeMediaPath))
            {
                _progressSaveTimer += dt;
                if (_progressSaveTimer >= 8.0f)
                {
                    _progressSaveTimer = 0f;
                    SaveCurrentPlaybackProgress(false);
                }
            }

            // 消费异步选片结果（不阻塞 90Hz 头显渲染）
            bool hasPicked = false;
            string picked = null;
            lock (_pickerLock)
            {
                if (_hasPickedFileResult)
                {
                    hasPicked = true;
                    picked = _pickedFileResult;
                    _hasPickedFileResult = false;
                    _pickedFileResult = null;
                }
            }
            if (hasPicked && !string.IsNullOrEmpty(picked))
            {
                OpenVideo(picked);
            }

            // 轮询异步 YouTube / Bilibili 在线解析与下载进度（零阻塞 90Hz）
            if (_onlineResolver != null && _onlineResolver.TryPollProgress(out VrOnlineResolveProgress onlineProg, out bool onlineDone))
            {
                if (!onlineDone)
                {
                    _controlBar?.ShowStatusToast(onlineProg.StageMessage, false, 2.5f);
                }
                else if (onlineProg.Succeeded && onlineProg.Result != null)
                {
                    _pendingOnlineMetadata = onlineProg.Result;
                    OpenLocalVideoFile(onlineProg.Result.LocalMediaPath);
                }
                else
                {
                    _controlBar?.ShowStatusToast(onlineProg.ErrorMessage, true, 6.0f);
                }
            }

            _passthroughPollTimer += dt;
            if (_passthroughPollTimer >= 0.30f)
            {
                _passthroughPollTimer = 0f;
                bool polled = HvrPassthroughRuntimeBridge.PollLiveMode(out HvrPassthroughMode livePt);
                if (polled && livePt != _passthroughMode)
                {
                    _passthroughMode = livePt;
                    _controlBar?.RefreshAllControls();
                }

                bool bareNow = HvrPassthroughRuntimeBridge.IsBareGlasses166gMode;
                if (!_bareSnapshotInitialized)
                {
                    _wasBareGlasses166gMode = bareNow;
                    _bareSnapshotInitialized = true;
                }
                else if (bareNow != _wasBareGlasses166gMode)
                {
                    _wasBareGlasses166gMode = bareNow;
                    _controlBar?.RefreshAllControls();
                    if (bareNow)
                    {
                        _voiceHud?.ShowTransientBanner(
                            "<color=#4DF5A3><b>🪶 已切入 166g 裸镜躺看模式 (内置 1kHz IMU)</b></color>",
                            "已拔除 6DoF 摄像头减重至 166g · 躺平后按中键或点【🛏躺看】即可将巨幕悬停天花板",
                            4.0f);
                    }
                    else
                    {
                        _voiceHud?.ShowTransientBanner(
                            "<color=#52E0FF><b>📷 检测到 6DoF 摄像头热接入</b></color>",
                            "已从 166g 裸镜自动恢复 Par-CG012 双目 Stereo-VIO 6DoF 空间追踪",
                            3.2f);
                    }
                }
            }

            PollVoicePassthroughAndRemoteActions();
            PollKeyboardShortcuts();
            PollControllerThumbstickControls(dt);
        }

        /// <summary>
        /// 打开本地视频或流媒体地址：
        /// 按优先级应用「单片历史记忆 > MP4 sv3d/st3d/XMP 元数据 > 文件名标签 > 宽高比启发式」，
        /// 自动扫描同目录播放列表与同名外挂字幕，并自动断点续播。
        /// </summary>
        public void OpenVideo(string filePathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(filePathOrUrl)) return;
            EnsureBackendCreated();
            if (_backend == null) return;

            string trimmed = filePathOrUrl.Trim().Trim('"');
            if (VrOnlineStreamResolver.IsHttpUrl(trimmed) && !VrOnlineStreamResolver.IsDirectPlayableMediaUrl(trimmed))
            {
                OpenOnlineUrl(trimmed);
                return;
            }

            _pendingOnlineMetadata = null;
            OpenLocalVideoFile(trimmed);
        }

        public void OpenOnlineUrl(string url)
        {
            if (_onlineResolver == null || !VrOnlineStreamResolver.IsHttpUrl(url))
            {
                _controlBar?.ShowStatusToast("链接格式无效，请复制以 http:// 或 https:// 开头的 YouTube / Bilibili 网址", true, 4.0f);
                return;
            }

            _controlBar?.CloseDrawers();
            _controlBar?.ShowStatusToast($"开始解析 {VrOnlineStreamResolver.DetectSiteName(url)} 视频流（后台运行，90Hz 不卡顿）...", false, 4.0f);
            _onlineResolver.StartResolveAsync(url);
        }

        public void OpenOnlineUrlFromClipboard()
        {
            string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
            if (!VrOnlineStreamResolver.IsHttpUrl(clip))
            {
                _controlBar?.ShowStatusToast("剪贴板中未检测到网址（请先在浏览器复制 YouTube / Bilibili 链接再按 V）", true, 4.0f);
                return;
            }
            OpenOnlineUrl(clip);
        }

        public VrBrowserCookieSource CycleOnlineCookieSource()
        {
            if (_onlineResolver == null) return VrBrowserCookieSource.None;
            int next = ((int)_onlineResolver.CookieSource + 1) % 3;
            _onlineResolver.CookieSource = (VrBrowserCookieSource)next;
            string name = _onlineResolver.CookieSource == VrBrowserCookieSource.Edge ? "Edge"
                : (_onlineResolver.CookieSource == VrBrowserCookieSource.Chrome ? "Chrome" : "免登录");
            _controlBar?.ShowStatusToast($"在线解析 Cookie 模式：{name}（用于 B 站大会员 1080P60/4K）", false, 3.0f);
            return _onlineResolver.CookieSource;
        }

        private void OpenLocalVideoFile(string filePathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(filePathOrUrl) || _backend == null)
            {
                return;
            }

            SaveCurrentPlaybackProgress(false);

            _isTestPatternActive = false;
            ReleaseTestPatternTexture();
            _autofocusEngine?.ResetOffset();

            _activeMediaPath = filePathOrUrl;
            _playlist.BuildFromVideoPath(filePathOrUrl);
            AutoLoadMatchingSubtitle(filePathOrUrl);

            _pendingResumeSeconds = 0.0;
            _loadedFromMemory = false;
            _isManualFormatOverride = false;

            VrVideoMemoryRecord savedRec = null;
            bool hasSavedRecord = _memoryStore != null && _memoryStore.TryGetRecord(filePathOrUrl, out savedRec);
            if (hasSavedRecord && savedRec.LastPositionSeconds >= 5.0 &&
                (savedRec.DurationSeconds <= 1.0 || savedRec.LastPositionSeconds < savedRec.DurationSeconds * 0.95))
            {
                _pendingResumeSeconds = savedRec.LastPositionSeconds;
            }

            _currentFormatGuess = VrVideoFormatDetector.DetectWithContainerMetadata(filePathOrUrl);
            if (!_currentFormatGuess.WasDetected && _pendingOnlineMetadata != null && _pendingOnlineMetadata.HasProjectionHint)
            {
                _currentFormatGuess = new VrVideoFormatGuess(
                    _pendingOnlineMetadata.SuggestedProjection,
                    _pendingOnlineMetadata.SuggestedStereo,
                    false,
                    true,
                    _pendingOnlineMetadata.SourceSite + " VR");
            }
            VrOnlineResolvedMedia onlineMeta = _pendingOnlineMetadata;
            _pendingOnlineMetadata = null;

            if (hasSavedRecord && savedRec.HasCustomSettings)
            {
                _loadedFromMemory = true;
                _projectionRig?.SetScreenSettings(savedRec.ScreenSettings);
                _projectionRig?.SetImageSettings(savedRec.ImageSettings);
                _projectionRig?.SetStereoEyeOverride((VrStereoEyeOverride)savedRec.StereoEyeOverride);
                ApplyProjectionAndStereo(
                    (VrProjectionMode)savedRec.ProjectionMode,
                    (VrStereoMode)savedRec.StereoMode,
                    savedRec.SwapEyes);
                _controlBar?.NotifyFormatUpdated(_currentFormatGuess, "记忆");
            }
            else
            {
                VrScreenSettings defaultScreen = VrScreenSettings.Default;
                defaultScreen.FisheyeFovDeg = _currentFormatGuess.SuggestedFisheyeFovDeg;
                _projectionRig?.SetScreenSettings(defaultScreen);

                VrImageSettings defaultImg = VrImageSettings.Default;
                if (_memoryStore != null) defaultImg.Sharpness = _memoryStore.Global.DefaultSharpness;
                _projectionRig?.SetImageSettings(defaultImg);
                _projectionRig?.SetStereoEyeOverride(VrStereoEyeOverride.AutoXrStereo);

                ApplyProjectionAndStereo(
                    _currentFormatGuess.Projection,
                    _currentFormatGuess.Stereo,
                    _currentFormatGuess.SwapEyes);

                string origin = _currentFormatGuess.WasDetected ? $"自动:{_currentFormatGuess.MatchedRule}" : "默认";
                _controlBar?.NotifyFormatUpdated(_currentFormatGuess, origin);
            }

            _memoryStore?.TouchVideo(filePathOrUrl);
            _memoryStore?.SaveIfDirty();

            _controlBar?.NotifyTestPatternActive(false, string.Empty);
            _controlBar?.CloseDrawers();

            string displayLabel = onlineMeta != null && !string.IsNullOrEmpty(onlineMeta.DisplayTitle)
                ? $"[{onlineMeta.SourceSite}] {onlineMeta.DisplayTitle}"
                : Path.GetFileName(filePathOrUrl);
            string cacheTag = onlineMeta != null && onlineMeta.WasFromCache ? " · 秒开缓存" : string.Empty;
            string subNote = _subtitleEngine.HasSubtitles ? " · 已载字幕" : string.Empty;
            string resumeNote = _pendingResumeSeconds >= 5.0 ? $" · 续播 {VrUiStyle.FormatTime(_pendingResumeSeconds)}" : string.Empty;
            _controlBar?.ShowStatusToast($"加载：{displayLabel}{cacheTag}{resumeNote}{subNote}", false, 4.0f);

            var openOptions = new VrVideoOpenOptions
            {
                AutoPlay = true,
                Loop = _backend.IsLooping,
                InitialVolume = _backend.Volume,
                InitialPlaybackSpeed = _backend.PlaybackSpeed,
                ResumePositionSeconds = _pendingResumeSeconds
            };

            _backend.Open(filePathOrUrl, openOptions);
        }

        public void OpenSystemFileDialog()
        {
            if (VrLocalFilePicker.IsDialogOpen)
            {
                _controlBar?.ShowStatusToast("选片窗口已在电脑屏幕打开，请选择视频文件", false, 3.0f);
                return;
            }

            string startDir = _memoryStore != null ? _memoryStore.Global.LastDirectory : null;
            _controlBar?.ShowStatusToast("已在电脑屏幕打开选片窗口（VR 画面保持 90Hz 运行）", false, 4.5f);
            HvrUnifiedInputManager.SuppressCursorParking = true;
            VrLocalFilePicker.OpenVideoFileDialogAsync(startDir, selected =>
            {
                HvrUnifiedInputManager.SuppressCursorParking = false;
                lock (_pickerLock)
                {
                    _pickedFileResult = selected;
                    _hasPickedFileResult = true;
                }
            });
        }

        public void ReturnToVrHome()
        {
            SaveCurrentPlaybackProgress(true);
            if (_host != null && _host.IsEmbeddedMode)
            {
                _host.OnCinemaRequestReturnHome();
                return;
            }
            _controlBar?.ShowStatusToast("正在返回 VR 空间桌面...", false, 2.0f);
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        public void RequestOpenBrowser(string optionalUrl = null)
        {
            SaveCurrentPlaybackProgress(true);
            if (_host != null && _host.IsEmbeddedMode)
            {
                _host.OnCinemaRequestOpenBrowser(optionalUrl);
                return;
            }
            ReturnToVrHome();
        }

        public void RequestOpenDesktopMirror()
        {
            SaveCurrentPlaybackProgress(true);
            if (_host != null && _host.IsEmbeddedMode)
            {
                _host.OnCinemaRequestOpenDesktopMirror();
                return;
            }
            ReturnToVrHome();
        }

        public void ToggleVoiceListening()
        {
            if (_voiceService == null)
            {
                _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            }
            _voiceService.ToggleListening();
            _controlBar?.RefreshAllControls();
        }

        public void SetPassthroughMode(HvrPassthroughMode mode, bool suppressHudBanner = false)
        {
            _passthroughMode = mode;
            HvrPassthroughRuntimeBridge.SetMode(mode);
            _controlBar?.RefreshAllControls();

            string tip = mode == HvrPassthroughMode.DeskPortal
                ? "低头看桌面自动浮现真手与键鼠，平视观影 0% 干扰"
                : (mode == HvrPassthroughMode.FullStereo
                    ? "已开启全景 1:1 双目 3D 实景透视"
                    : "已回到纯享 VR 3D 影院");
            if (!suppressHudBanner)
            {
                _voiceHud?.ShowTransientBanner(
                    $"<color=#52E0FF><b>👁 3D 实景透视：{HvrPassthroughRuntimeBridge.GetModeDisplayName(mode)}</b></color>",
                    tip,
                    2.5f);
            }
            _controlBar?.ShowStatusToast($"3D 透视：{HvrPassthroughRuntimeBridge.GetModeDisplayName(mode)} · {tip}", false, 3.0f);
        }

        public void CyclePassthroughMode()
        {
            HvrPassthroughRuntimeBridge.PollLiveMode(out _passthroughMode);
            SetPassthroughMode(HvrPassthroughRuntimeBridge.CycleNextMode(_passthroughMode));
        }

        public void SetReclinedCeilingMode(bool enabled, bool suppressHudBanner = false)
        {
            HvrPassthroughRuntimeBridge.SetReclinedMode(enabled);
            if (_input is HvrUnifiedInputManager uim)
            {
                uim.RecenterSpatialMouseToHead();
            }

            if (_projectionRig != null)
            {
                if (enabled)
                {
                    Vector3 headFwd = _input != null ? (_input.HeadWorldRotation * Vector3.forward).normalized : Vector3.forward;
                    if (headFwd.y > 0.24f)
                    {
                        _projectionRig.RecenterDisplay(true);
                    }
                    else
                    {
                        _projectionRig.RecenterDisplay(false);
                        var s = _projectionRig.ScreenSettings;
                        s.DomePitchOffsetDeg = 68f;
                        _projectionRig.SetScreenSettings(s);
                    }
                }
                else
                {
                    _projectionRig.RecenterDisplay(false);
                }
            }

            PersistCurrentSettings();
            _controlBar?.SnapToSweetSpot();
            _subtitleOverlay?.SnapToSweetSpot();
            _liveSubtitleOverlay?.SnapToSweetSpot();
            _controlBar?.RefreshAllControls();

            bool bare166g = HvrPassthroughRuntimeBridge.IsBareGlasses166gMode;
            string title = enabled
                ? (bare166g
                    ? "<color=#4DF5A3><b>🛏 166g 裸镜平躺天花板影院：已开启</b></color>"
                    : "<color=#4DF5A3><b>🛏 躺看天花板影院：已开启</b></color>")
                : "<color=#52E0FF><b>🪑 已恢复标准坐姿水平影院</b></color>";
            string detail = enabled
                ? "已解锁 0°~89.5° 天花板无死锁悬停与空间字幕跟随 · 躺好后按中键或 U 随时对齐视线"
                : "画面、播控栏与外挂字幕已恢复地平线水平";
            if (!suppressHudBanner)
            {
                _voiceHud?.ShowTransientBanner(title, detail, 2.8f);
            }
            _controlBar?.ShowStatusToast(enabled ? "已开启躺看天花板影院（拔掉摄像头即享 166g 裸镜观影）" : "已恢复标准坐姿水平影院", false, 2.8f);
        }

        public void ToggleReclinedCeilingMode()
        {
            SetReclinedCeilingMode(!HvrPassthroughRuntimeBridge.IsReclinedMode);
        }

        public void SetDiopterPrescription(float leftDeg, float rightDeg, bool autoBalance = true, bool showOsd = true)
        {
            float finalL = leftDeg >= 0f ? Mathf.Clamp(leftDeg, 0f, 700f) : HvrPassthroughRuntimeBridge.LeftDiopterDeg;
            float finalR = rightDeg >= 0f ? Mathf.Clamp(rightDeg, 0f, 700f) : HvrPassthroughRuntimeBridge.RightDiopterDeg;
            HvrPassthroughRuntimeBridge.SetDiopterPrescription(finalL, finalR, autoBalance, true);
            _controlBar?.RefreshAllControls();

            if (showOsd && (Time.unscaledTime - _lastDiopterOsdTime >= 0.08f))
            {
                _lastDiopterOsdTime = Time.unscaledTime;
                string summary = HvrPassthroughRuntimeBridge.FormatDiopterOsdBanner(finalL, finalR, autoBalance);
                _voiceHud?.ShowTransientBanner(
                    "<color=#52E0FF><b>👓 近视旋钮电子度数光学自动配平 (90Hz 实时生效)</b></color>",
                    summary,
                    2.4f);
            }
        }

    }
}
