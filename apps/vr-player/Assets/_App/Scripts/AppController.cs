using System;
using System.IO;
using HvrApps.VrPlayer.Media;
using HvrApps.VrPlayer.Playback;
using HvrApps.VrPlayer.Projection;
using HvrApps.VrPlayer.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrPlayer
{
    /// <summary>
    /// 【VR视频播放器 V2】全栈业务总控制器（对标 HereSphere / SKYBOX / DeoVR）：
    /// - 严格复用 com.hvrglass.core / input / ui 共享框架（90Hz 总管、3DoF/6DoF/桌面三模输入、±25° 甜区 UI、F12 诊断）；
    /// - 解耦解码层 IVrVideoBackend（默认 Unity WMF 硬解，预留 VLC-Unity / FFmpeg 扩展模板）；
    /// - 集成 MP4 sv3d/st3d/XMP 容器解析、单片记忆与自动断点续播、实时视线中心 NCC 自动防斗鸡眼对焦、
    ///   AMD CAS 对比度自适应锐化、外挂 .srt/.vtt/.ass 甜区字幕、同目录播放列表与 A-B 片段循环。
    /// </summary>
    public sealed class AppController : MonoBehaviour, IHvrControlCenterHost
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

        public IVrVideoBackend VideoBackend => _backend;
        public VrVideoProjectionRig ProjectionRig => _projectionRig;
        public VrPlayerControlBar ControlBar => _controlBar;
        public VrVideoMemoryStore MemoryStore => _memoryStore;
        public VrOnlineStreamResolver OnlineResolver => _onlineResolver;
        public VrPlaylistManager Playlist => _playlist;
        public bool IsManualFormatOverride => _isManualFormatOverride;
        public bool IsAutofocusEnabled => _autofocusEngine != null && _autofocusEngine.AutofocusEnabled;
        public bool HasLoadedSubtitles => _subtitleEngine.HasSubtitles;
        public bool AreSubtitlesEnabled => _subtitleOverlay != null && _subtitleOverlay.SubtitlesEnabled;
        public bool IsVoiceListening => _voiceService != null && _voiceService.IsListening;
        public HvrPassthroughMode ActivePassthroughMode => _passthroughMode;

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _input);
            HvrServiceRegistry.TryResolve(out _displayGovernor);
            if (HvrServiceRegistry.TryResolve(out _trackingDetector))
            {
                _trackingDetector.OnTrackingModeChanged += HandleTrackingModeChanged;
            }

            // 1. 加载全局光学偏好、单片记忆库与 YouTube/Bilibili 在线解析器
            _memoryStore = new VrVideoMemoryStore();
            _onlineResolver = new VrOnlineStreamResolver();
            if (_displayGovernor != null && _memoryStore.Global.EyeRenderScale >= 0.8f)
            {
                _displayGovernor.SetRenderScale(_memoryStore.Global.EyeRenderScale);
            }

            // 2. 创建解码后端（通过工厂创建，后续接入 libVLC/FFmpeg 零改动）
            _backend = VrVideoBackendFactory.Create(_preferredBackend, transform);
            _backend.Volume = _memoryStore.Global.Volume;
            SubscribeBackendEvents();

            // 3. 创建投影、CAS 锐化与立体舒适度渲染系统
            GameObject projGo = new GameObject("VrVideoProjectionRig");
            projGo.transform.SetParent(transform, false);
            _projectionRig = projGo.AddComponent<VrVideoProjectionRig>();
            _projectionRig.SetCinemaEnvironmentEnabled(_memoryStore.Global.CinemaEnvironmentEnabled);

            VrImageSettings initImg = VrImageSettings.Default;
            initImg.Sharpness = _memoryStore.Global.DefaultSharpness;
            _projectionRig.SetImageSettings(initImg);

            // 4. 创建实时视线中心 NCC 自动防斗鸡眼引擎
            GameObject afGo = new GameObject("VrStereoAutofocusEngine");
            afGo.transform.SetParent(transform, false);
            _autofocusEngine = afGo.AddComponent<VrStereoAutofocusEngine>();
            _autofocusEngine.Initialize(_projectionRig, _backend);
            _autofocusEngine.SetEnabled(_memoryStore.Global.AutofocusEnabled);

            // 5. 创建华为 VR Glass 甜区外挂字幕叠加层
            GameObject subGo = new GameObject("VrSubtitleOverlay");
            subGo.transform.SetParent(transform, false);
            _subtitleOverlay = subGo.AddComponent<VrSubtitleOverlay>();
            _subtitleOverlay.Initialize(_backend, _subtitleEngine);
            _subtitleOverlay.SetEnabled(_memoryStore.Global.SubtitlesEnabled);
            _subtitleOverlay.SetFontSize(_memoryStore.Global.SubtitleFontSize);
            _subtitleOverlay.SetVerticalOffset(_memoryStore.Global.SubtitleVerticalOffset);

            // 6. 创建华为 VR Glass ±25° 光学甜区播控 UI
            GameObject uiGo = new GameObject("VrPlayerControlBar");
            uiGo.transform.SetParent(transform, false);
            _controlBar = uiGo.AddComponent<VrPlayerControlBar>();
            _controlBar.Initialize(_backend, _projectionRig, this);

            // 6b. 挂载眼镜内置双麦 + RTX 4070S 离线 Whisper + 云端 AI 视觉/Agent + 眼镜扬声器神经 TTS 服务
            _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            _voiceService.OnTranscriptReady += HandleVoiceTranscriptReady;
            _voiceService.OnAiResponseReady += HandleAiResponseReady;
            _voiceService.OnStateChanged += HandleVoiceStateChanged;
            _voiceHud = HvrVoiceFloatingHud.EnsureInstalled(transform, _voiceService);
            _liveSubtitleOverlay = HvrLiveSubtitleOverlay.EnsureInstalled(transform, _voiceService);
            HvrPassthroughRuntimeBridge.PollLiveMode(out _passthroughMode);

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

            Debug.Log($"[VR视频播放器] V2 启动完成 | 后端: {_backend.BackendDisplayName} | 超采样: {_memoryStore.Global.EyeRenderScale:F2}x | 追踪模式: {(_trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "DesktopSimulator")}");
        }

        private void OnDestroy()
        {
            SaveCurrentPlaybackProgress(true);

            if (_trackingDetector != null)
            {
                _trackingDetector.OnTrackingModeChanged -= HandleTrackingModeChanged;
            }
            if (_voiceService != null)
            {
                _voiceService.OnTranscriptReady -= HandleVoiceTranscriptReady;
                _voiceService.OnAiResponseReady -= HandleAiResponseReady;
                _voiceService.OnStateChanged -= HandleVoiceStateChanged;
            }

            UnsubscribeBackendEvents();
            _onlineResolver?.Dispose();
            _onlineResolver = null;
            _backend?.Dispose();
            _backend = null;

            ReleaseTestPatternTexture();
        }

        private void OnApplicationQuit()
        {
            SaveCurrentPlaybackProgress(true);
        }

        private void Update()
        {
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
            if (string.IsNullOrWhiteSpace(filePathOrUrl) || _backend == null)
            {
                return;
            }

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
            _controlBar?.ShowStatusToast("正在返回 VR 空间桌面...", false, 2.0f);
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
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

        private void HandleVoiceStateChanged(HvrVoiceServiceState state, string msg)
        {
            _controlBar?.RefreshAllControls();
        }

        private void SetPlaybackSpeedClosest(float targetSpeed)
        {
            int bestIdx = 2;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < PlaybackSpeedSteps.Length; i++)
            {
                float d = Mathf.Abs(PlaybackSpeedSteps[i] - targetSpeed);
                if (d < bestDiff)
                {
                    bestDiff = d;
                    bestIdx = i;
                }
            }
            _speedIndex = bestIdx;
            ApplyPlaybackSpeedIndex();
        }

        private void ApplyOptionalVoiceStereoHint(string hint)
        {
            if (string.IsNullOrEmpty(hint)) return;
            if (hint == "sbs") SetStereoModeManual(VrStereoMode.SideBySide);
            else if (hint == "tb") SetStereoModeManual(VrStereoMode.TopBottom);
            else if (hint == "mono") SetStereoModeManual(VrStereoMode.Mono);
        }

        private void HandleVoiceTranscriptReady(string transcript, float latencyMs)
        {
            _controlBar?.RefreshAllControls();

            // 双层混合路由：画面外语字幕翻译 / 剧情问答 / 透视桌面识物 / 复合控机 -> 走云端大模型 + 多模态视觉 + 眼镜扬声器语音播报
            if (HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    transcript,
                    browserOpen: false,
                    _passthroughMode,
                    out HvrVoiceIntent intent,
                    out HvrAiVisualSource visualSource,
                    out string cleanedAiQuery))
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
                        if (enableLive)
                        {
                            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
                            if (_subtitleOverlay != null && _subtitleOverlay.SubtitlesEnabled && !_subtitleEngine.HasSubtitles)
                            {
                                _subtitleOverlay.SetEnabled(false);
                            }
                        }
                        _voiceUndo.Record("AI 双语字幕", () => _voiceService?.SetLiveSubtitlesEnabled(prevLive));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            enableLive ? "AI 实时双语字幕 · 开" : "AI 实时双语字幕 · 关",
                            enableLive ? "已开启实时双语翻译字幕" : "已关闭实时双语字幕",
                            HvrIconKind.Sparkles, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.LiveSubtitlesPinOn:
                case HvrVoiceIntentKind.LiveSubtitlesPinOff:
                    {
                        bool pin = intent.Kind == HvrVoiceIntentKind.LiveSubtitlesPinOn;
                        if (pin && _voiceService != null && !_voiceService.IsLiveSubtitlesEnabled)
                        {
                            _voiceService.SetLiveSubtitlesEnabled(true);
                        }
                        _liveSubtitleOverlay?.SetPinned(pin);
                        ConfirmPlayerVoiceAction(
                            transcript,
                            pin ? "双语字幕常驻显示 · 开" : "双语字幕自动隐藏 · 开",
                            pin ? "已将双语字幕设为常驻显示" : "已取消字幕常驻",
                            HvrIconKind.Sparkles);
                    }
                    break;
                case HvrVoiceIntentKind.SkipIntro:
                    {
                        double prevSec = _backend != null ? _backend.CurrentTimeSeconds : 0.0;
                        SeekRelative(90.0);
                        _voiceUndo.Record("跳过片头", () => _backend?.SeekSeconds(prevSec));
                        ConfirmPlayerVoiceAction(transcript, "跳过片头 +90 秒", "已跳过片头", HvrIconKind.SeekFwd, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.UndoLastAction:
                    ExecuteVoiceUndo();
                    break;
                case HvrVoiceIntentKind.PassthroughFull:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        SetPassthroughMode(HvrPassthroughMode.FullStereo, suppressHudBanner: true);
                        _voiceUndo.Record("全景透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, "全景 3D 透视 · 开", "已开启全景实景透视", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.PassthroughDeskPortal:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        SetPassthroughMode(HvrPassthroughMode.DeskPortal, suppressHudBanner: true);
                        _voiceUndo.Record("桌面小窗透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, "桌面键鼠小窗 · 开", "已开启桌面键鼠小窗", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.PassthroughOff:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        SetPassthroughMode(HvrPassthroughMode.Off, suppressHudBanner: true);
                        _voiceUndo.Record("关闭透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, "实景透视 · 关", "已关闭实景透视", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.PassthroughCycle:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        CyclePassthroughMode();
                        _voiceUndo.Record("切换透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, $"透视 · {HvrPassthroughRuntimeBridge.GetModeDisplayName(_passthroughMode)}", $"透视已切换为{HvrPassthroughRuntimeBridge.GetModeDisplayName(_passthroughMode)}", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.Pause:
                    if (_backend != null && _backend.IsPlaying) TogglePlayPause();
                    ConfirmPlayerVoiceAction(transcript, "已暂停", "已暂停", HvrIconKind.Pause);
                    break;
                case HvrVoiceIntentKind.Play:
                    if (_backend != null && !_backend.IsPlaying) TogglePlayPause();
                    ConfirmPlayerVoiceAction(transcript, "继续播放", "继续播放", HvrIconKind.Play);
                    break;
                case HvrVoiceIntentKind.TogglePlayPause:
                    TogglePlayPause();
                    ConfirmPlayerVoiceAction(transcript, _backend != null && _backend.IsPlaying ? "继续播放" : "已暂停", _backend != null && _backend.IsPlaying ? "继续播放" : "已暂停", _backend != null && _backend.IsPlaying ? HvrIconKind.Play : HvrIconKind.Pause);
                    break;
                case HvrVoiceIntentKind.NextVideo:
                    PlayNextVideo();
                    ConfirmPlayerVoiceAction(transcript, "下一部视频", "已切换下一部视频", HvrIconKind.Next);
                    break;
                case HvrVoiceIntentKind.PreviousVideo:
                    PlayPreviousVideo();
                    ConfirmPlayerVoiceAction(transcript, "上一部视频", "已切换上一部视频", HvrIconKind.Prev);
                    break;
                case HvrVoiceIntentKind.SeekForward:
                    {
                        float sec = intent.FloatArgument > 0f ? intent.FloatArgument : 15f;
                        double prevSec = _backend != null ? _backend.CurrentTimeSeconds : 0.0;
                        SeekRelative(sec);
                        _voiceUndo.Record($"快进 {sec:F0}s", () => _backend?.SeekSeconds(prevSec));
                        ConfirmPlayerVoiceAction(transcript, $"快进 +{sec:F0} 秒", $"已快进{sec:F0}秒", HvrIconKind.SeekFwd, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SeekBackward:
                    {
                        float sec = intent.FloatArgument > 0f ? intent.FloatArgument : 10f;
                        double prevSec = _backend != null ? _backend.CurrentTimeSeconds : 0.0;
                        SeekRelative(-sec);
                        _voiceUndo.Record($"快退 {sec:F0}s", () => _backend?.SeekSeconds(prevSec));
                        ConfirmPlayerVoiceAction(transcript, $"快退 -{sec:F0} 秒", $"已后退{sec:F0}秒", HvrIconKind.SeekBack, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SetSpeed:
                    {
                        int prevIdx = _speedIndex;
                        SetPlaybackSpeedClosest(intent.FloatArgument);
                        _voiceUndo.Record("倍速调节", () => { _speedIndex = prevIdx; ApplyPlaybackSpeedIndex(); });
                        ConfirmPlayerVoiceAction(transcript, $"倍速 · {PlaybackSpeedSteps[_speedIndex]:0.##}x", $"倍速已调至{PlaybackSpeedSteps[_speedIndex]:0.##}倍", HvrIconKind.Play, null, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.SetVolume:
                    {
                        float prevVol = _backend != null ? _backend.Volume : 0.85f;
                        int pct = Mathf.Clamp(Mathf.RoundToInt(intent.FloatArgument), 0, 100);
                        SetVolume(pct / 100f);
                        _voiceUndo.Record("音量", () => SetVolume(prevVol));
                        ConfirmPlayerVoiceAction(transcript, $"音量 {pct}%", $"音量已调至百分之{pct}", HvrIconKind.Volume, pct / 100f, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.VolumeUp:
                    {
                        float prevVol = _backend != null ? _backend.Volume : 0.85f;
                        AdjustVolume(+0.12f);
                        float nowVol = _backend != null ? _backend.Volume : 1f;
                        _voiceUndo.Record("调大音量", () => SetVolume(prevVol));
                        ConfirmPlayerVoiceAction(transcript, $"音量 {Mathf.RoundToInt(nowVol * 100f)}%", "音量已调大", HvrIconKind.Volume, nowVol, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.VolumeDown:
                    {
                        float prevVol = _backend != null ? _backend.Volume : 0.85f;
                        AdjustVolume(-0.12f);
                        float nowVol = _backend != null ? _backend.Volume : 0f;
                        _voiceUndo.Record("调小音量", () => SetVolume(prevVol));
                        ConfirmPlayerVoiceAction(transcript, $"音量 {Mathf.RoundToInt(nowVol * 100f)}%", "音量已调小", HvrIconKind.Volume, nowVol, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.Mute:
                    if (_backend != null && !_backend.IsMuted)
                    {
                        ToggleMute();
                        _voiceUndo.Record("静音", () => { if (_backend != null && _backend.IsMuted) ToggleMute(); });
                    }
                    ConfirmPlayerVoiceAction(transcript, "已静音", "已静音", HvrIconKind.VolumeMute, 0f, true);
                    break;
                case HvrVoiceIntentKind.Unmute:
                    if (_backend != null && _backend.IsMuted) ToggleMute();
                    ConfirmPlayerVoiceAction(transcript, "已恢复声音", "已恢复声音", HvrIconKind.Volume, _backend != null ? _backend.Volume : 0.85f);
                    break;
                case HvrVoiceIntentKind.SubtitlesOn:
                    if (!AreSubtitlesEnabled) ToggleSubtitles();
                    ConfirmPlayerVoiceAction(transcript, "字幕 · 开", "已开启字幕", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.SubtitlesOff:
                    if (AreSubtitlesEnabled) ToggleSubtitles();
                    ConfirmPlayerVoiceAction(transcript, "字幕 · 关", "已关闭字幕", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.AbLoopCycle:
                    CycleAbLoop();
                    ConfirmPlayerVoiceAction(transcript, $"A-B 循环 · {_playlist.AbLoopState}", "已推进片段循环标记", HvrIconKind.Reload);
                    break;
                case HvrVoiceIntentKind.AbLoopOff:
                    _playlist?.ClearAbLoop();
                    _controlBar?.RefreshAllControls();
                    ConfirmPlayerVoiceAction(transcript, "A-B 循环 · 关", "已取消片段循环", HvrIconKind.Reload);
                    break;
                case HvrVoiceIntentKind.AutofocusOn:
                    SetAutofocusExplicit(true);
                    _voiceUndo.Record("自动防斗鸡眼", () => SetAutofocusExplicit(false));
                    ConfirmPlayerVoiceAction(transcript, "自动防斗鸡眼 · 开", "已开启自动防斗鸡眼对焦", HvrIconKind.Recenter, null, true);
                    break;
                case HvrVoiceIntentKind.AutofocusOff:
                    SetAutofocusExplicit(false);
                    _voiceUndo.Record("关闭自动对焦", () => SetAutofocusExplicit(true));
                    ConfirmPlayerVoiceAction(transcript, "自动防斗鸡眼 · 关", "已关闭自动对焦", HvrIconKind.Recenter, null, true);
                    break;
                case HvrVoiceIntentKind.SingleEyeOn:
                    SetSingleEyeExplicit(true);
                    _voiceUndo.Record("防晕单眼", () => SetSingleEyeExplicit(false));
                    ConfirmPlayerVoiceAction(transcript, "防晕单眼 2D · 开", "已开启防晕单眼模式", HvrIconKind.Passthrough, null, true);
                    break;
                case HvrVoiceIntentKind.SingleEyeOff:
                    SetSingleEyeExplicit(false);
                    _voiceUndo.Record("双目3D", () => SetSingleEyeExplicit(true));
                    ConfirmPlayerVoiceAction(transcript, "双目 3D · 恢复", "已恢复双目立体模式", HvrIconKind.Cinema3D, null, true);
                    break;
                case HvrVoiceIntentKind.OpenTestPattern:
                    ActivateTestPattern();
                    ConfirmPlayerVoiceAction(transcript, "光学测试图", "已打开光学测试图", HvrIconKind.Recenter);
                    break;
                case HvrVoiceIntentKind.OpenMediaLibrary:
                    _controlBar?.OpenBrowserDrawerExplicit();
                    ConfirmPlayerVoiceAction(transcript, "已打开媒体片库", "已打开媒体库", HvrIconKind.Library);
                    break;
                case HvrVoiceIntentKind.CloseMediaLibrary:
                    _controlBar?.CloseDrawers();
                    ConfirmPlayerVoiceAction(transcript, "已收起媒体片库", "已关闭媒体库", HvrIconKind.Library);
                    break;
                case HvrVoiceIntentKind.OpenFilePicker:
                    _controlBar?.OpenBrowserDrawerExplicit();
                    ConfirmPlayerVoiceAction(transcript, "已打开 VR 空间选片库（免摘眼镜直选）", "已打开媒体片库", HvrIconKind.Library);
                    break;
                case HvrVoiceIntentKind.DiagnosticsOn:
                case HvrVoiceIntentKind.DiagnosticsOff:
                    {
                        bool showDiag = intent.Kind == HvrVoiceIntentKind.DiagnosticsOn;
                        HvrDiagnosticsHud diag = FindObjectOfType<HvrDiagnosticsHud>(true);
                        diag?.SetHudVisible(showDiag);
                        ConfirmPlayerVoiceAction(
                            transcript,
                            showDiag ? "90Hz 诊断面板 · 开" : "90Hz 诊断面板 · 关",
                            showDiag ? "已显示实时帧率诊断面板" : "已关闭诊断面板",
                            HvrIconKind.Settings);
                    }
                    break;
                case HvrVoiceIntentKind.Vio6DofOn:
                case HvrVoiceIntentKind.Vio6DofOff:
                    {
                        bool vioOn = intent.Kind == HvrVoiceIntentKind.Vio6DofOn;
                        HvrPassthroughRuntimeBridge.SetStereoVioEnabled(vioOn);
                        _voiceUndo.Record("追踪模式", () => HvrPassthroughRuntimeBridge.SetStereoVioEnabled(!vioOn));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            vioOn ? "Stereo-VIO 6DoF · 开" : "纯 3DoF 姿态模式",
                            vioOn ? "已开启六自由度空间追踪" : "已切换为纯三自由度模式",
                            HvrIconKind.Settings, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SetIpd:
                case HvrVoiceIntentKind.IpdUp:
                case HvrVoiceIntentKind.IpdDown:
                    {
                        float nextIpd = intent.Kind == HvrVoiceIntentKind.SetIpd
                            ? intent.FloatArgument
                            : (intent.Kind == HvrVoiceIntentKind.IpdUp ? 65.0f : 63.0f);
                        HvrPassthroughRuntimeBridge.SetIpdMillimeters(nextIpd);
                        ConfirmPlayerVoiceAction(transcript, $"瞳距 IPD · {nextIpd:F1} mm", $"瞳距已调至{nextIpd:F1}毫米", HvrIconKind.Sliders, Mathf.InverseLerp(56f, 72f, nextIpd), false, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.DistortionOn:
                case HvrVoiceIntentKind.DistortionOff:
                    {
                        bool distOn = intent.Kind == HvrVoiceIntentKind.DistortionOn;
                        HvrPassthroughRuntimeBridge.SetDistortion(distOn);
                        _voiceUndo.Record("光学畸变", () => HvrPassthroughRuntimeBridge.SetDistortion(!distOn));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            distOn ? "光学反畸变 · 开" : "直通锐利模式",
                            distOn ? "已开启光学反畸变" : "已切换为直通锐利模式",
                            HvrIconKind.Sliders, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.Projection2D:
                case HvrVoiceIntentKind.Projection180:
                case HvrVoiceIntentKind.Projection360:
                case HvrVoiceIntentKind.ProjectionFisheye:
                case HvrVoiceIntentKind.ProjectionEac:
                    {
                        VrProjectionMode prevP = _projectionRig != null ? _projectionRig.ProjectionMode : VrProjectionMode.Flat2D;
                        VrStereoMode prevS = _projectionRig != null ? _projectionRig.StereoMode : VrStereoMode.Mono;
                        VrProjectionMode targetP = intent.Kind == HvrVoiceIntentKind.Projection2D ? VrProjectionMode.Flat2D
                            : (intent.Kind == HvrVoiceIntentKind.Projection180 ? VrProjectionMode.Hemisphere180
                            : (intent.Kind == HvrVoiceIntentKind.Projection360 ? VrProjectionMode.Sphere360
                            : (intent.Kind == HvrVoiceIntentKind.ProjectionFisheye ? VrProjectionMode.Fisheye180 : VrProjectionMode.Eac360)));
                        SetProjectionModeManual(targetP);
                        ApplyOptionalVoiceStereoHint(intent.QueryArgument);
                        _voiceUndo.Record("切换投影格式", () => { SetProjectionModeManual(prevP); SetStereoModeManual(prevS); });
                        string shortP = VrVideoFormatGuess.FormatProjectionShort(targetP);
                        ConfirmPlayerVoiceAction(transcript, $"投影 · {shortP}", $"已切换为{shortP}投影", HvrIconKind.Cinema3D, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.StereoMono:
                case HvrVoiceIntentKind.StereoSbs:
                case HvrVoiceIntentKind.StereoTb:
                    {
                        VrStereoMode prevS = _projectionRig != null ? _projectionRig.StereoMode : VrStereoMode.Mono;
                        VrStereoMode nextS = intent.Kind == HvrVoiceIntentKind.StereoMono ? VrStereoMode.Mono
                            : (intent.Kind == HvrVoiceIntentKind.StereoSbs ? VrStereoMode.SideBySide : VrStereoMode.TopBottom);
                        SetStereoModeManual(nextS);
                        _voiceUndo.Record("切换立体格式", () => SetStereoModeManual(prevS));
                        string sName = VrVideoFormatGuess.FormatStereoShort(nextS);
                        ConfirmPlayerVoiceAction(transcript, $"立体 · {sName}", $"已切换为{sName}格式", HvrIconKind.Cinema3D, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SwapEyes:
                    ToggleSwapEyes();
                    _voiceUndo.Record("交换眼序", ToggleSwapEyes);
                    ConfirmPlayerVoiceAction(transcript, "已交换左右眼序", "已交换左右眼顺序", HvrIconKind.Reload, null, true);
                    break;
                case HvrVoiceIntentKind.LightsOut:
                    {
                        bool prevEnv = _projectionRig == null || _projectionRig.CinemaEnvironmentEnabled;
                        _projectionRig?.SetCinemaEnvironmentEnabled(false);
                        PersistCurrentSettings();
                        _voiceUndo.Record("影院熄灯", () => { _projectionRig?.SetCinemaEnvironmentEnabled(prevEnv); PersistCurrentSettings(); });
                        ConfirmPlayerVoiceAction(transcript, "影院熄灯 · 纯黑", "已开启影院熄灯", HvrIconKind.Moon, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.LightsOn:
                    {
                        bool prevEnv = _projectionRig != null && _projectionRig.CinemaEnvironmentEnabled;
                        _projectionRig?.SetCinemaEnvironmentEnabled(true);
                        PersistCurrentSettings();
                        _voiceUndo.Record("影院柔光", () => { _projectionRig?.SetCinemaEnvironmentEnabled(prevEnv); PersistCurrentSettings(); });
                        ConfirmPlayerVoiceAction(transcript, "柔和影院环境灯 · 开", "已打开环境灯", HvrIconKind.Sun, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.ScreenCloser:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                        {
                            var s = _projectionRig.ScreenSettings;
                            s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters - 0.60f, 1.5f, 8.0f);
                            _projectionRig.SetScreenSettings(s);
                            PersistCurrentSettings();
                            _voiceUndo.Record("巨幕距离", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"巨幕距离 · {s.ScreenDistanceMeters:F1}m", $"屏幕已拉近至{s.ScreenDistanceMeters:F1}米", HvrIconKind.Display, Mathf.InverseLerp(1.5f, 8.0f, s.ScreenDistanceMeters), true, openFineTuneWindow: true);
                        }
                        else
                        {
                            AdjustDomeZoom(+0.08f);
                            _voiceUndo.Record("视野缩放", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"视野缩放 · {_projectionRig.ScreenSettings.DomeZoom:F2}x", "已拉近视野", HvrIconKind.Display, null, true, openFineTuneWindow: true);
                        }
                    }
                    break;
                case HvrVoiceIntentKind.ScreenFarther:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                        {
                            var s = _projectionRig.ScreenSettings;
                            s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters + 0.60f, 1.5f, 8.0f);
                            _projectionRig.SetScreenSettings(s);
                            PersistCurrentSettings();
                            _voiceUndo.Record("巨幕距离", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"巨幕距离 · {s.ScreenDistanceMeters:F1}m", $"屏幕已推远至{s.ScreenDistanceMeters:F1}米", HvrIconKind.Display, Mathf.InverseLerp(1.5f, 8.0f, s.ScreenDistanceMeters), true, openFineTuneWindow: true);
                        }
                        else
                        {
                            AdjustDomeZoom(-0.08f);
                            _voiceUndo.Record("视野缩放", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"视野缩放 · {_projectionRig.ScreenSettings.DomeZoom:F2}x", "已推远视野", HvrIconKind.Display, null, true, openFineTuneWindow: true);
                        }
                    }
                    break;
                case HvrVoiceIntentKind.ScreenCycleSize:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        var s = _projectionRig.ScreenSettings;
                        s.ScreenWidthMeters = s.ScreenWidthMeters < 3.2f ? 3.8f : (s.ScreenWidthMeters < 4.6f ? 5.2f : 2.6f);
                        _projectionRig.SetScreenSettings(s);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("巨幕尺寸", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        ConfirmPlayerVoiceAction(transcript, $"巨幕宽度 · {s.ScreenWidthMeters:F1}m", $"巨幕宽度已调为{s.ScreenWidthMeters:F1}米", HvrIconKind.Display, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.HideHud:
                    _controlBar?.SetHudVisible(false, false);
                    ConfirmPlayerVoiceAction(transcript, "已隐藏控制栏", "已隐藏控制栏", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.ShowHud:
                    _controlBar?.SetHudVisible(true, true);
                    ConfirmPlayerVoiceAction(transcript, "已显示控制栏", "已显示控制栏", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.Recenter:
                    TriggerRecenter();
                    ConfirmPlayerVoiceAction(transcript, "已对齐当前视线", "屏幕已重居中", HvrIconKind.Recenter);
                    break;
                case HvrVoiceIntentKind.ReclinedModeOn:
                    {
                        bool prevRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
                        SetReclinedCeilingMode(true, suppressHudBanner: true);
                        _voiceUndo.Record("躺看模式", () => SetReclinedCeilingMode(prevRec, true));
                        ConfirmPlayerVoiceAction(transcript, "躺看天花板 · 开", "已开启躺看天花板模式", HvrIconKind.Recline, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.ReclinedModeOff:
                    {
                        bool prevRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
                        SetReclinedCeilingMode(false, suppressHudBanner: true);
                        _voiceUndo.Record("坐姿模式", () => SetReclinedCeilingMode(prevRec, true));
                        ConfirmPlayerVoiceAction(transcript, "标准坐姿 · 恢复", "已恢复正常坐姿模式", HvrIconKind.Recline, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SetDiopter:
                    {
                        float prevL = HvrPassthroughRuntimeBridge.LeftDiopterDeg;
                        float prevR = HvrPassthroughRuntimeBridge.RightDiopterDeg;
                        SetDiopterPrescription(intent.FloatArgument, intent.SecondaryFloatArgument, true, showOsd: false);
                        _voiceUndo.Record("近视配平", () => SetDiopterPrescription(prevL, prevR, true, false));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            $"近视配平 L {HvrPassthroughRuntimeBridge.LeftDiopterDeg:F0}° / R {HvrPassthroughRuntimeBridge.RightDiopterDeg:F0}°",
                            $"近视配平已设为左眼{HvrPassthroughRuntimeBridge.LeftDiopterDeg:F0}度，右眼{HvrPassthroughRuntimeBridge.RightDiopterDeg:F0}度",
                            HvrIconKind.Sliders, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.OpenSettings:
                    _controlBar?.OpenControlCenterCategory(HvrSettingsCategory.DisplayComfort);
                    ConfirmPlayerVoiceAction(transcript, "已打开控制中心", "已打开画质与屏幕设置", HvrIconKind.Sliders);
                    break;
                case HvrVoiceIntentKind.OpenDriverCalibration:
                    _controlBar?.OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
                    ConfirmPlayerVoiceAction(transcript, "已打开硬件标定设置", "已打开硬件标定面板", HvrIconKind.Settings);
                    break;
                case HvrVoiceIntentKind.CloseSettings:
                    _controlBar?.CloseDrawers();
                    ConfirmPlayerVoiceAction(transcript, "已收起设置", "已关闭设置面板", HvrIconKind.Close);
                    break;
                case HvrVoiceIntentKind.ResetOptics:
                    _projectionRig?.ResetImageSettings();
                    _projectionRig?.ResetScreenSettings();
                    PersistCurrentSettings();
                    _controlBar?.RefreshAllControls();
                    ConfirmPlayerVoiceAction(transcript, "已重置影院画质参数", "已恢复默认影院画质", HvrIconKind.Reload);
                    break;
                case HvrVoiceIntentKind.SetBrightness:
                case HvrVoiceIntentKind.BrightnessUp:
                case HvrVoiceIntentKind.BrightnessDown:
                    if (_projectionRig != null)
                    {
                        var prevImg = _projectionRig.ImageSettings;
                        var img = _projectionRig.ImageSettings;
                        img.Brightness = intent.Kind == HvrVoiceIntentKind.SetBrightness
                            ? Mathf.Clamp(intent.FloatArgument - 1.0f, -0.45f, 0.45f)
                            : Mathf.Clamp(img.Brightness + (intent.Kind == HvrVoiceIntentKind.BrightnessUp ? +0.10f : -0.10f), -0.45f, 0.45f);
                        _projectionRig.SetImageSettings(img);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("亮度", () => { _projectionRig?.SetImageSettings(prevImg); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        int pct = Mathf.RoundToInt((1.0f + img.Brightness) * 100f);
                        ConfirmPlayerVoiceAction(transcript, $"亮度 {pct}%", $"亮度已调至百分之{pct}", HvrIconKind.Sun, Mathf.InverseLerp(-0.45f, 0.45f, img.Brightness), true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.SetSharpness:
                case HvrVoiceIntentKind.SharpnessUp:
                case HvrVoiceIntentKind.SharpnessDown:
                    if (_projectionRig != null)
                    {
                        var prevImg = _projectionRig.ImageSettings;
                        var img = _projectionRig.ImageSettings;
                        img.Sharpness = intent.Kind == HvrVoiceIntentKind.SetSharpness
                            ? Mathf.Clamp01(intent.FloatArgument)
                            : Mathf.Clamp01(img.Sharpness + (intent.Kind == HvrVoiceIntentKind.SharpnessUp ? +0.15f : -0.15f));
                        _projectionRig.SetImageSettings(img);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("锐化", () => { _projectionRig?.SetImageSettings(prevImg); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        int pct = Mathf.RoundToInt(img.Sharpness * 100f);
                        ConfirmPlayerVoiceAction(transcript, $"CAS 锐化 {pct}%", $"锐化已调至百分之{pct}", HvrIconKind.Sparkles, img.Sharpness, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.SetRenderScale:
                case HvrVoiceIntentKind.RenderScaleUp:
                case HvrVoiceIntentKind.RenderScaleDown:
                    {
                        float curRs = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : (_memoryStore != null ? _memoryStore.Global.EyeRenderScale : 1.80f);
                        float nextRs = intent.Kind == HvrVoiceIntentKind.SetRenderScale
                            ? intent.FloatArgument
                            : Mathf.Clamp(curRs + (intent.Kind == HvrVoiceIntentKind.RenderScaleUp ? +0.20f : -0.20f), 0.80f, 2.25f);
                        nextRs = Mathf.Clamp(Mathf.Round(nextRs * 20f) / 20f, 0.80f, 2.25f);
                        _displayGovernor?.SetRenderScale(nextRs);
                        SaveGlobalRenderScale(nextRs);
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("超采样率", () => { _displayGovernor?.SetRenderScale(curRs); SaveGlobalRenderScale(curRs); _controlBar?.RefreshAllControls(); });
                        int eyePx = Mathf.RoundToInt(1600f * nextRs);
                        ConfirmPlayerVoiceAction(
                            transcript,
                            $"超采样 {nextRs:F2}x ({eyePx}px)",
                            $"超采样率已调至{nextRs:F2}倍，单眼分辨率{eyePx}乘{eyePx}",
                            HvrIconKind.Sparkles, Mathf.InverseLerp(0.8f, 2.25f, nextRs), true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.ScreenFlat:
                case HvrVoiceIntentKind.ScreenCurved:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        var s = _projectionRig.ScreenSettings;
                        s.ScreenCurvatureDeg = intent.Kind == HvrVoiceIntentKind.ScreenFlat ? 0f : 32f;
                        _projectionRig.SetScreenSettings(s);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("屏幕曲率", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        ConfirmPlayerVoiceAction(
                            transcript,
                            s.ScreenCurvatureDeg < 1f ? "纯平影院巨幕" : "32° 曲面巨幕",
                            s.ScreenCurvatureDeg < 1f ? "已切换为平面巨幕" : "已切换为曲面巨幕",
                            HvrIconKind.Display, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.WakeWordOn:
                    _voiceService?.SetAlwaysOnWakeEnabled(true);
                    ConfirmPlayerVoiceAction(transcript, "免按键唤醒 · 开", "已开启免按键语音唤醒", HvrIconKind.Mic);
                    break;
                case HvrVoiceIntentKind.WakeWordOff:
                    _voiceService?.SetAlwaysOnWakeEnabled(false);
                    ConfirmPlayerVoiceAction(transcript, "免按键唤醒 · 关", "已关闭免按键唤醒", HvrIconKind.Mic);
                    break;
                case HvrVoiceIntentKind.ReturnHome:
                case HvrVoiceIntentKind.OpenBilibiliHome:
                case HvrVoiceIntentKind.OpenYouTubeHome:
                    ReturnToVrHome();
                    break;
                default:
                    if (!string.IsNullOrWhiteSpace(intent.CleanText))
                    {
                        DispatchAiAssistantQuery(intent.CleanText, HvrAiVisualSource.None);
                    }
                    break;
            }
        }

        public string CaptureActiveVideoFrameJpegBase64(int maxWidth = 1152)
        {
            Texture videoTex = _projectionRig != null
                ? _projectionRig.ActiveTexture
                : (_backend != null ? _backend.FrameTexture : null);
            if (videoTex == null) return string.Empty;

            int stereoIdx = _projectionRig != null ? (int)_projectionRig.StereoMode : 0;
            bool swap = _projectionRig != null && _projectionRig.SwapEyes;
            Rect singleEyeCrop = HvrVisualFrameCapture.ComputeSingleEyeCropRect(stereoIdx, swap);
            return HvrVisualFrameCapture.CaptureTextureToJpegBase64(
                videoTex,
                maxWidth,
                flipVertical: false,
                uvCrop: singleEyeCrop,
                jpegQuality: 80);
        }

        private void DispatchAiAssistantQuery(string query, HvrAiVisualSource visualSource)
        {
            if (_voiceService == null)
            {
                _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            }

            // 在影院观看无字幕外语片并要求“翻译画面字幕”时，若视频正在播放可自动抓取当前单眼无畸变帧
            string imageB64 = visualSource == HvrAiVisualSource.ActiveScreen
                ? CaptureActiveVideoFrameJpegBase64()
                : string.Empty;

            HvrDiagnosticsHud diagHud = FindObjectOfType<HvrDiagnosticsHud>(true);
            HvrLiveOpticsSnapshot liveOpt = HvrPassthroughRuntimeBridge.ReadLiveOpticsSnapshot();
            var ctx = new HvrAiAppContext
            {
                app = "vr-player",
                active_view = "3d_cinema",
                current_url = _activeMediaPath ?? string.Empty,
                current_title = !string.IsNullOrEmpty(_activeMediaPath) ? Path.GetFileName(_activeMediaPath) : "光学测试图",
                reclined_mode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                bare_glasses_166g = HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                vio_6dof_enabled = liveOpt.StereoVio6DofEnabled,
                passthrough_mode = (int)_passthroughMode,
                left_diopter_deg = liveOpt.LeftDiopterDeg,
                right_diopter_deg = liveOpt.RightDiopterDeg,
                brightness = _projectionRig != null ? (1.0f + _projectionRig.ImageSettings.Brightness) : 1.0f,
                sharpness = _projectionRig != null ? _projectionRig.ImageSettings.Sharpness : 0.55f,
                contrast = _projectionRig != null ? _projectionRig.ImageSettings.Contrast : 1.0f,
                saturation = _projectionRig != null ? _projectionRig.ImageSettings.Saturation : 1.0f,
                gamma = _projectionRig != null ? _projectionRig.ImageSettings.Gamma : 1.0f,
                render_scale = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : 1.80f,
                eye_pixel_size = Mathf.RoundToInt(1600f * (_displayGovernor != null ? _displayGovernor.ActiveRenderScale : 1.80f)),
                ipd_mm = liveOpt.IpdMm,
                distortion_enabled = liveOpt.DistortionEnabled,
                distortion_k1 = liveOpt.DistortionK1,
                lens_center_x = liveOpt.LensCenterX,
                lens_center_y = liveOpt.LensCenterY,
                mount_pitch_deg = liveOpt.MountPitchDeg,
                mount_roll_deg = liveOpt.MountRollDeg,
                screen_distance_m = _projectionRig != null ? _projectionRig.ScreenSettings.ScreenDistanceMeters : 3.4f,
                screen_curve_deg = _projectionRig != null ? _projectionRig.ScreenSettings.ScreenCurvatureDeg : 25f,
                dome_zoom = _projectionRig != null ? _projectionRig.ScreenSettings.DomeZoom : 1.0f,
                fisheye_fov_deg = _projectionRig != null ? _projectionRig.ScreenSettings.FisheyeFovDeg : 180f,
                convergence_deg = _projectionRig != null ? _projectionRig.ScreenSettings.StereoConvergenceDeg : 0f,
                autofocus_enabled = _autofocusEngine != null && _autofocusEngine.AutofocusEnabled,
                single_eye_mode = _projectionRig != null && _projectionRig.StereoEyeOverride == VrStereoEyeOverride.ForceLeftEye,
                subtitles_enabled = AreSubtitlesEnabled,
                diagnostics_visible = diagHud != null && diagHud.IsHudVisible,
                is_playing = _backend != null && _backend.IsPlaying,
                projection_mode = _projectionRig != null ? _projectionRig.ProjectionMode.ToString() : "Flat2D",
                stereo_mode = _projectionRig != null ? _projectionRig.StereoMode.ToString() : "Mono",
                recent_video_count = _memoryStore != null ? _memoryStore.GetRecentVideos(10).Count : 0,
                recent_video_titles = BuildRecentVideosSummary(),
                compositor_fps = 1f / Mathf.Max(0.001f, Time.smoothDeltaTime),
                vio_tracking_active = liveOpt.StereoVio6DofEnabled && !HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                tracking_mode = _trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "Desktop",
                video_resolution = _backend != null && _backend.VideoWidth > 0 ? $"{_backend.VideoWidth}x{_backend.VideoHeight}" : string.Empty,
                live_subtitles_enabled = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled,
                last_system_notice = _lastSystemNotice ?? string.Empty
            };

            _voiceService.AskAiAssistant(query, visualSource, imageB64, ctx);
        }

        private string BuildRecentVideosSummary()
        {
            if (_memoryStore == null) return string.Empty;
            var list = _memoryStore.GetRecentVideos(6);
            if (list == null || list.Count == 0) return string.Empty;
            var sb = new System.Text.StringBuilder(256);
            for (int i = 0; i < list.Count; i++)
            {
                VrVideoMemoryRecord r = list[i];
                if (i > 0) sb.Append("; ");
                sb.Append(i + 1).Append('.').Append(string.IsNullOrEmpty(r.DisplayTitle) ? Path.GetFileName(r.FilePath) : r.DisplayTitle);
                if (r.DurationSeconds > 1.0)
                {
                    int pct = Mathf.RoundToInt(Mathf.Clamp01((float)(r.LastPositionSeconds / r.DurationSeconds)) * 100f);
                    sb.Append('(').Append(pct).Append("%)");
                }
            }
            return sb.ToString();
        }

        private void HandleAiResponseReady(HvrAiAssistantResponse resp)
        {
            _controlBar?.RefreshAllControls();
            if (resp != null && resp.actions != null && resp.actions.Length > 0)
            {
                ExecuteAiAgentActions(resp.actions);
            }
        }

        public int ExecuteAiAgentActions(HvrAiAgentAction[] actions)
        {
            if (actions == null || actions.Length == 0) return 0;

            VrImageSettings snapImg = _projectionRig != null ? _projectionRig.ImageSettings : VrImageSettings.Default;
            VrScreenSettings snapScr = _projectionRig != null ? _projectionRig.ScreenSettings : VrScreenSettings.Default;
            bool snapEnv = _projectionRig == null || _projectionRig.CinemaEnvironmentEnabled;
            VrStereoEyeOverride snapEyeOvr = _projectionRig != null ? _projectionRig.StereoEyeOverride : VrStereoEyeOverride.AutoXrStereo;
            VrProjectionMode snapProj = _projectionRig != null ? _projectionRig.ProjectionMode : VrProjectionMode.Flat2D;
            VrStereoMode snapStereo = _projectionRig != null ? _projectionRig.StereoMode : VrStereoMode.Mono;
            bool snapAf = IsAutofocusEnabled;
            bool snapRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
            HvrPassthroughMode snapPt = _passthroughMode;
            float snapDiopL = HvrPassthroughRuntimeBridge.LeftDiopterDeg;
            float snapDiopR = HvrPassthroughRuntimeBridge.RightDiopterDeg;
            float snapRs = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : 1.80f;
            bool snapLiveSub = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled;
            bool anyReversibleChanged = false;

            int executed = 0;
            for (int i = 0; i < actions.Length; i++)
            {
                HvrAiAgentAction act = actions[i];
                if (act == null || string.IsNullOrWhiteSpace(act.tool)) continue;

                string tool = act.tool.Trim().ToLowerInvariant();
                switch (tool)
                {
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

                    case "set_passthrough":
                        {
                            string m = (act.mode ?? string.Empty).Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(m))
                            {
                                HvrPassthroughMode pt = m == "full"
                                    ? HvrPassthroughMode.FullStereo
                                    : (m == "desk" ? HvrPassthroughMode.DeskPortal : HvrPassthroughMode.Off);
                                SetPassthroughMode(pt, suppressHudBanner: true);
                            }
                            if (act.opacity > 0f || act.tint >= 0)
                            {
                                HvrPassthroughRuntimeBridge.SetPassthroughStyle(
                                    act.opacity > 0f ? act.opacity : (float?)null,
                                    act.tint >= 0 ? act.tint : (int?)null);
                            }
                            anyReversibleChanged = true;
                            executed++;
                        }
                        break;

                    case "set_reclined_mode":
                        SetReclinedCeilingMode(act.enabled, suppressHudBanner: true);
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_diopter":
                        SetDiopterPrescription(act.left_deg, act.right_deg, true, showOsd: false);
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_lights_out":
                        _projectionRig?.SetCinemaEnvironmentEnabled(!act.enabled);
                        PersistCurrentSettings();
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_optics_tuning":
                        if (_projectionRig != null)
                        {
                            var img = _projectionRig.ImageSettings;
                            if (act.brightness > 0.1f)
                            {
                                img.Brightness = Mathf.Clamp(act.brightness - 1.0f, -0.45f, 0.45f);
                            }
                            if (act.sharpness >= 0f)
                            {
                                img.Sharpness = Mathf.Clamp01(act.sharpness);
                            }
                            if (act.contrast >= 0.4f && act.contrast <= 2.2f)
                            {
                                img.Contrast = Mathf.Clamp(act.contrast, 0.5f, 2.0f);
                            }
                            if (act.saturation >= 0f && act.saturation <= 2.2f)
                            {
                                img.Saturation = Mathf.Clamp(act.saturation, 0.0f, 2.0f);
                            }
                            if (act.gamma >= 0.4f && act.gamma <= 2.2f)
                            {
                                img.Gamma = Mathf.Clamp(act.gamma, 0.5f, 2.0f);
                            }
                            if (act.render_scale >= 0.80f && act.render_scale <= 2.25f)
                            {
                                float rs = Mathf.Clamp(Mathf.Round(act.render_scale * 20f) / 20f, 0.80f, 2.25f);
                                _displayGovernor?.SetRenderScale(rs);
                                SaveGlobalRenderScale(rs);
                            }
                            _projectionRig.SetImageSettings(img);
                            PersistCurrentSettings();
                        }
                        if (act.ipd_mm >= 54f && act.ipd_mm <= 74f)
                        {
                            HvrPassthroughRuntimeBridge.SetIpdMillimeters(act.ipd_mm);
                        }
                        if (act.distortion_mode == 0 || act.distortion_mode == 1 || act.distortion_k1 >= 0f)
                        {
                            HvrPassthroughRuntimeBridge.SetDistortion(
                                (act.distortion_mode == 0 || act.distortion_mode == 1) ? (act.distortion_mode == 1) : (bool?)null,
                                act.distortion_k1 >= 0f ? act.distortion_k1 : (float?)null);
                        }
                        if (act.lens_center_x > -1f || act.lens_center_y > -1f)
                        {
                            HvrPassthroughRuntimeBridge.SetLensCenterOffset(
                                act.lens_center_x > -1f ? act.lens_center_x : (float?)null,
                                act.lens_center_y > -1f ? act.lens_center_y : (float?)null);
                        }
                        if (act.vio_6dof_mode == 0 || act.vio_6dof_mode == 1)
                        {
                            HvrPassthroughRuntimeBridge.SetStereoVioEnabled(act.vio_6dof_mode == 1);
                        }
                        if (act.mount_pitch_deg > -50f || act.mount_roll_deg > -50f)
                        {
                            HvrPassthroughRuntimeBridge.SetMountOffsets(
                                act.mount_pitch_deg > -50f ? act.mount_pitch_deg : (float?)null,
                                act.mount_roll_deg > -50f ? act.mount_roll_deg : (float?)null);
                        }
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_stereo_comfort":
                        if (_projectionRig != null)
                        {
                            var sc = _projectionRig.ScreenSettings;
                            if (act.convergence_deg >= -12.5f && act.convergence_deg <= 12.5f)
                            {
                                sc.StereoConvergenceDeg = Mathf.Clamp(act.convergence_deg, -12f, 12f);
                            }
                            if (act.vertical_align_deg >= -4.5f && act.vertical_align_deg <= 4.5f)
                            {
                                sc.StereoVerticalDeg = Mathf.Clamp(act.vertical_align_deg, -4f, 4f);
                            }
                            _projectionRig.SetScreenSettings(sc);
                            if (act.autofocus_mode == 0 || act.autofocus_mode == 1)
                            {
                                SetAutofocusExplicit(act.autofocus_mode == 1);
                            }
                            if (act.single_eye_mode == 0 || act.single_eye_mode == 1)
                            {
                                SetSingleEyeExplicit(act.single_eye_mode == 1);
                            }
                            PersistCurrentSettings();
                            executed++;
                        }
                        break;

                    case "adjust_screen":
                        if (_projectionRig != null)
                        {
                            var s = _projectionRig.ScreenSettings;
                            bool changed = false;
                            if (act.distance_m >= 1.5f && act.distance_m <= 8.0f)
                            {
                                s.ScreenDistanceMeters = act.distance_m;
                                changed = true;
                            }
                            else if (Mathf.Abs(act.distance_delta_m) > 0.01f)
                            {
                                if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                                {
                                    s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters + act.distance_delta_m, 1.5f, 8.0f);
                                    changed = true;
                                }
                                else
                                {
                                    AdjustDomeZoom(act.distance_delta_m < 0f ? +0.08f : -0.08f);
                                }
                            }
                            if (act.width_m >= 1.6f && act.width_m <= 8.0f)
                            {
                                s.ScreenWidthMeters = act.width_m;
                                changed = true;
                            }
                            else if (!string.IsNullOrWhiteSpace(act.size_preset))
                            {
                                string sp = act.size_preset.Trim().ToLowerInvariant();
                                s.ScreenWidthMeters = (sp == "standard" || sp == "small") ? 2.6f : (sp == "imax" ? 5.2f : 3.8f);
                                changed = true;
                            }
                            else if (act.cycle_size)
                            {
                                s.ScreenWidthMeters = s.ScreenWidthMeters < 3.2f ? 3.8f : (s.ScreenWidthMeters < 4.6f ? 5.2f : 2.6f);
                                changed = true;
                            }
                            if (act.curve_deg >= 0f && act.curve_deg <= 110f)
                            {
                                s.ScreenCurvatureDeg = act.curve_deg;
                                changed = true;
                            }
                            if (act.dome_zoom >= 0.55f && act.dome_zoom <= 1.40f)
                            {
                                s.DomeZoom = act.dome_zoom;
                                changed = true;
                            }
                            if (act.fisheye_fov_deg >= 140f && act.fisheye_fov_deg <= 230f)
                            {
                                s.FisheyeFovDeg = act.fisheye_fov_deg;
                                changed = true;
                            }
                            if (act.pitch_offset_deg >= -60f && act.pitch_offset_deg <= 89f)
                            {
                                s.DomePitchOffsetDeg = act.pitch_offset_deg;
                                changed = true;
                            }
                            if (act.roll_offset_deg >= -15f && act.roll_offset_deg <= 15f)
                            {
                                s.DomeRollOffsetDeg = act.roll_offset_deg;
                                changed = true;
                            }
                            if (changed)
                            {
                                _projectionRig.SetScreenSettings(s);
                                PersistCurrentSettings();
                            }
                            if (act.recenter)
                            {
                                TriggerRecenter();
                            }
                            executed++;
                        }
                        break;

                    case "playback_control":
                        string cmd = (act.command ?? string.Empty).Trim().ToLowerInvariant();
                        if (cmd == "pause" && _backend != null && _backend.IsPlaying) TogglePlayPause();
                        else if (cmd == "play" && _backend != null && !_backend.IsPlaying) TogglePlayPause();
                        else if (cmd == "toggle") TogglePlayPause();
                        else if (cmd == "next") PlayNextVideo();
                        else if (cmd == "prev") PlayPreviousVideo();
                        else if (cmd == "mute" && _backend != null && !_backend.IsMuted) ToggleMute();
                        else if (cmd == "unmute" && _backend != null && _backend.IsMuted) ToggleMute();
                        else if (cmd == "subtitles_on" && !AreSubtitlesEnabled) ToggleSubtitles();
                        else if (cmd == "subtitles_off" && AreSubtitlesEnabled) ToggleSubtitles();
                        else if (cmd == "autofocus_toggle") ToggleAutofocus();
                        else if (cmd == "autofocus_on") SetAutofocusExplicit(true);
                        else if (cmd == "autofocus_off") SetAutofocusExplicit(false);
                        else if (cmd == "single_eye_toggle") ToggleSingleEyeAntiStrain();
                        else if (cmd == "single_eye_on") SetSingleEyeExplicit(true);
                        else if (cmd == "single_eye_off") SetSingleEyeExplicit(false);
                        else if (cmd == "ab_loop_cycle") CycleAbLoop();
                        else if (cmd == "ab_loop_off") _playlist?.ClearAbLoop();
                        else if (cmd == "test_pattern") ActivateTestPattern();

                        if (Mathf.Abs(act.seek_delta_sec) > 0.5f)
                        {
                            SeekRelative(act.seek_delta_sec);
                        }
                        if (act.speed >= 0.25f && act.speed <= 3.0f)
                        {
                            SetPlaybackSpeedClosest(act.speed);
                        }
                        if (act.volume_pct >= 0 && act.volume_pct <= 100)
                        {
                            SetVolume(act.volume_pct / 100f);
                        }
                        executed++;
                        break;

                    case "set_projection_format":
                        string proj = (act.projection ?? string.Empty).Trim().ToLowerInvariant();
                        if (proj == "2d") SetProjectionModeManual(VrProjectionMode.Flat2D);
                        else if (proj == "180") SetProjectionModeManual(VrProjectionMode.Hemisphere180);
                        else if (proj == "360") SetProjectionModeManual(VrProjectionMode.Sphere360);
                        else if (proj == "fisheye") SetProjectionModeManual(VrProjectionMode.Fisheye180);
                        else if (proj == "eac") SetProjectionModeManual(VrProjectionMode.Eac360);

                        string st = (act.stereo ?? string.Empty).Trim().ToLowerInvariant();
                        if (st == "mono" || st == "sbs" || st == "tb")
                        {
                            ApplyOptionalVoiceStereoHint(st);
                        }
                        if (act.swap_eyes)
                        {
                            ToggleSwapEyes();
                        }
                        if (act.fisheye_fov_deg >= 140f && act.fisheye_fov_deg <= 230f && _projectionRig != null)
                        {
                            var fs = _projectionRig.ScreenSettings;
                            fs.FisheyeFovDeg = act.fisheye_fov_deg;
                            _projectionRig.SetScreenSettings(fs);
                            PersistCurrentSettings();
                        }
                        executed++;
                        break;

                    case "open_media_library":
                        if (act.enabled) _controlBar?.OpenBrowserDrawerExplicit();
                        else _controlBar?.CloseDrawers();
                        executed++;
                        break;

                    case "launch_media":
                        {
                            string src = (act.source ?? string.Empty).Trim().ToLowerInvariant();
                            if (src == "file_picker") OpenSystemFileDialog();
                            else if (src == "test_pattern") ActivateTestPattern();
                            else _controlBar?.OpenBrowserDrawerExplicit();
                            executed++;
                        }
                        break;

                    case "set_diagnostics_hud":
                        {
                            HvrDiagnosticsHud diag = FindObjectOfType<HvrDiagnosticsHud>(true);
                            diag?.SetHudVisible(act.enabled);
                            executed++;
                        }
                        break;

                    case "return_home":
                    case "search_bilibili":
                    case "search_youtube":
                    case "navigate_url":
                        ReturnToVrHome();
                        executed++;
                        break;

                    case "open_settings_panel":
                    case "open_calibration_panel":
                        if (act.enabled) _controlBar?.OpenSettingsDrawerExplicit();
                        else _controlBar?.CloseDrawers();
                        executed++;
                        break;

                    case "reset_optics":
                        _projectionRig?.ResetImageSettings();
                        _projectionRig?.ResetScreenSettings();
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        executed++;
                        break;

                    case "open_ai_config":
                        HvrVoiceAssistantService.OpenAiConfigFileOnDesktop(out string _);
                        executed++;
                        break;
                }
            }

            if (anyReversibleChanged)
            {
                Action compositeUndo = () =>
                {
                    if (_projectionRig != null)
                    {
                        _projectionRig.SetImageSettings(snapImg);
                        _projectionRig.SetScreenSettings(snapScr);
                        _projectionRig.SetCinemaEnvironmentEnabled(snapEnv);
                        _projectionRig.SetStereoEyeOverride(snapEyeOvr);
                        _projectionRig.SetProjectionMode(snapProj);
                        _projectionRig.SetStereoMode(snapStereo);
                    }
                    SetAutofocusExplicit(snapAf);
                    SetReclinedCeilingMode(snapRec, suppressHudBanner: true);
                    SetPassthroughMode(snapPt, suppressHudBanner: true);
                    SetDiopterPrescription(snapDiopL, snapDiopR, true, showOsd: false);
                    _displayGovernor?.SetRenderScale(snapRs);
                    _voiceService?.SetLiveSubtitlesEnabled(snapLiveSub);
                    PersistCurrentSettings();
                    _controlBar?.RefreshAllControls();
                };
                _voiceUndo.Record("AI 场景调整", compositeUndo);
                _voiceHud?.AttachUndoToActiveCard(compositeUndo);
            }

            _controlBar?.RefreshAllControls();
            return executed;
        }

        private void ConfirmPlayerVoiceAction(
            string recognizedTranscript,
            string visualSummary,
            string spokenSummary,
            HvrIconKind icon = HvrIconKind.Check,
            float? barProgress01 = null,
            bool offerUndo = false,
            bool openFineTuneWindow = false)
        {
            if (!string.IsNullOrWhiteSpace(visualSummary))
            {
                _lastSystemNotice = visualSummary.Trim();
            }

            Action undoAct = offerUndo && _voiceUndo.HasPendingUndo ? ExecuteVoiceUndo : (Action)null;
            if (HvrUiPreferences.IsImmersiveSilentVoice)
            {
                HvrUiAudioFeedback.PlaySilentVoiceAck();
                _voiceHud?.ShowSilentControlFeedback(icon, visualSummary, barProgress01, undoAct, (offerUndo || openFineTuneWindow) ? 4.5f : 2.8f);
            }
            else
            {
                _voiceHud?.ShowSilentControlFeedback(icon, visualSummary, barProgress01, undoAct, (offerUndo || openFineTuneWindow) ? 4.5f : 3.2f);
                if (!string.IsNullOrWhiteSpace(spokenSummary))
                {
                    _voiceService?.SpeakQuickFeedbackAsync(spokenSummary);
                }
            }

            _voiceService?.RecordLocalActionContext(visualSummary, openFineTuneWindow);
        }

        private void ExecuteVoiceUndo()
        {
            if (_voiceUndo.TryUndo(out string desc))
            {
                HvrUiAudioFeedback.PlaySilentVoiceAck();
                _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Undo, $"已撤销：{desc}", null, null, 2.4f);
                _controlBar?.RefreshAllControls();
            }
            else
            {
                _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Undo, "暂无可撤销的语音操作", null, null, 2.0f);
            }
        }

        private void PollVoicePassthroughAndRemoteActions()
        {
            if (_input == null) return;

            if (_input.VoiceTriggerDown)
            {
                ToggleVoiceListening();
                return;
            }

            if (_input.PassthroughToggleDown)
            {
                CyclePassthroughMode();
                return;
            }

            HvrRemoteActionFlags acts = _input.RemoteActionsDown;
            if (acts == HvrRemoteActionFlags.None) return;

            if ((acts & HvrRemoteActionFlags.PlayPause) != 0)
            {
                TogglePlayPause();
            }
            if ((acts & HvrRemoteActionFlags.HomeMenu) != 0)
            {
                _controlBar?.ToggleHud();
            }
            if (!Application.isFocused)
            {
                if ((acts & HvrRemoteActionFlags.Left) != 0) SeekRelative(-10.0);
                if ((acts & HvrRemoteActionFlags.Right) != 0) SeekRelative(+10.0);
                if ((acts & HvrRemoteActionFlags.Up) != 0) AdjustVolume(+0.08f);
                if ((acts & HvrRemoteActionFlags.Down) != 0) AdjustVolume(-0.08f);
            }
        }

        public void PlayNextVideo()
        {
            if (_playlist.TryGetNext(out string nextPath))
            {
                OpenVideo(nextPath);
            }
            else
            {
                _controlBar?.ShowStatusToast("当前目录仅此 1 部视频", false, 2.0f);
            }
        }

        public void PlayPreviousVideo()
        {
            if (_playlist.TryGetPrevious(out string prevPath))
            {
                OpenVideo(prevPath);
            }
            else
            {
                _controlBar?.ShowStatusToast("当前目录仅此 1 部视频", false, 2.0f);
            }
        }

        public void CycleAbLoop()
        {
            if (_backend == null || !_backend.IsPrepared)
            {
                return;
            }

            VrAbLoopState next = _playlist.CycleAbLoop(_backend.CurrentTimeSeconds);
            switch (next)
            {
                case VrAbLoopState.PointASet:
                    _controlBar?.ShowStatusToast($"A-B 循环：已设起点 A = {VrUiStyle.FormatTime(_playlist.PointASeconds)}，再按一次设终点 B", false, 3.0f);
                    break;
                case VrAbLoopState.Active:
                    _controlBar?.ShowStatusToast($"A-B 循环已启用：{VrUiStyle.FormatTime(_playlist.PointASeconds)} ↔ {VrUiStyle.FormatTime(_playlist.PointBSeconds)}", false, 3.0f);
                    break;
                default:
                    _controlBar?.ShowStatusToast("已取消 A-B 片段循环", false, 2.0f);
                    break;
            }

            _controlBar?.RefreshAllControls();
        }

        public void ToggleSubtitles()
        {
            if (_subtitleOverlay == null)
            {
                return;
            }

            bool next = !_subtitleOverlay.SubtitlesEnabled;
            _subtitleOverlay.SetEnabled(next);
            if (_memoryStore != null)
            {
                _memoryStore.Global.SubtitlesEnabled = next;
                _memoryStore.MarkGlobalDirty();
                _memoryStore.SaveIfDirty();
            }

            string msg = !_subtitleEngine.HasSubtitles
                ? "当前视频同目录未找到 .srt/.vtt/.ass 字幕文件"
                : (next ? $"已开启字幕（共 {_subtitleEngine.CueCount} 条）" : "已关闭字幕显示");
            _controlBar?.ShowStatusToast(msg, false, 2.2f);
            _controlBar?.RefreshAllControls();
        }

        public void ToggleAutofocus()
        {
            if (_autofocusEngine == null) return;
            SetAutofocusExplicit(!_autofocusEngine.AutofocusEnabled);
        }

        public void SetAutofocusExplicit(bool enabled)
        {
            if (_autofocusEngine == null)
            {
                return;
            }

            _autofocusEngine.SetEnabled(enabled);
            if (_memoryStore != null)
            {
                _memoryStore.Global.AutofocusEnabled = enabled;
                _memoryStore.MarkGlobalDirty();
                _memoryStore.SaveIfDirty();
            }

            _controlBar?.ShowStatusToast(
                enabled ? "已开启：视线中心自动防斗鸡眼对焦 (NCC)" : "已关闭自动对焦（保留手动汇聚值）",
                false,
                2.5f);
            _controlBar?.RefreshAllControls();
        }

        public void ToggleSingleEyeAntiStrain()
        {
            if (_projectionRig == null) return;
            SetSingleEyeExplicit(_projectionRig.StereoEyeOverride == VrStereoEyeOverride.AutoXrStereo);
        }

        public void SetSingleEyeExplicit(bool singleEyeEnabled)
        {
            if (_projectionRig == null)
            {
                return;
            }

            VrStereoEyeOverride next = singleEyeEnabled
                ? VrStereoEyeOverride.ForceLeftEye
                : VrStereoEyeOverride.AutoXrStereo;

            _projectionRig.SetStereoEyeOverride(next);
            PersistCurrentSettings();
            _controlBar?.ShowStatusToast(
                singleEyeEnabled ? "已开启：防晕单眼 2D 模式（零斗鸡眼负担）" : "已恢复：原生双目 3D 立体输出",
                false,
                2.5f);
            _controlBar?.RefreshAllControls();
        }

        public void ActivateTestPattern()
        {
            if (_backend != null && _backend.IsPlaying)
            {
                _backend.Pause();
            }

            _isTestPatternActive = true;
            _activeMediaPath = string.Empty;
            _subtitleEngine.Clear();
            _autofocusEngine?.ResetOffset();
            RegenerateTestPatternForCurrentMode();
            _controlBar?.CloseDrawers();
        }

        public void SetProjectionModeManual(VrProjectionMode mode)
        {
            _isManualFormatOverride = true;
            _projectionRig?.SetProjectionMode(mode);
            if (_isTestPatternActive)
            {
                RegenerateTestPatternForCurrentMode();
            }
            PersistCurrentSettings();
            _controlBar?.NotifyFormatUpdated(_currentFormatGuess, "手动");
            _controlBar?.ResetIdleTimer();
        }

        public void SetStereoModeManual(VrStereoMode mode)
        {
            _isManualFormatOverride = true;
            _projectionRig?.SetStereoMode(mode);
            if (_isTestPatternActive)
            {
                RegenerateTestPatternForCurrentMode();
            }
            PersistCurrentSettings();
            _controlBar?.NotifyFormatUpdated(_currentFormatGuess, "手动");
            _controlBar?.ResetIdleTimer();
        }

        public void ToggleSwapEyes()
        {
            if (_projectionRig == null)
            {
                return;
            }

            _isManualFormatOverride = true;
            _projectionRig.SetSwapEyes(!_projectionRig.SwapEyes);
            PersistCurrentSettings();
            _controlBar?.NotifyFormatUpdated(_currentFormatGuess, "手动");
            _controlBar?.ResetIdleTimer();
        }

        public void TogglePlayPause()
        {
            if (_isTestPatternActive)
            {
                _controlBar?.ShowStatusToast("当前为光学测试图，点击【片库】或按 [O] 加载视频", false, 3.0f);
                return;
            }

            _backend?.TogglePlayPause();
            if (_backend != null && !_backend.IsPlaying)
            {
                SaveCurrentPlaybackProgress(true);
            }
            _controlBar?.RefreshAllControls();
        }

        public void SeekRelative(double deltaSeconds)
        {
            if (_backend == null || !_backend.IsPrepared)
            {
                return;
            }

            _backend.SeekRelative(deltaSeconds);
            string dir = deltaSeconds >= 0 ? $"+{deltaSeconds:F0}s" : $"{deltaSeconds:F0}s";
            _controlBar?.ShowStatusToast($"进度跳转 {dir} ({VrUiStyle.FormatTime(_backend.CurrentTimeSeconds)})", false, 1.8f);
        }

        public void SetVolume(float volume01)
        {
            if (_backend == null)
            {
                return;
            }

            _backend.IsMuted = false;
            _backend.Volume = Mathf.Clamp01(volume01);
            if (_memoryStore != null)
            {
                _memoryStore.Global.Volume = _backend.Volume;
                _memoryStore.MarkGlobalDirty();
            }
            _controlBar?.RefreshAllControls();
        }

        public void AdjustVolume(float delta)
        {
            if (_backend == null)
            {
                return;
            }

            SetVolume(_backend.Volume + delta);
            _controlBar?.ShowStatusToast($"音量：{Mathf.RoundToInt(_backend.Volume * 100f)}%", false, 1.5f);
        }

        public void ToggleMute()
        {
            if (_backend == null)
            {
                return;
            }

            _backend.IsMuted = !_backend.IsMuted;
            _controlBar?.RefreshAllControls();
        }

        public void CyclePlaybackSpeed()
        {
            _speedIndex = (_speedIndex + 1) % PlaybackSpeedSteps.Length;
            ApplyPlaybackSpeedIndex();
        }

        public void StepPlaybackSpeed(int direction)
        {
            _speedIndex = Mathf.Clamp(_speedIndex + direction, 0, PlaybackSpeedSteps.Length - 1);
            ApplyPlaybackSpeedIndex();
        }

        public void TriggerRecenter()
        {
            Vector3 headFwd = _input != null ? (_input.HeadWorldRotation * Vector3.forward).normalized : Vector3.forward;
            if (headFwd.y > 0.55f && !HvrPassthroughRuntimeBridge.IsReclinedMode)
            {
                HvrPassthroughRuntimeBridge.SetReclinedMode(true);
            }

            // 仅在非 OpenXR 桌面模拟器下调用软件 _displayGovernor.Recenter()；
            // 真机 OpenXR 下绝不篡改软件偏航偏移（防止与 OpenXR 双目渲染相机失步造成重影与对焦偏移），
            // 而是直接将巨幕/全景穹顶的「水平方向 + 上下高低」完整对齐到当前真实视线！
            bool isRealXr = _displayGovernor != null && _displayGovernor.IsXrDisplayRunning;
            if (!isRealXr)
            {
                _displayGovernor?.Recenter();
            }
            if (_input is HvrUnifiedInputManager uim)
            {
                uim.RecenterSpatialMouseToHead();
            }

            _projectionRig?.RecenterDisplay(includePitch: true);
            PersistCurrentSettings();
            _controlBar?.SnapToSweetSpot(includePitch: true);
            _subtitleOverlay?.SnapToSweetSpot(includePitch: true);
            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
            _controlBar?.RefreshAllControls();

            float pitchDeg = _projectionRig != null ? _projectionRig.ScreenSettings.DomePitchOffsetDeg : 0f;
            string toast = Mathf.Abs(pitchDeg) >= 3.5f
                ? $"已对齐当前视线（水平 + 高低 {pitchDeg:+0;-0;0}° · 按 R 恢复水平 0°）"
                : "画面已水平对齐至当前正前方";
            _controlBar?.ShowStatusToast(toast, false, 2.4f);
        }

        public void PersistCurrentSettings()
        {
            if (_memoryStore == null || _projectionRig == null)
            {
                return;
            }

            _memoryStore.Global.CinemaEnvironmentEnabled = _projectionRig.CinemaEnvironmentEnabled;
            _memoryStore.Global.DefaultSharpness = _projectionRig.ImageSettings.Sharpness;
            _memoryStore.MarkGlobalDirty();

            if (!string.IsNullOrEmpty(_activeMediaPath))
            {
                _memoryStore.SaveVideoSettings(
                    _activeMediaPath,
                    _projectionRig.ProjectionMode,
                    _projectionRig.StereoMode,
                    _projectionRig.SwapEyes,
                    _projectionRig.StereoEyeOverride,
                    _projectionRig.ScreenSettings,
                    _projectionRig.ImageSettings);
            }

            _memoryStore.SaveIfDirty();
        }

        public void SaveGlobalRenderScale(float renderScale)
        {
            if (_memoryStore != null)
            {
                _memoryStore.Global.EyeRenderScale = renderScale;
                _memoryStore.MarkGlobalDirty();
                _memoryStore.SaveIfDirty();
            }
            _controlBar?.ShowStatusToast($"渲染超采样清晰度：{renderScale:F2}x", false, 2.2f);
        }

        public void AdjustStereoConvergence(float deltaDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.StereoConvergenceDeg = Mathf.Clamp(s.StereoConvergenceDeg + deltaDeg, -12f, 12f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"防斗鸡眼汇聚：{s.StereoConvergenceDeg:+0.0;-0.0;0.0}°（正值推远近景，Backspace 归零）", false, 2.2f);
        }

        public void AdjustDomeZoom(float deltaZoom)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            float cur = s.DomeZoom <= 0.01f ? 1.0f : s.DomeZoom;
            s.DomeZoom = Mathf.Clamp(cur + deltaZoom, 0.55f, 1.40f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"视野缩放：{s.DomeZoom:F2}x", false, 2.0f);
        }

        public void AdjustDomePitch(float deltaDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.DomePitchOffsetDeg = Mathf.Clamp(s.DomePitchOffsetDeg + deltaDeg, -75f, 89.5f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"画面高低基准：{s.DomePitchOffsetDeg:+0;-0;0}°（正值抬高至天花板，R 恢复水平）", false, 2.2f);
        }

        public void AdjustDomeYaw(float deltaDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.DomeYawOffsetDeg = Mathf.Clamp(s.DomeYawOffsetDeg + deltaDeg, -180f, 180f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"画面水平基准：{s.DomeYawOffsetDeg:+0;-0;0}°", false, 2.0f);
        }

        public void AdjustBrightness(float delta)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Brightness = Mathf.Clamp(img.Brightness + delta, -0.5f, 0.5f);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"画面亮度：{img.Brightness:+0.00;-0.00;0.00}（F7 降亮 / F8 提亮）", false, 2.0f);
        }

        public void AdjustSharpness(float delta)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Sharpness = Mathf.Clamp01(img.Sharpness + delta);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"AMD CAS 锐化：{Mathf.RoundToInt(img.Sharpness * 100f)}%（F9 减 / F10 加）", false, 2.0f);
        }

        public void ResetStereoComfort()
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.StereoConvergenceDeg = 0f;
            s.StereoVerticalDeg = 0f;
            s.DomeRollOffsetDeg = 0f;
            s.DomeZoom = 1.0f;
            s.DomePitchOffsetDeg = 0f;
            s.DomeYawOffsetDeg = 0f;
            _projectionRig.SetScreenSettings(s);
            _autofocusEngine?.ResetOffset();
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast("已重置防斗鸡眼、缩放与画面基准", false, 2.0f);
        }

        private void AutoLoadMatchingSubtitle(string videoPath)
        {
            _subtitleEngine.Clear();
            string subPath = VrSubtitleEngine.FindMatchingSubtitlePath(videoPath);
            if (!string.IsNullOrEmpty(subPath))
            {
                _subtitleEngine.LoadFromFile(subPath);
            }
        }

        private void SaveCurrentPlaybackProgress(bool flushDisk)
        {
            if (_memoryStore == null || _backend == null || string.IsNullOrEmpty(_activeMediaPath) || !_backend.IsPrepared)
            {
                return;
            }

            _memoryStore.UpdatePlaybackProgress(_activeMediaPath, _backend.CurrentTimeSeconds, _backend.DurationSeconds);
            if (flushDisk)
            {
                _memoryStore.SaveIfDirty(true);
            }
            else
            {
                _memoryStore.SaveIfDirty();
            }
        }

        private void ApplyPlaybackSpeedIndex()
        {
            float speed = PlaybackSpeedSteps[_speedIndex];
            if (_backend != null)
            {
                _backend.PlaybackSpeed = speed;
            }
            _controlBar?.RefreshAllControls();
            _controlBar?.ShowStatusToast($"播放倍速：{speed:0.##}x", false, 1.8f);
        }

        private void ApplyProjectionAndStereo(VrProjectionMode proj, VrStereoMode stereo, bool swapEyes)
        {
            if (_projectionRig == null) return;
            _projectionRig.SetStereoMode(stereo);
            _projectionRig.SetSwapEyes(swapEyes);
            _projectionRig.SetProjectionMode(proj);
        }

        private void RegenerateTestPatternForCurrentMode()
        {
            if (_projectionRig == null) return;
            ReleaseTestPatternTexture();
            VrProjectionMode proj = _projectionRig.ProjectionMode;
            VrStereoMode stereo = _projectionRig.StereoMode;
            _activeTestPatternTex = VrTestPatternGenerator.CreatePattern(proj, stereo);

            float aspect = (float)_activeTestPatternTex.width / Mathf.Max(1, _activeTestPatternTex.height);
            _projectionRig.SetVideoTexture(_activeTestPatternTex, aspect);

            string label = $"光学测试图 ({VrVideoFormatGuess.FormatProjectionShort(proj)} · {VrVideoFormatGuess.FormatStereoShort(stereo)})";
            _controlBar?.NotifyTestPatternActive(true, label);
        }

        private void ReleaseTestPatternTexture()
        {
            if (_activeTestPatternTex != null)
            {
                Destroy(_activeTestPatternTex);
                _activeTestPatternTex = null;
            }
        }

        private void SubscribeBackendEvents()
        {
            if (_backend == null) return;
            _backend.OnPrepared += HandleBackendPrepared;
            _backend.OnTextureReady += HandleBackendTextureReady;
            _backend.OnStateChanged += HandleBackendStateChanged;
            _backend.OnCompleted += HandleBackendCompleted;
            _backend.OnError += HandleBackendError;
        }

        private void UnsubscribeBackendEvents()
        {
            if (_backend == null) return;
            _backend.OnPrepared -= HandleBackendPrepared;
            _backend.OnTextureReady -= HandleBackendTextureReady;
            _backend.OnStateChanged -= HandleBackendStateChanged;
            _backend.OnCompleted -= HandleBackendCompleted;
            _backend.OnError -= HandleBackendError;
        }

        private void HandleBackendPrepared(IVrVideoBackend backend)
        {
            if (!_loadedFromMemory && !_isManualFormatOverride && !_currentFormatGuess.WasDetected)
            {
                VrVideoFormatGuess refined = VrVideoFormatDetector.RefineWithVideoDimensions(
                    _currentFormatGuess,
                    backend.SourceUri,
                    backend.VideoWidth,
                    backend.VideoHeight);
                if (refined.WasDetected)
                {
                    _currentFormatGuess = refined;
                    ApplyProjectionAndStereo(refined.Projection, refined.Stereo, refined.SwapEyes);
                    _controlBar?.NotifyFormatUpdated(_currentFormatGuess, $"自动:{refined.MatchedRule}");
                }
            }

            if (_projectionRig != null && backend.FrameTexture != null)
            {
                _projectionRig.SetVideoTexture(backend.FrameTexture, backend.AspectRatio);
                if (!_loadedFromMemory)
                {
                    _projectionRig.RecenterDisplay(false);
                }
            }

            // 自动断点续播（若零拷贝 D3D11VA 已在 Open 时直接起播于断点附近则免二次 Seek）
            if (_pendingResumeSeconds >= 5.0 && backend.DurationSeconds > _pendingResumeSeconds + 2.0)
            {
                double resumeAt = _pendingResumeSeconds;
                _pendingResumeSeconds = 0.0;
                if (Math.Abs(backend.CurrentTimeSeconds - resumeAt) > 4.0)
                {
                    backend.SeekSeconds(resumeAt);
                }
            }
            else
            {
                _pendingResumeSeconds = 0.0;
            }

            _controlBar?.SnapToSweetSpot();
            _subtitleOverlay?.SnapToSweetSpot();
            _liveSubtitleOverlay?.SnapToSweetSpot();
            _controlBar?.RefreshAllControls();
            if (!string.IsNullOrEmpty(_activeMediaPath))
            {
                _voiceService?.UpdateDynamicAsrContext(Path.GetFileNameWithoutExtension(_activeMediaPath));
            }
            string readyToast = $"就绪：{backend.VideoWidth}×{backend.VideoHeight} · {VrVideoFormatGuess.FormatProjectionShort(_projectionRig.ProjectionMode)}·{VrVideoFormatGuess.FormatStereoShort(_projectionRig.StereoMode)} · {VrUiStyle.FormatTime(backend.DurationSeconds)}";
            _lastSystemNotice = readyToast;
            _controlBar?.ShowStatusToast(readyToast, false, 3.0f);
        }

        private void HandleBackendTextureReady(IVrVideoBackend backend, Texture tex, int width, int height)
        {
            if (_projectionRig != null && tex != null)
            {
                _projectionRig.SetVideoTexture(tex, backend.AspectRatio);
            }
        }

        private void HandleBackendStateChanged(IVrVideoBackend backend, VrVideoPlaybackState state)
        {
            _controlBar?.RefreshAllControls();
        }

        private void HandleBackendCompleted(IVrVideoBackend backend)
        {
            SaveCurrentPlaybackProgress(true);
            _controlBar?.SetHudVisible(true, true);
            _controlBar?.ShowStatusToast("播放完毕 · 按 [N] 播下一部或点击【▶】重播", false, 4.0f);
        }

        private void HandleBackendError(IVrVideoBackend backend, VrVideoError error)
        {
            _controlBar?.SetHudVisible(true, true);
            _controlBar?.ShowStatusToast($"播放失败：{error.Message}", true, 8.0f);
        }

        private void HandleTrackingModeChanged(HvrTrackingMode previous, HvrTrackingMode current)
        {
            Debug.Log($"[VR视频播放器] 追踪模式切换：{previous} -> {current}");
            _controlBar?.ShowStatusToast($"交互模式：{current}", false, 2.2f);
        }

        private void PollKeyboardShortcuts()
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            bool isDesktop = _trackingDetector == null || _trackingDetector.CurrentMode == HvrTrackingMode.DesktopSimulator;
            bool isGaze = _trackingDetector != null && _trackingDetector.CurrentMode == HvrTrackingMode.ThreeDofGaze;
            bool ctrlHeld = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);

            if (UnityEngine.Input.GetKeyDown(KeyCode.F5) && _trackingDetector != null)
            {
                _trackingDetector.ActiveOverride = HvrTrackingModeOverride.ForceThreeDofGaze;
                _controlBar?.ShowStatusToast("已切换：头瞄准星 + 鼠标点击模式 (按 F1 恢复自动)", false, 3.0f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F6))
            {
                ToggleAutofocus();
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F7))
            {
                AdjustBrightness(-0.05f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F8))
            {
                AdjustBrightness(0.05f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F9))
            {
                AdjustSharpness(-0.10f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F10))
            {
                AdjustSharpness(0.10f);
            }

            // 优先从统一 VR 空间鼠标（hvr_raw_mouse）读取全局滚轮（中键显隐/重居中与右键返回由 VrPlayerControlBar 统一处理，零重复冲突）
            float scrollY = 0f;
            if (!isDesktop && _input != null && _input.PrimaryPointer.IsSpatialMouse)
            {
                scrollY = _input.PrimaryPointer.ScrollDelta;
            }
            else
            {
                scrollY = UnityEngine.Input.mouseScrollDelta.y;
            }

            if (Mathf.Abs(scrollY) > 0.05f)
            {
                bool overUi = HvrServiceRegistry.TryResolve(out HvrPointerRaycaster rc) && rc != null && rc.IsExternalUiHovered;
                if (!overUi)
                {
                    if (ctrlHeld && _projectionRig != null)
                    {
                        if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                        {
                            var s = _projectionRig.ScreenSettings;
                            s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters - scrollY * 0.25f, 1.5f, 8.0f);
                            _projectionRig.SetScreenSettings(s);
                            PersistCurrentSettings();
                            _controlBar?.RefreshAllControls();
                            _controlBar?.ShowStatusToast($"巨幕距离：{s.ScreenDistanceMeters:F2}m（Ctrl+滚轮调远近）", false, 1.8f);
                        }
                        else
                        {
                            AdjustDomeZoom(scrollY > 0f ? 0.05f : -0.05f);
                        }
                    }
                    else
                    {
                        AdjustVolume(scrollY > 0f ? 0.05f : -0.05f);
                    }
                }
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.Space) && !isGaze)
            {
                TogglePlayPause();
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.U))
            {
                _projectionRig?.RecenterDisplay(true);
                PersistCurrentSettings();
                _controlBar?.SnapToSweetSpot();
                _subtitleOverlay?.SnapToSweetSpot();
                _controlBar?.RefreshAllControls();
                _controlBar?.ShowStatusToast("已按当前视线（含上下倾角）设为新基准，按 R 恢复水平", false, 2.5f);
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.LeftArrow))
            {
                if (ctrlHeld) AdjustDomeYaw(-5f);
                else SeekRelative(-10.0);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.RightArrow))
            {
                if (ctrlHeld) AdjustDomeYaw(5f);
                else SeekRelative(10.0);
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.UpArrow))
            {
                if (ctrlHeld) AdjustDomePitch(5f);
                else AdjustVolume(0.1f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.DownArrow))
            {
                if (ctrlHeld) AdjustDomePitch(-5f);
                else AdjustVolume(-0.1f);
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.I)) AdjustDomePitch(5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.K)) AdjustDomePitch(-5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.J)) AdjustDomeYaw(-5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.L)) AdjustDomeYaw(5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.H)) _controlBar?.ToggleHud();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.B)) _controlBar?.ToggleBrowserDrawer();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.O)) OpenSystemFileDialog();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.V)) OpenOnlineUrlFromClipboard();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.T)) ActivateTestPattern();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.C)) ToggleSubtitles();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.N)) PlayNextVideo();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.P)) PlayPreviousVideo();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha1)) SetProjectionModeManual(VrProjectionMode.Flat2D);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha2)) SetProjectionModeManual(VrProjectionMode.Hemisphere180);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha3)) SetProjectionModeManual(VrProjectionMode.Sphere360);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha4)) SetProjectionModeManual(VrProjectionMode.Fisheye180);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha9)) SetProjectionModeManual(VrProjectionMode.Eac360);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha5)) SetStereoModeManual(VrStereoMode.Mono);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha6)) SetStereoModeManual(VrStereoMode.SideBySide);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha7)) SetStereoModeManual(VrStereoMode.TopBottom);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha8)) ToggleSingleEyeAntiStrain();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha0)) ToggleSwapEyes();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.LeftBracket)) StepPlaybackSpeed(-1);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.RightBracket)) StepPlaybackSpeed(1);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Equals) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadPlus)) AdjustStereoConvergence(0.5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Minus) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadMinus)) AdjustStereoConvergence(-0.5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.PageUp)) AdjustDomeZoom(0.05f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.PageDown)) AdjustDomeZoom(-0.05f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Backspace)) ResetStereoComfort();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Escape))
            {
                if (_voiceService != null && _voiceService.IsSpeaking)
                {
                    _voiceService.StopSpeaking();
                }
                else if (_controlBar != null && _controlBar.HasOpenDrawer)
                {
                    _controlBar.CloseDrawers();
                }
                else
                {
                    ReturnToVrHome();
                }
            }
