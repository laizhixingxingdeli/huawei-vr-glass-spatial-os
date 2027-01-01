using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HvrGlass.Core;
using UnityEngine;

namespace HvrGlass.Input
{
    public enum HvrVoiceServiceState
    {
        Idle = 0,
        Listening = 1,
        Transcribing = 2,
        Thinking = 3,
        Speaking = 4
    }

    [Serializable]
    public sealed class HvrVoiceDaemonResponse
    {
        public bool ok;
        public bool ready;
        public string text;
        public bool empty;
        public float latency_ms;
        public string device;
        public string model;
        public string error;
        public bool ai_configured;
        public string ai_provider;
        public string ai_model;
        public bool ai_vision_configured;
        public string ai_vision_model;
        public bool tts_enabled;
        public string tts_voice;
        public bool always_on_wake_enabled = true;
    }

    /// <summary>
    /// 眼镜内置双麦 + RTX 4070S 离线 Whisper + 0 显存云端大模型/多模态视觉 + 眼镜双扬声器神经 TTS 总管服务：
    /// - 听：直接锁定「麦克风 (HUAWEI GLASS CV10)」，~120ms 本地 GPU 离线识别；
    /// - 想 & 看：连接 127.0.0.1:17890/assistant 调用云端兼容 OpenAI 接口大模型（支持画面翻译、透视识物与多步 Agent 控机）；
    /// - 说：直接锁定「扬声器 (HUAWEI GLASS CV10)」播报 24kHz 神经语音，看片自动平滑压低背景音（Audio Ducking），再按语音键秒打断（Barge-In）。
    /// </summary>
    public sealed partial class HvrVoiceAssistantService : MonoBehaviour
    {
        private const string DaemonBaseUrl = "http://127.0.0.1:17890";
        private const string DaemonWsUrl = "ws://127.0.0.1:17891";

        private struct WsOutboundFrame
        {
            public bool IsBinary;
            public byte[] Data;
        }

        private readonly HvrGlassesMicRecorder _recorder = new HvrGlassesMicRecorder();
        private readonly HvrGlassesSpeakerPlayer _speaker = new HvrGlassesSpeakerPlayer();
        private readonly object _queueLock = new object();
        private readonly Queue<Action> _mainThreadActions = new Queue<Action>();

        private CancellationTokenSource _wsCts;
        private readonly ConcurrentQueue<WsOutboundFrame> _wsSendQueue = new ConcurrentQueue<WsOutboundFrame>();
        private readonly SemaphoreSlim _wsSendSignal = new SemaphoreSlim(0);
        private volatile bool _isFullDuplexConnected;
        private int _pendingAudioFrameCount;
        private int _activeStreamSpeechId;
        private string _lastSentWsStateJson = string.Empty;
        private bool _voiceBargeInEnabled = true;

        private bool _daemonSpawnAttempted;
        private volatile bool _isDaemonReady;
        private volatile bool _isAiConfigured;
        private string _daemonDeviceLabel = "RTX GPU";
        private string _aiProviderLabel = "unconfigured";
        private string _aiModelLabel = string.Empty;

        private float _duckTargetRatio = 0.22f;
        private float _currentDuckFactor = 1.0f;
        private float _lastNotifiedBrowserDuck = 1.0f;
        private float _baseAudioListenerVolume = 1.0f;
        private bool _capturedBaseListenerVol;
        private int _activeAiRequestId;
        private bool _alwaysOnWakeEnabled = true;
        private bool _syncedWakeFromDaemon;
        private volatile bool _wakeProbeInFlight;
        private float _speakerEchoCooldownTimer;
        private float _pendingPostChimeListenDelay = -1f;
        private float _followUpGraceTimer;
        private float _followUpWindowDuration = AiFollowUpDurationSeconds;
        private const float AiFollowUpDurationSeconds = 7.5f;
        private const float FineTuneFollowUpDurationSeconds = 5.0f;
        private bool _lastTurnWasAiDialogue;
        private bool _liveSubtitlesEnabled;
        private string _lastSentAsrContextKey = string.Empty;
        private int _activeTtsFeedbackId;
        private byte[] _cachedTwoToneWakeChimeWav;
        private byte[] _cachedOneShotAckChimeWav;

