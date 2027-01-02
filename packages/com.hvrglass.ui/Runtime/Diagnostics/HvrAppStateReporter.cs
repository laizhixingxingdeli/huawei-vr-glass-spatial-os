using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HvrGlass.UI
{
    /// <summary>
    /// 供具体应用（如 vr-home / vr-player）补充自身特有状态字段的轻量探针接口。
    /// </summary>
    public interface IHvrAppRuntimeStateProbe
    {
        void PopulateAppState(HvrAppStateSnapshot state);
    }

    /// <summary>
    /// 写出至 builds/hvr_app_state.json 的跨应用统一可观测状态快照（供 tools/hvr-ctl.ps1 读取与 wait-state 断言）。
    /// </summary>
    [Serializable]
    public sealed class HvrAppStateSnapshot
    {
        public string app = string.Empty;
        public int pid;
        public long updated_unix_ms;
        public int frame_count;
        public float app_fps;

        public string active_surface = string.Empty;
        public string tracking_mode = string.Empty;

        public bool hud_visible = true;
        public bool dock_visible = true;
        public bool control_center_open;
        public string control_center_category = string.Empty;
        public bool calibration_wizard_open;
        public bool media_picker_open;
        public bool has_open_drawer;
        public bool virtual_keyboard_open;
        public bool diagnostics_hud_open;

        public string passthrough_mode = "Off";
        public bool reclined_mode;
        public bool lights_out;
        public bool wake_word_enabled;

        public float brightness;
        public float volume;
        public float sharpness;
        public float ipd_mm;
        public float render_scale;
        public float left_diopter_deg;
        public float right_diopter_deg;
        public bool distortion_enabled;
        public bool vio_6dof_enabled;
        public bool zero_copy_active;

        public string projection = "Flat2D";
        public string stereo = "Mono";
        public bool autofocus_enabled;
        public bool single_eye_mode;
        public bool swap_eyes;

        public string playback_state = "Idle";
        public bool is_playing;
        public double playback_time_sec;
        public double playback_duration_sec;
        public float playback_speed = 1.0f;
        public string media_title = string.Empty;
        public bool subtitles_enabled;
        public bool cinema_decoder_active;
        public bool browser_keep_alive;
        public bool browser_muted;
        public string browser_url = string.Empty;

        public string voice_state = "Idle";
        public bool voice_daemon_ready;
        public bool voice_full_duplex;
        public bool live_subtitles_enabled;
        public string last_transcript = string.Empty;
    }

    /// <summary>
    /// 跨应用自动挂载的状态上报组件：在运行时每 0.25s 原子写出 hvr_app_state.json，
    /// 不污染任何 AppController 业务代码，也不在编辑器批处理冒烟测试期间启动。
    /// </summary>
    public sealed class HvrAppStateReporter : MonoBehaviour
    {
        private const float WriteIntervalSeconds = 0.25f;
        private const float ComponentRescanIntervalSeconds = 1.5f;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly HvrAppStateSnapshot _snapshot = new HvrAppStateSnapshot();
        private string _stateFilePath;
        private int _processId;
        private float _writeTimer;
        private float _rescanTimer;
        private float _smoothedDt = 0.0111f;

        private IHvrControlCenterHost _controlHost;
        private IHvrAppRuntimeStateProbe _appProbe;
        private IHvrInputService _inputService;
        private HvrControlCenterPanel _controlCenter;
        private HvrUnifiedSystemDock _systemDock;
        private HvrInVrMediaPickerPanel _mediaPicker;
        private HvrLiveSubtitleOverlay _liveSubtitleOverlay;
        private HvrDiagnosticsHud _diagnosticsHud;
        private HvrVoiceAssistantService _voiceService;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoBootstrap()
        {
            if (!Application.isPlaying || Application.isBatchMode)
            {
                return;
            }

            if (FindObjectOfType<HvrAppStateReporter>() != null)
            {
                return;
            }

            var go = new GameObject("[HVR_AppStateReporter]");
            DontDestroyOnLoad(go);
            go.AddComponent<HvrAppStateReporter>();
        }

        private void Awake()
        {
            _processId = Process.GetCurrentProcess().Id;
            _stateFilePath = ResolveStateFilePath();
            RescanSceneReferences();
        }

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt > 0.0001f && dt < 1.0f)
            {
                _smoothedDt += (dt - _smoothedDt) * 0.12f;
            }

            _rescanTimer += dt;
            if (_rescanTimer >= ComponentRescanIntervalSeconds || _controlHost == null)
            {
                _rescanTimer = 0f;
                RescanSceneReferences();
            }

            _writeTimer += dt;
            if (_writeTimer >= WriteIntervalSeconds)
            {
                _writeTimer = 0f;
                CaptureAndWriteSnapshot();
            }
        }

        private void RescanSceneReferences()
        {
            if (_inputService == null || (_inputService is UnityEngine.Object uo && uo == null))
            {
                HvrServiceRegistry.TryResolve(out _inputService);
            }

            if (_controlCenter == null) _controlCenter = FindObjectOfType<HvrControlCenterPanel>(true);
            if (_systemDock == null) _systemDock = FindObjectOfType<HvrUnifiedSystemDock>(true);
            if (_mediaPicker == null) _mediaPicker = FindObjectOfType<HvrInVrMediaPickerPanel>(true);
            if (_liveSubtitleOverlay == null) _liveSubtitleOverlay = FindObjectOfType<HvrLiveSubtitleOverlay>(true);
            if (_diagnosticsHud == null) _diagnosticsHud = FindObjectOfType<HvrDiagnosticsHud>(true);
            if (_voiceService == null) _voiceService = FindObjectOfType<HvrVoiceAssistantService>(true);

            if (_controlHost == null || (_controlHost is UnityEngine.Object hostObj && hostObj == null) ||
                _appProbe == null || (_appProbe is UnityEngine.Object probeObj && probeObj == null))
            {
                MonoBehaviour[] behaviours = FindObjectsOfType<MonoBehaviour>(true);
                for (int i = 0; i < behaviours.Length; i++)
                {
                    MonoBehaviour mb = behaviours[i];
                    if (mb == null) continue;
                    if (_controlHost == null && mb is IHvrControlCenterHost host) _controlHost = host;
                    if (_appProbe == null && mb is IHvrAppRuntimeStateProbe probe) _appProbe = probe;
                }
            }
        }

        private void CaptureAndWriteSnapshot()
        {
            if (string.IsNullOrEmpty(_stateFilePath))
            {
                return;
            }

            _snapshot.app = Application.productName;
            _snapshot.pid = _processId;
            _snapshot.updated_unix_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _snapshot.frame_count = Time.frameCount;
            _snapshot.app_fps = Mathf.Round((1.0f / Mathf.Max(0.0005f, _smoothedDt)) * 10f) / 10f;
            _snapshot.tracking_mode = _inputService != null
                ? _inputService.ActiveTrackingMode.ToString()
                : HvrTrackingMode.DesktopSimulator.ToString();

            _snapshot.dock_visible = _systemDock != null && _systemDock.Fader != null
                ? _systemDock.Fader.IsShown
                : true;
            _snapshot.hud_visible = _snapshot.dock_visible;

            _snapshot.control_center_open = _controlCenter != null && _controlCenter.IsOpen;
            _snapshot.control_center_category = _controlCenter != null
                ? _controlCenter.ActiveCategory.ToString()
                : string.Empty;
            _snapshot.calibration_wizard_open = _controlCenter != null && _controlCenter.IsCalibrationWizardOpen;
            _snapshot.media_picker_open = _mediaPicker != null && _mediaPicker.IsOpen;
            _snapshot.has_open_drawer = _snapshot.control_center_open || _snapshot.media_picker_open;
            _snapshot.diagnostics_hud_open = _diagnosticsHud != null && _diagnosticsHud.IsHudVisible;

            if (_controlHost != null)
            {
                try
                {
                    HvrControlCenterSnapshot cc = _controlHost.CaptureControlCenterSnapshot();
                    _snapshot.active_surface = cc.IsPlayerContext
                        ? "Player"
                        : (cc.IsBrowserContext ? "Browser" : "Home");
                    _snapshot.passthrough_mode = cc.PassthroughMode.ToString();
                    _snapshot.reclined_mode = cc.ReclinedMode;
                    _snapshot.lights_out = cc.LightsOut;
                    _snapshot.wake_word_enabled = cc.WakeWordEnabled;
                    _snapshot.brightness = Round3(cc.Brightness);
                    _snapshot.volume = Round3(cc.Volume01);
                    _snapshot.sharpness = Round3(cc.Sharpness01);
                    _snapshot.ipd_mm = Round3(cc.IpdMm);
                    _snapshot.render_scale = Round3(cc.EyeRenderScale);
                    _snapshot.left_diopter_deg = Round3(cc.LeftDiopterDeg);
                    _snapshot.right_diopter_deg = Round3(cc.RightDiopterDeg);
                    _snapshot.distortion_enabled = cc.DistortionEnabled;
                    _snapshot.vio_6dof_enabled = cc.StereoVio6DofEnabled;
                    _snapshot.projection = MapProjectionName(cc.ProjectionModeIndex);
                    _snapshot.stereo = MapStereoName(cc.StereoModeIndex);
                    _snapshot.autofocus_enabled = cc.AutofocusEnabled;
                    _snapshot.single_eye_mode = cc.SingleEyeMode;
                    _snapshot.swap_eyes = cc.SwapEyes;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[HvrAppStateReporter] CaptureControlCenterSnapshot 异常：{ex.Message}");
                }
            }

            if (_voiceService != null)
            {
                _snapshot.voice_state = _voiceService.State.ToString();
                _snapshot.voice_daemon_ready = _voiceService.IsDaemonReady;
                _snapshot.voice_full_duplex = _voiceService.IsFullDuplexConnected;
                _snapshot.live_subtitles_enabled = _voiceService.IsLiveSubtitlesEnabled ||
                                                   (_liveSubtitleOverlay != null && _liveSubtitleOverlay.IsEnabled);
                _snapshot.last_transcript = _voiceService.LastTranscript ?? string.Empty;
            }
            else
            {
                _snapshot.live_subtitles_enabled = _liveSubtitleOverlay != null && _liveSubtitleOverlay.IsEnabled;
            }

            if (_appProbe != null)
            {
                try
                {
                    _appProbe.PopulateAppState(_snapshot);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[HvrAppStateReporter] AppProbe 异常：{ex.Message}");
                }
            }

            WriteJsonAtomically(_stateFilePath, JsonUtility.ToJson(_snapshot, true));
        }

        private static string ResolveStateFilePath()
        {
            string envPath = Environment.GetEnvironmentVariable("HVR_APP_STATE_FILE");
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                return envPath.Trim();
            }

            string wsRoot = Environment.GetEnvironmentVariable("HVR_WORKSPACE_ROOT");
            if (!string.IsNullOrWhiteSpace(wsRoot))
            {
                return Path.Combine(wsRoot.Trim(), "builds", "hvr_app_state.json");
            }

            try
            {
                // builds/<app>/<app>_Data -> builds/hvr_app_state.json
                string candidateBuildsDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
                if (Directory.Exists(candidateBuildsDir))
                {
                    return Path.Combine(candidateBuildsDir, "hvr_app_state.json");
                }
            }
            catch { }

            return Path.Combine(Application.persistentDataPath, "hvr_app_state.json");
        }

        private static void WriteJsonAtomically(string targetPath, string json)
        {
            try
            {
                string dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tmpPath = targetPath + ".tmp";
                File.WriteAllText(tmpPath, json, Utf8NoBom);
                File.Copy(tmpPath, targetPath, true);
                File.Delete(tmpPath);
            }
            catch
            {
                // 读取侧瞬时占用时静默跳过本帧，0.25s 后下次刷新覆盖
            }
        }

        private static string MapProjectionName(int idx)
        {
            switch (idx)
            {
                case 0: return "Flat2D";
                case 1: return "VR180";
                case 2: return "Sphere360";
                case 3: return "Fisheye180";
                case 4: return "EAC360";
                default: return "Flat2D";
            }
        }

        private static string MapStereoName(int idx)
        {
            switch (idx)
            {
                case 0: return "Mono";
                case 1: return "SBS";
                case 2: return "TB";
                default: return "Mono";
            }
        }

        private static float Round3(float v) => Mathf.Round(v * 1000f) / 1000f;
    }
}