#endif
        }

        private void PollControllerThumbstickControls(float dt)
        {
            if (_input == null || _input.ActiveTrackingMode == HvrTrackingMode.DesktopSimulator)
            {
                return;
            }

            if (_thumbstickSeekCooldown > 0f)
            {
                _thumbstickSeekCooldown -= dt;
            }

            Vector2 axis = _input.PrimaryPointer.PrimaryAxis2D;
            if (Mathf.Abs(axis.x) > 0.72f && _thumbstickSeekCooldown <= 0f && _backend != null && _backend.IsPrepared)
            {
                SeekRelative(axis.x > 0f ? 10.0 : -10.0);
                _thumbstickSeekCooldown = 0.45f;
            }

            if (Mathf.Abs(axis.y) > 0.45f && _backend != null)
            {
                _backend.IsMuted = false;
                _backend.Volume = Mathf.Clamp01(_backend.Volume + axis.y * 0.65f * dt);
            }
        }

        private string ResolveStartupMediaPath()
        {
            if (!string.IsNullOrWhiteSpace(_initialVideoPath))
            {
                return _initialVideoPath;
            }

            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 1; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith("-"))
                    {
                        continue;
                    }

                    if (VrOnlineStreamResolver.IsHttpUrl(arg))
                    {
                        return arg;
                    }

                    if (File.Exists(arg))
                    {
                        string ext = Path.GetExtension(arg).ToLowerInvariant();
                        if (ext == ".mp4" || ext == ".m4v" || ext == ".mov" || ext == ".webm" ||
                            ext == ".wmv" || ext == ".asf" || ext == ".avi" || ext == ".mkv")
                        {
                            return arg;
                        }
                    }
                }
            }
            catch
            {
                // Ignore CLI parsing error
            }

            return string.Empty;
        }

        // ---- IHvrControlCenterHost (共享全局控制中心桥接) ----

        public HvrControlCenterSnapshot CaptureControlCenterSnapshot()
        {
            VrScreenSettings scr = _projectionRig != null ? _projectionRig.ScreenSettings : VrScreenSettings.Default;
            VrImageSettings img = _projectionRig != null ? _projectionRig.ImageSettings : VrImageSettings.Default;
            float rs = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : (_memoryStore != null ? _memoryStore.Global.EyeRenderScale : 1.80f);
            string aiSummary = _voiceService != null && _voiceService.IsAiConfigured
                ? $"已连接 {_voiceService.AiProviderLabel} · {_voiceService.AiModelLabel}"
                : "未配置云端 API Key（本地离线控机与字幕随时可用）";
            string modeLabel = _trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "Desktop";
            string telSummary = $"3D 影院 · 90Hz · 追踪 {modeLabel} · 超采样 {rs:F2}x ({Mathf.RoundToInt(1600f * rs)}px)";
            HvrLiveOpticsSnapshot opt = HvrPassthroughRuntimeBridge.ReadLiveOpticsSnapshot();

            return new HvrControlCenterSnapshot
            {
                IsPlayerContext = true,
                IsBrowserContext = false,
                LightsOut = _projectionRig != null && !_projectionRig.CinemaEnvironmentEnabled,
                PassthroughMode = _passthroughMode,
                ReclinedMode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                BareGlasses166g = HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                WakeWordEnabled = _voiceService != null && _voiceService.AlwaysOnWakeEnabled,
                Brightness = Mathf.Clamp(1.0f + img.Brightness, 0.70f, 1.50f),
                Volume01 = _backend != null ? (_backend.IsMuted ? 0f : _backend.Volume) : 0.85f,
                ScreenDistanceM = scr.ScreenDistanceMeters,
                Sharpness01 = img.Sharpness,
                LeftDiopterDeg = opt.LeftDiopterDeg,
                RightDiopterDeg = opt.RightDiopterDeg,
                Contrast = img.Contrast,
                Saturation = img.Saturation,
                Gamma = img.Gamma,
                ScreenWidthM = scr.ScreenWidthMeters,
                ScreenCurvatureDeg = scr.ScreenCurvatureDeg,
                WebZoomPercent = 100,
                PitchOffsetDeg = scr.DomePitchOffsetDeg,
                RollOffsetDeg = scr.DomeRollOffsetDeg,
                DomeZoom = scr.DomeZoom <= 0.01f ? 1.0f : scr.DomeZoom,
                FisheyeFovDeg = scr.FisheyeFovDeg,
                ProjectionModeIndex = _projectionRig != null ? (int)_projectionRig.ProjectionMode : 0,
                StereoModeIndex = _projectionRig != null ? (int)_projectionRig.StereoMode : 0,
                AutofocusEnabled = IsAutofocusEnabled,
                SingleEyeMode = _projectionRig != null && _projectionRig.StereoEyeOverride != VrStereoEyeOverride.AutoXrStereo,
                SwapEyes = _projectionRig != null && _projectionRig.SwapEyes,
                ConvergenceDeg = scr.StereoConvergenceDeg,
                VerticalAlignDeg = scr.StereoVerticalDeg,
                AiConfigured = _voiceService != null && _voiceService.IsAiConfigured,
                AiStatusSummary = aiSummary,
                EyeRenderScale = rs,
                IpdMm = opt.IpdMm,
                DistortionEnabled = opt.DistortionEnabled,
                DistortionK1 = opt.DistortionK1,
                LensCenterX = opt.LensCenterX,
                LensCenterY = opt.LensCenterY,
                StereoVio6DofEnabled = opt.StereoVio6DofEnabled,
                MountPitchDeg = opt.MountPitchDeg,
                MountRollDeg = opt.MountRollDeg,
                TelemetrySummary = telSummary
            };
        }

        public void SetLightsOut(bool dimmed)
        {
            _projectionRig?.SetCinemaEnvironmentEnabled(!dimmed);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void ToggleReclinedMode() => ToggleReclinedCeilingMode();

        public void SetWakeWordEnabled(bool enabled)
        {
            _voiceService?.SetAlwaysOnWakeEnabled(enabled);
        }

        public void ToggleVirtualKeyboard()
        {
            _controlBar?.OpenBrowserDrawerExplicit();
        }

        public void RequestExitOrHome() => ReturnToVrHome();

        public void SetBrightness(float value)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Brightness = Mathf.Clamp(value - 1.0f, -0.45f, 0.45f);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
        }

        public void SetSharpness(float sharpness01)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Sharpness = Mathf.Clamp01(sharpness01);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
        }

        public void SetColorTuning(float contrast, float saturation, float gamma)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Contrast = Mathf.Clamp(contrast, 0.5f, 2.0f);
            img.Saturation = Mathf.Clamp(saturation, 0.0f, 2.0f);
            img.Gamma = Mathf.Clamp(gamma, 0.5f, 2.0f);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
        }

        public void SetDiopter(float leftDeg, float rightDeg)
        {
            SetDiopterPrescription(leftDeg, rightDeg, true, showOsd: false);
        }

        public void ApplyVisualPreset(int presetIndex)
        {
            if (_projectionRig == null) return;
            var img = VrImageSettings.Default;
            if (presetIndex == 1)
            {
                img.Sharpness = 0.65f;
                img.Contrast = 1.06f;
            }
            else if (presetIndex == 2)
            {
                img.Brightness = -0.14f;
                img.Contrast = 0.96f;
                img.Gamma = 1.08f;
            }
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetScreenDistance(float meters)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.ScreenDistanceMeters = Mathf.Clamp(meters, 1.5f, 8.0f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void CycleSizePreset()
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.ScreenWidthMeters = s.ScreenWidthMeters < 3.2f ? 3.8f : (s.ScreenWidthMeters < 4.6f ? 5.2f : 2.6f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetScreenCurvature(float deg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.ScreenCurvatureDeg = Mathf.Clamp(deg, 0f, 110f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void SetEnvironmentTheme(HvrEnvironmentTheme theme)
        {
            _projectionRig?.SetEnvironmentTheme(theme);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetWebZoomPercent(int pct) { }

        public void SetAdvancedSpaceOffsets(float pitchDeg, float rollDeg, float domeZoom, float fisheyeFov)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.DomePitchOffsetDeg = Mathf.Clamp(pitchDeg, -60f, 89f);
            s.DomeRollOffsetDeg = Mathf.Clamp(rollDeg, -15f, 15f);
            s.DomeZoom = Mathf.Clamp(domeZoom, 0.55f, 1.40f);
            s.FisheyeFovDeg = Mathf.Clamp(fisheyeFov, 140f, 230f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void SetProjectionMode(int modeIndex)
        {
            if (modeIndex >= 0 && modeIndex <= 4)
            {
                SetProjectionModeManual((VrProjectionMode)modeIndex);
            }
        }

        public void SetStereoMode(int stereoIndex)
        {
            if (stereoIndex >= 0 && stereoIndex <= 2)
            {
                SetStereoModeManual((VrStereoMode)stereoIndex);
            }
        }

        public void SetAutofocusEnabled(bool enabled) => SetAutofocusExplicit(enabled);

        public void SetSingleEyeMode(bool enabled) => SetSingleEyeExplicit(enabled);

        public void SetStereoFineTuning(float convergenceDeg, float verticalAlignDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.StereoConvergenceDeg = Mathf.Clamp(convergenceDeg, -12f, 12f);
            s.StereoVerticalDeg = Mathf.Clamp(verticalAlignDeg, -4f, 4f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void TriggerOpticalTestPattern() => ActivateTestPattern();

        public void OpenAiConfigOnDesktop()
        {
            HvrVoiceAssistantService.OpenAiConfigFileOnDesktop(out string _);
        }

        public void ClearAiMemory()
        {
            _voiceService?.ClearAiConversationMemoryAsync();
            _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Check, "已清空 AI 多轮对话记忆", null, null, 2.2f);
        }

        public void SetEyeRenderScale(float scale)
        {
            float clamped = Mathf.Clamp(Mathf.Round(scale * 20f) / 20f, 0.80f, 2.25f);
            _displayGovernor?.SetRenderScale(clamped);
            SaveGlobalRenderScale(clamped);
        }

        public void SetIpdMm(float ipdMm)
        {
            HvrPassthroughRuntimeBridge.SetIpdMillimeters(ipdMm);
        }

        public void SetDistortion(bool enabled, float k1)
        {
            HvrPassthroughRuntimeBridge.SetDistortion(enabled, k1);
            _controlBar?.RefreshAllControls();
        }

        public void SetLensCenter(float cx, float cy)
        {
            HvrPassthroughRuntimeBridge.SetLensCenterOffset(cx, cy);
        }

        public void SetStereoVio6Dof(bool enabled)
        {
            HvrPassthroughRuntimeBridge.SetStereoVioEnabled(enabled);
            _controlBar?.RefreshAllControls();
        }

        public void SetMountAngles(float pitchDeg, float rollDeg)
        {
            HvrPassthroughRuntimeBridge.SetMountOffsets(pitchDeg, rollDeg);
        }

        public void ResetToRecommendedDefaults()
        {
            HvrPassthroughRuntimeBridge.SetReclinedMode(false);
            HvrPassthroughRuntimeBridge.ResetOpticsToCv10Defaults();
            _projectionRig?.ResetScreenSettings();
            _projectionRig?.ResetImageSettings();
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetCalibrationBeaconVisible(bool visible)
        {
            _projectionRig?.SetCalibrationBeaconVisible(visible);
        }
    }
}