        public HvrVoiceServiceState State { get; private set; } = HvrVoiceServiceState.Idle;
        public bool AlwaysOnWakeEnabled => _alwaysOnWakeEnabled;
        public bool IsFullDuplexConnected => _isFullDuplexConnected;
        public bool VoiceBargeInEnabled
        {
            get => _voiceBargeInEnabled;
            set
            {
                _voiceBargeInEnabled = value;
                SyncFullDuplexStateIfChanged(force: true);
            }
        }
        public bool IsStandbyWakeListening => _recorder.IsStandbyListening || (_isFullDuplexConnected && _recorder.IsHardwareStreamOpen);
        public bool IsInFollowUpWindow => _followUpGraceTimer > 0f;
        public float FollowUpRemainingSeconds => Mathf.Max(0f, _followUpGraceTimer);
        public float FollowUpProgress01 => Mathf.Clamp01(_followUpGraceTimer / Mathf.Max(0.5f, _followUpWindowDuration));
        public bool IsLiveSubtitlesEnabled => _liveSubtitlesEnabled;
        public bool IsListening => State == HvrVoiceServiceState.Listening;
        public bool IsTranscribing => State == HvrVoiceServiceState.Transcribing;
        public bool IsThinking => State == HvrVoiceServiceState.Thinking;
        public bool IsSpeaking => State == HvrVoiceServiceState.Speaking || _speaker.IsPlaying;
        public bool IsDaemonReady => _isDaemonReady;
        public bool IsAiConfigured => _isAiConfigured;
        public string AiProviderLabel => _aiProviderLabel;
        public string AiModelLabel => _aiModelLabel;

        public string ActiveMicName => _recorder.ActiveDeviceName;
        public bool IsGlassesHardwareMic => _recorder.IsGlassesHardwareMic;
        public string ActiveSpeakerName => _speaker.ActiveSpeakerName;
        public bool IsGlassesHardwareSpeaker => _speaker.IsGlassesHardwareSpeaker;
        public float LiveAudioLevel01 => State == HvrVoiceServiceState.Speaking ? _speaker.CurrentLevel01 : _recorder.CurrentLevel01;
        public string LastTranscript { get; private set; } = string.Empty;
        public string LastAiReply { get; private set; } = string.Empty;

        public event Action<HvrVoiceServiceState, string> OnStateChanged;
        public event Action<string, float> OnTranscriptReady;
        public event Action<HvrAiAssistantResponse> OnAiResponseReady;
        public event Action<string> OnVoiceNotice;
        public event Action<float> OnAudioDuckingChanged;
        public event Action<string> OnBargeInTriggered;
        public event Action<HvrLiveSubtitleEvent> OnLiveSubtitleReceived;
        public event Action<bool> OnLiveSubtitlesStateChanged;

        public static HvrVoiceAssistantService EnsureInstalled(Transform parent = null)
        {
            if (HvrServiceRegistry.TryResolve(out HvrVoiceAssistantService existing) && existing != null)
            {
                return existing;
            }

            var go = new GameObject("HvrGlassesVoiceAssistantService");
            if (parent != null)
            {
                go.transform.SetParent(parent, false);
            }
            return go.AddComponent<HvrVoiceAssistantService>();
        }

        private void Awake()
        {
            HvrServiceRegistry.Register(this);
            _cachedTwoToneWakeChimeWav = HvrGlassesSpeakerPlayer.GenerateWakeChimeWav(true);
            _cachedOneShotAckChimeWav = HvrGlassesSpeakerPlayer.GenerateWakeChimeWav(false);
            _recorder.OnUtteranceFinished += HandleUtteranceFinished;
            _recorder.OnWakeCandidateUtterance += HandleWakeCandidateUtterance;
            _recorder.OnRawPcm16Chunk += HandleRawMicPcmChunk;
            _recorder.OnCancelledOrError += HandleRecorderCancelled;
            _speaker.OnPlaybackFinished += HandleSpeakerPlaybackFinished;
        }

        private void Start()
        {
            EnsureLocalGpuDaemonWarmAsync();
            if (_alwaysOnWakeEnabled && Application.isPlaying)
            {
                _recorder.SetStandbyWakeEnabled(true, out string _);
            }
            if (Application.isPlaying)
            {
                StartFullDuplexWebSocketLoop();
            }
        }

        private void OnDestroy()
        {
            StopFullDuplexWebSocketLoop();
            _recorder.OnUtteranceFinished -= HandleUtteranceFinished;
            _recorder.OnWakeCandidateUtterance -= HandleWakeCandidateUtterance;
            _recorder.OnRawPcm16Chunk -= HandleRawMicPcmChunk;
            _recorder.OnCancelledOrError -= HandleRecorderCancelled;
            _speaker.OnPlaybackFinished -= HandleSpeakerPlaybackFinished;
            _recorder.Dispose();
            _speaker.Dispose();
            RestoreAudioListenerImmediate();
            HvrServiceRegistry.Unregister<HvrVoiceAssistantService>(this);
        }

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;

            if (_speaker.IsPlaying)
            {
                _speaker.Tick(dt);
                _speakerEchoCooldownTimer = 0.28f;
            }
            else if (_speakerEchoCooldownTimer > 0f)
            {
                _speakerEchoCooldownTimer -= dt;
            }

            if (_followUpGraceTimer > 0f && State == HvrVoiceServiceState.Idle && !_speaker.IsPlaying)
            {
                _followUpGraceTimer -= dt;
            }

            if (_pendingPostChimeListenDelay >= 0f)
            {
                _pendingPostChimeListenDelay -= dt;
                if (_pendingPostChimeListenDelay <= 0f && !_speaker.IsPlaying)
                {
                    _pendingPostChimeListenDelay = -1f;
                    StartListeningAfterWakeWord();
                }
            }

            bool fdActive = _isFullDuplexConnected;
            _recorder.FullDuplexStreamingMode = fdActive;
            _recorder.UpdateLiveLevelInStandby = fdActive;

            if (fdActive && !_recorder.IsHardwareStreamOpen && (_alwaysOnWakeEnabled || State == HvrVoiceServiceState.Listening))
            {
                _recorder.EnsureStreamingOpen(out string _);
            }

            _recorder.SuppressStandbyWakeCapture = !fdActive && (
                _speaker.IsPlaying ||
                _speakerEchoCooldownTimer > 0f ||
                _pendingPostChimeListenDelay >= 0f ||
                State != HvrVoiceServiceState.Idle);

            if (State == HvrVoiceServiceState.Listening ||
                _recorder.IsStandbyListening ||
                (fdActive && _recorder.IsHardwareStreamOpen))
            {
                _recorder.Tick(dt);
            }

            if (fdActive)
            {
                SyncFullDuplexStateIfChanged(force: false);
            }

            UpdateSmoothAudioDucking(dt);

            lock (_queueLock)
            {
                while (_mainThreadActions.Count > 0)
                {
                    Action act = _mainThreadActions.Dequeue();
                    act?.Invoke();
                }
            }
        }

        /// <summary>
        /// 全双工语音键交互：
        /// - 若 AI 正在播报语音 (Speaking)：按一下立即 <2ms 打断播报并开始聆听下一句追问（Barge-In）；
        /// - 若正在聆听 (Listening)：再按一下立即截断并识别；
        /// - 空闲状态：开始用眼镜双麦聆听。
        /// </summary>
        public void ToggleListening()
        {
            if (State == HvrVoiceServiceState.Speaking || _speaker.IsPlaying)
            {
                StopSpeaking();
                StartListening();
                return;
            }

            if (State == HvrVoiceServiceState.Listening)
            {
                if (_isFullDuplexConnected)
                {
                    SendWsControl("stop_listening");
                    SetState(HvrVoiceServiceState.Transcribing, "正在识别…");
                }
                else
                {
                    _recorder.FinishImmediately();
                }
                return;
            }

            if (State == HvrVoiceServiceState.Transcribing)
            {
                return;
            }

            if (State == HvrVoiceServiceState.Thinking)
            {
                // 允许取消过慢的网络请求并重新说话
                Interlocked.Increment(ref _activeAiRequestId);
                Interlocked.Increment(ref _activeStreamSpeechId);
                if (_isFullDuplexConnected)
                {
                    SendWsControl("cancel");
                }
                StartListening();
                return;
            }

            StartListening();
        }

        public bool StartListening()
        {
            if (State == HvrVoiceServiceState.Listening)
            {
                return true;
            }

            StopSpeaking();
            EnsureLocalGpuDaemonWarmAsync();

            if (_isFullDuplexConnected)
            {
                if (!_recorder.EnsureStreamingOpen(out string streamErr))
                {
                    SetState(HvrVoiceServiceState.Idle, streamErr);
                    OnVoiceNotice?.Invoke(streamErr);
                    return false;
                }

                SendWsControl("start_listening");
                string micTagFd = _recorder.IsGlassesHardwareMic ? "眼镜双麦 CV10" : _recorder.ActiveDeviceName;
                SetState(HvrVoiceServiceState.Listening, $"正在聆听 ({micTagFd}) · 可随时说话或打断…");
                return true;
            }

            bool canUsePreRoll = _recorder.IsStandbyListening;
            if (!_recorder.StartRecording(out string err, includePreRoll: canUsePreRoll))
            {
                SetState(HvrVoiceServiceState.Idle, err);
                OnVoiceNotice?.Invoke(err);
                return false;
            }

            string micTag = _recorder.IsGlassesHardwareMic ? "眼镜双麦 CV10" : _recorder.ActiveDeviceName;
            SetState(HvrVoiceServiceState.Listening, $"正在聆听 ({micTag}) · 可说播控指令或直接向 AI 提问...");
            return true;
        }

        public void CancelListening()
        {
            if (State == HvrVoiceServiceState.Listening)
            {
                if (_isFullDuplexConnected)
                {
                    SendWsControl("cancel");
                }
                else
                {
                    _recorder.Cancel("已取消语音输入");
                }
                SetState(HvrVoiceServiceState.Idle, "已取消");
            }
            else if (State == HvrVoiceServiceState.Speaking || _speaker.IsPlaying)
            {
                StopSpeaking();
            }
        }

        public void StopSpeaking()
        {
            Interlocked.Increment(ref _activeStreamSpeechId);
            if (_speaker.IsPlaying)
            {
                _speaker.Stop();
            }
            if (_isFullDuplexConnected)
            {
                SendWsControl("stop_speaking");
            }
            if (State == HvrVoiceServiceState.Speaking)
            {
                SetState(HvrVoiceServiceState.Idle, string.Empty);
            }
        }

        /// <summary>
        /// 向本地守护的 /assistant 发起云端大模型 + 多模态视觉 + Agent 工具调用 + 神经语音 TTS 请求（全程后台线程，90Hz 零掉帧）。
        /// </summary>
        public void AskAiAssistant(
            string query,
            HvrAiVisualSource visualSource,
            string imageJpegBase64,
            HvrAiAppContext appContext)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return;
            }

            StopSpeaking();
            int reqId = Interlocked.Increment(ref _activeAiRequestId);
            int speechId = Interlocked.Increment(ref _activeStreamSpeechId);

            string visualBadge = visualSource == HvrAiVisualSource.ActiveScreen
                ? " · 正在读取当前画面"
                : (visualSource == HvrAiVisualSource.PassthroughCamera ? " · 正在读取透视双摄" : string.Empty);
            SetState(HvrVoiceServiceState.Thinking, $"AI 助手正在思考{visualBadge}...");

            string visStr = visualSource == HvrAiVisualSource.ActiveScreen
                ? "screen"
                : (visualSource == HvrAiVisualSource.PassthroughCamera ? "passthrough" : "none");

            // 优先走真全双工 WebSocket 流式问答通道：首句合成完毕立即流式发声，且全程支持随时插话打断！
            if (_isFullDuplexConnected)
            {
                var wsQuery = new HvrVoiceStreamQueryMessage
                {
                    type = "assistant_query",
                    request_id = reqId,
                    speech_id = speechId,
                    query = query.Trim(),
                    visual_source = visStr,
                    image_jpeg_base64 = imageJpegBase64 ?? string.Empty,
                    tts_enabled = true,
                    app_context = appContext ?? new HvrAiAppContext()
                };
                EnqueueWsTextJson(JsonUtility.ToJson(wsQuery, false));
                return;
            }

            var reqPayload = new HvrAiAssistantRequest
            {
                query = query.Trim(),
                visual_source = visStr,
                image_jpeg_base64 = imageJpegBase64 ?? string.Empty,
                tts_enabled = true,
                app_context = appContext ?? new HvrAiAppContext()
            };
            string reqJson = JsonUtility.ToJson(reqPayload, false);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_isDaemonReady)
                    {
                        WaitForDaemonReady(6000);
                    }

                    byte[] bodyBytes = Encoding.UTF8.GetBytes(reqJson);
                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/assistant");
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 28000;
                    req.ReadWriteTimeout = 28000;
                    req.ContentLength = bodyBytes.Length;

                    using (Stream reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                    }

                    string respText;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        respText = sr.ReadToEnd();
                    }

                    HvrAiAssistantResponse parsed = JsonUtility.FromJson<HvrAiAssistantResponse>(respText);
                    byte[] ttsWavBytes = null;
                    if (parsed != null && !string.IsNullOrEmpty(parsed.tts_wav_base64))
                    {
                        try
                        {
                            ttsWavBytes = Convert.FromBase64String(parsed.tts_wav_base64);
                        }
                        catch
                        {
                            ttsWavBytes = null;
                        }
                    }

                    EnqueueMainThread(() =>
                    {
                        if (reqId != _activeAiRequestId)
                        {
                            return; // 用户已发起新语音，丢弃旧回复
                        }

                        if (parsed == null || !parsed.ok)
                        {
                            string fail = parsed != null && !string.IsNullOrEmpty(parsed.error)
                                ? $"AI 助手请求失败：{parsed.error}"
                                : "AI 助手服务未响应";
                            SetState(HvrVoiceServiceState.Idle, fail);
                            OnVoiceNotice?.Invoke(fail);
                            return;
                        }

                        _isAiConfigured = !parsed.needs_api_key;
                        if (!string.IsNullOrEmpty(parsed.provider)) _aiProviderLabel = parsed.provider;
                        if (!string.IsNullOrEmpty(parsed.model)) _aiModelLabel = parsed.model;
                        if (parsed.audio_ducking_ratio > 0.02f && parsed.audio_ducking_ratio <= 1.0f)
                        {
                            _duckTargetRatio = parsed.audio_ducking_ratio;
                        }

                        LastAiReply = parsed.reply_text ?? string.Empty;

                        // 1. 先触发 Agent 控机回调与 HUD 卡片渲染
                        _lastTurnWasAiDialogue = true;
                        OnAiResponseReady?.Invoke(parsed);

                        // 2. 紧接着通过眼镜双扬声器播报自然语音 TTS，播报完毕后自动开启 7.5 秒真·多轮连续追问窗口
                        _followUpWindowDuration = AiFollowUpDurationSeconds;
                        _followUpGraceTimer = AiFollowUpDurationSeconds;
                        if (ttsWavBytes != null && ttsWavBytes.Length > 100 && _speaker.PlayWavBytes(ttsWavBytes, out string _))
                        {
                            SetState(HvrVoiceServiceState.Speaking, LastAiReply);
                        }
                        else
                        {
                            SetState(HvrVoiceServiceState.Idle, LastAiReply);
                        }
                    });
                }
                catch (Exception ex)
                {
                    EnqueueMainThread(() =>
                    {
                        if (reqId != _activeAiRequestId) return;
                        string msg = $"连接本地 AI 守护超时或出错：{ex.Message}";
                        SetState(HvrVoiceServiceState.Idle, msg);
                        OnVoiceNotice?.Invoke(msg);
                    });
                }
            });
        }

        public static string ResolveAiConfigPath()
        {
            string root = HvrPassthroughRuntimeBridge.ResolveWorkspaceRoot();
            return Path.Combine(root, "config", "hvr_ai_assistant.json");
        }

        public static bool OpenAiConfigFileOnDesktop(out string configPath)
        {
            configPath = ResolveAiConfigPath();
            try
            {
                if (!File.Exists(configPath))
                {
                    return false;
                }
                Process.Start(new ProcessStartInfo
                {
                    FileName = "notepad.exe",
                    Arguments = $"\"{configPath}\"",
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[HvrVoiceAssistant] 打开 AI 配置文件失败：{ex.Message}");
                return false;
            }
        }

    }
}
