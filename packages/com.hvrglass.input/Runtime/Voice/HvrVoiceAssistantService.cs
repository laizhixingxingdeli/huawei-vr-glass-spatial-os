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
    public sealed class HvrVoiceAssistantService : MonoBehaviour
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

        /// <summary>
        /// 本地毫秒级设置/播控执行完毕后的即时语音播报反馈（<1ms 先完成硬件动作，后台异步合成/命中缓存 24kHz 晓晓语音朗读结果）：
        /// 彻底解决“有时有声音、有时没声音、不知道有没有识别成功”的割裂感！
        /// </summary>
        public void SpeakQuickFeedbackAsync(string spokenText)
        {
            if (string.IsNullOrWhiteSpace(spokenText)) return;

            _lastTurnWasAiDialogue = false;
            _followUpGraceTimer = 0f; // 单步快捷控机完成后不长时间敞开麦克风，避免看片误收电影台词
            int ttsId = Interlocked.Increment(ref _activeTtsFeedbackId);

            if (_isFullDuplexConnected)
            {
                int speechId = Interlocked.Increment(ref _activeStreamSpeechId);
                LastAiReply = spokenText.Trim();
                var msg = new HvrVoiceStreamTtsSpeakMessage
                {
                    type = "tts_speak",
                    speech_id = speechId,
                    text = spokenText.Trim()
                };
                EnqueueWsTextJson(JsonUtility.ToJson(msg, false));
                return;
            }

            string reqJson = JsonUtility.ToJson(new HvrTtsOnlyRequest { text = spokenText.Trim() }, false);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_isDaemonReady && !CheckDaemonHealthOnce())
                    {
                        return;
                    }

                    byte[] bodyBytes = Encoding.UTF8.GetBytes(reqJson);
                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/tts");
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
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

                    HvrTtsOnlyResponse parsed = JsonUtility.FromJson<HvrTtsOnlyResponse>(respText);
                    if (parsed == null || !parsed.ok || string.IsNullOrEmpty(parsed.tts_wav_base64))
                    {
                        return;
                    }

                    byte[] wavBytes = Convert.FromBase64String(parsed.tts_wav_base64);
                    EnqueueMainThread(() =>
                    {
                        if (ttsId != _activeTtsFeedbackId) return;
                        if (State == HvrVoiceServiceState.Listening || State == HvrVoiceServiceState.Thinking) return;

                        LastAiReply = spokenText;
                        if (wavBytes != null && wavBytes.Length > 100 && _speaker.PlayWavBytes(wavBytes, out string _))
                        {
                            SetState(HvrVoiceServiceState.Speaking, spokenText);
                        }
                    });
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("tts_quick", $"[HvrVoiceAssistant] 快速语音播报失败：{ex.Message}");
                }
            });
        }

        private void HandleSpeakerPlaybackFinished()
        {
            if (_lastTurnWasAiDialogue)
            {
                _followUpGraceTimer = Mathf.Clamp(_followUpWindowDuration, 3.0f, AiFollowUpDurationSeconds);
            }
            if (State == HvrVoiceServiceState.Speaking)
            {
                SetState(HvrVoiceServiceState.Idle, LastAiReply);
            }
        }

        public void EndFollowUpWindow()
        {
            _followUpGraceTimer = 0f;
            _lastTurnWasAiDialogue = false;
            SyncFullDuplexStateIfChanged(force: false);
        }

        /// <summary>
        /// 交互情商：当用户说“不用了 / 下去吧 / 退下 / 闭嘴”时，立即停播语音、取消进行中的云端推理、清空追问窗并通知守护进程静默休眠。
        /// </summary>
        public void DismissAssistantQuietly()
        {
            Interlocked.Increment(ref _activeAiRequestId);
            Interlocked.Increment(ref _activeStreamSpeechId);
            _pendingPostChimeListenDelay = -1f;
            _followUpGraceTimer = 0f;
            _lastTurnWasAiDialogue = false;
            if (_speaker.IsPlaying)
            {
                _speaker.Stop();
            }
            if (_isFullDuplexConnected)
            {
                SendWsControl("dismiss");
            }
            SetState(HvrVoiceServiceState.Idle, string.Empty);
        }

        /// <summary>
        /// 将本地 &lt;1ms 快捷控机操作同步写入守护进程多轮上下文记忆；
        /// 调节参数类操作（亮度/音量/瞳距/距离/采样率/锐化/度数/字号）自动开启 5 秒免唤醒连续微调窗口，
        /// 让用户紧接着直接说“再暗一点 / 再大一点 / 再来一点”即可顺滑衔接！
        /// </summary>
        public void RecordLocalActionContext(string summary, bool openFineTuneWindow = false)
        {
            if (openFineTuneWindow)
            {
                _followUpWindowDuration = FineTuneFollowUpDurationSeconds;
                _followUpGraceTimer = FineTuneFollowUpDurationSeconds;
                _lastTurnWasAiDialogue = true;
                SyncFullDuplexStateIfChanged(force: true);
            }

            if (string.IsNullOrWhiteSpace(summary))
            {
                return;
            }

            string clean = summary.Trim();
            if (_isFullDuplexConnected)
            {
                var msg = new HvrVoiceStreamRecordActionMessage
                {
                    type = "record_local_action",
                    summary = clean
                };
                EnqueueWsTextJson(JsonUtility.ToJson(msg, false));
                return;
            }

            string bodyJson = JsonUtility.ToJson(new HvrVoiceStreamRecordActionMessage { summary = clean }, false);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] body = Encoding.UTF8.GetBytes(bodyJson);
                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/assistant/record_action");
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 3000;
                    req.ContentLength = body.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                    using (var resp = (HttpWebResponse)req.GetResponse()) { }
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("record_action", $"[HvrVoiceAssistant] 同步动作上下文失败：{ex.Message}");
                }
            });
        }

        /// <summary>
        /// 动态向本地 RTX GPU Whisper 推送当前正在观看的片名/网页标题，提升人名、片名与场景词的即时识别准确率。
        /// </summary>
        public void UpdateDynamicAsrContext(string title, string keywords = "")
        {
            string cleanTitle = (title ?? string.Empty).Trim();
            string cleanKw = (keywords ?? string.Empty).Trim();
            string key = cleanTitle + "|" + cleanKw;
            if (string.Equals(key, _lastSentAsrContextKey, StringComparison.Ordinal))
            {
                return;
            }
            _lastSentAsrContextKey = key;

            var msg = new HvrVoiceStreamAsrContextMessage
            {
                type = "update_asr_context",
                title = cleanTitle,
                keywords = cleanKw
            };
            string json = JsonUtility.ToJson(msg, false);
            if (_isFullDuplexConnected)
            {
                EnqueueWsTextJson(json);
                return;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] body = Encoding.UTF8.GetBytes(json);
                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/asr_context");
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 2500;
                    req.ContentLength = body.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                    using (var resp = (HttpWebResponse)req.GetResponse()) { }
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("asr_ctx", $"[HvrVoiceAssistant] 推送动态 ASR 上下文失败：{ex.Message}");
                }
            });
        }

        /// <summary>
        /// 开关「看片实时 AI 同声翻译字幕」：由本地守护进程监听 CV10 扬声器回环音轨 -> RTX 4070S Whisper 自动语种识别 -> 极速翻译并实时回传字幕流。
        /// </summary>
        public void SetLiveSubtitlesEnabled(bool enabled, string targetLang = "zh")
        {
            _liveSubtitlesEnabled = enabled;
            OnLiveSubtitlesStateChanged?.Invoke(enabled);

            var msg = new HvrVoiceStreamLiveSubtitlesMessage
            {
                type = "set_live_subtitles",
                enabled = enabled,
                target_lang = string.IsNullOrWhiteSpace(targetLang) ? "zh" : targetLang
            };
            string json = JsonUtility.ToJson(msg, false);
            if (_isFullDuplexConnected)
            {
                EnqueueWsTextJson(json);
                return;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] body = Encoding.UTF8.GetBytes(json);
                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/live_subtitles");
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 3000;
                    req.ContentLength = body.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                    using (var resp = (HttpWebResponse)req.GetResponse()) { }
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("live_sub", $"[HvrVoiceAssistant] 切换同声字幕失败：{ex.Message}");
                }
            });
        }

        public void ClearAiConversationMemoryAsync()
        {
            _followUpGraceTimer = 0f;
            _lastTurnWasAiDialogue = false;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] body = Encoding.UTF8.GetBytes("{\"query\":\"清空记忆\",\"tts_enabled\":false}");
                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/assistant");
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 4000;
                    req.ContentLength = body.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                    using (var resp = (HttpWebResponse)req.GetResponse()) { }
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("clear_mem", $"[HvrVoiceAssistant] 清空 AI 记忆失败：{ex.Message}");
                }
            });
        }

        private void UpdateSmoothAudioDucking(float dt)
        {
            bool shouldDuck =
                State == HvrVoiceServiceState.Listening ||
                State == HvrVoiceServiceState.Transcribing ||
                State == HvrVoiceServiceState.Thinking ||
                State == HvrVoiceServiceState.Speaking ||
                _pendingPostChimeListenDelay >= 0f;

            float target = shouldDuck ? Mathf.Clamp(_duckTargetRatio, 0.05f, 0.85f) : 1.0f;
            if (Mathf.Abs(_currentDuckFactor - target) < 0.002f)
            {
                if (Mathf.Abs(_lastNotifiedBrowserDuck - target) > 0.01f)
                {
                    _lastNotifiedBrowserDuck = target;
                    OnAudioDuckingChanged?.Invoke(target);
                }
                return;
            }

            if (shouldDuck && !_capturedBaseListenerVol)
            {
                _baseAudioListenerVolume = Mathf.Clamp(AudioListener.volume, 0.1f, 1.0f);
                _capturedBaseListenerVol = true;
            }

            float speed = shouldDuck ? 12.0f : 3.6f;
            _currentDuckFactor = Mathf.MoveTowards(_currentDuckFactor, target, dt * speed);

            if (_capturedBaseListenerVol)
            {
                AudioListener.volume = _baseAudioListenerVolume * _currentDuckFactor;
                if (!shouldDuck && _currentDuckFactor >= 0.998f)
                {
                    AudioListener.volume = _baseAudioListenerVolume;
                    _capturedBaseListenerVol = false;
                }
            }

            if (Mathf.Abs(_lastNotifiedBrowserDuck - _currentDuckFactor) >= 0.04f ||
                Mathf.Abs(_currentDuckFactor - target) < 0.005f)
            {
                _lastNotifiedBrowserDuck = _currentDuckFactor;
                OnAudioDuckingChanged?.Invoke(_currentDuckFactor);
            }
        }

        private void RestoreAudioListenerImmediate()
        {
            if (_capturedBaseListenerVol)
            {
                AudioListener.volume = _baseAudioListenerVolume;
                _capturedBaseListenerVol = false;
            }
        }

        public void SetAlwaysOnWakeEnabled(bool enabled)
        {
            _alwaysOnWakeEnabled = enabled;
            _recorder.SetStandbyWakeEnabled(enabled, out string err);
            if (enabled && !string.IsNullOrEmpty(err))
            {
                OnVoiceNotice?.Invoke(err);
            }
        }

        private void StartListeningAfterWakeWord()
        {
            EnsureLocalGpuDaemonWarmAsync();
            if (!_recorder.StartRecording(out string err, includePreRoll: true, preRollSeconds: 0.16f))
            {
                SetState(HvrVoiceServiceState.Idle, err);
                OnVoiceNotice?.Invoke(err);
                return;
            }

            SetState(HvrVoiceServiceState.Listening, "已语音唤醒 · 请直接说出指令或问题...");
        }

        private void HandleWakeCandidateUtterance(byte[] wavBytes, float durationSec)
        {
            if (!_alwaysOnWakeEnabled || State != HvrVoiceServiceState.Idle || _wakeProbeInFlight)
            {
                return;
            }

            _wakeProbeInFlight = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_isDaemonReady && !CheckDaemonHealthOnce())
                    {
                        return;
                    }

                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/transcribe");
                    req.Method = "POST";
                    req.ContentType = "audio/wav";
                    req.Headers["X-Audio-Format"] = "wav";
                    req.Headers["X-Language"] = "zh";
                    req.Headers["X-Wake-Probe"] = "1";
                    req.Timeout = 4500;
                    req.ReadWriteTimeout = 4500;
                    req.ContentLength = wavBytes.Length;

                    using (Stream reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(wavBytes, 0, wavBytes.Length);
                    }

                    string jsonText;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        jsonText = sr.ReadToEnd();
                    }

                    HvrVoiceDaemonResponse parsed = JsonUtility.FromJson<HvrVoiceDaemonResponse>(jsonText);
                    if (parsed == null || !parsed.ok || parsed.empty || string.IsNullOrWhiteSpace(parsed.text))
                    {
                        return;
                    }

                    bool matchedWake = HvrVoiceIntentParser.TryMatchWakeWordUtterance(
                        parsed.text,
                        out string _,
                        out string commandAfterWake);

                    if (!matchedWake)
                    {
                        // 真·连续追问窗口：仅在 AI 对话刚结束后的 7.5 秒内放行自然多轮上下文追问与搜片
                        // （后台 SenseVoiceSmall + WASAPI AEC 仍持续过滤电影外放回声）
                        if (_followUpGraceTimer <= 0f || !_lastTurnWasAiDialogue)
                        {
                            return;
                        }

                        string cleanFollow = parsed.text.Trim();
                        if (cleanFollow.Length < 2)
                        {
                            return;
                        }

                        commandAfterWake = cleanFollow;
                    }

                    EnqueueMainThread(() =>
                    {
                        if (State != HvrVoiceServiceState.Idle)
                        {
                            return;
                        }

                        if (string.IsNullOrWhiteSpace(commandAfterWake))
                        {
                            if (_cachedTwoToneWakeChimeWav != null)
                            {
                                _speaker.PlayWavBytes(_cachedTwoToneWakeChimeWav, out string _);
                            }
                            _pendingPostChimeListenDelay = 0.18f;
                        }
                        else
                        {
                            if (_cachedOneShotAckChimeWav != null)
                            {
                                _speaker.PlayWavBytes(_cachedOneShotAckChimeWav, out string _);
                            }
                            LastTranscript = commandAfterWake;
                            OnTranscriptReady?.Invoke(commandAfterWake, parsed.latency_ms);
                        }
                    });
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("wake_probe", $"[HvrVoiceAssistant] 唤醒词探测异常：{ex.Message}");
                }
                finally
                {
                    _wakeProbeInFlight = false;
                }
            });
        }

        private void HandleRecorderCancelled(string msg)
        {
            SetState(HvrVoiceServiceState.Idle, msg);
            if (!string.IsNullOrEmpty(msg))
            {
                OnVoiceNotice?.Invoke(msg);
            }
        }

        private void HandleUtteranceFinished(byte[] wavBytes, float durationSec)
        {
            // 用户说完话瞬间在眼镜扬声器轻响一声 95ms 确认音，闭着眼也知道“已录完正在识别”！
            if (_cachedOneShotAckChimeWav != null && !_speaker.IsPlaying)
            {
                _speaker.PlayWavBytes(_cachedOneShotAckChimeWav, out string _);
            }
            SetState(HvrVoiceServiceState.Transcribing, $"已收到语音 ({durationSec:F1}s) · RTX 4070S 正在识别...");

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_isDaemonReady)
                    {
                        WaitForDaemonReady(8000);
                    }

                    var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/transcribe");
                    req.Method = "POST";
                    req.ContentType = "audio/wav";
                    req.Headers["X-Audio-Format"] = "wav";
                    req.Headers["X-Language"] = "zh";
                    req.Timeout = 10000;
                    req.ReadWriteTimeout = 10000;
                    req.ContentLength = wavBytes.Length;

                    using (Stream reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(wavBytes, 0, wavBytes.Length);
                    }

                    string jsonText;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        jsonText = sr.ReadToEnd();
                    }

                    HvrVoiceDaemonResponse parsed = JsonUtility.FromJson<HvrVoiceDaemonResponse>(jsonText);
                    EnqueueMainThread(() =>
                    {
                        if (parsed == null || !parsed.ok)
                        {
                            string fail = parsed != null && !string.IsNullOrEmpty(parsed.error)
                                ? $"语音识别失败：{parsed.error}"
                                : "本地 Whisper 语音引擎未就绪";
                            SetState(HvrVoiceServiceState.Idle, fail);
                            OnVoiceNotice?.Invoke(fail);
                            return;
                        }

                        if (!string.IsNullOrEmpty(parsed.device))
                        {
                            _daemonDeviceLabel = parsed.device.Equals("cuda", StringComparison.OrdinalIgnoreCase)
                                ? "RTX 4070S"
                                : parsed.device.ToUpperInvariant();
                        }

                        string text = (parsed.text ?? string.Empty).Trim();
                        LastTranscript = text;
                        SetState(HvrVoiceServiceState.Idle, text);

                        if (string.IsNullOrEmpty(text) || parsed.empty)
                        {
                            OnVoiceNotice?.Invoke("未识别到清晰语句，请对着眼镜下方再说一次");
                        }
                        else
                        {
                            OnTranscriptReady?.Invoke(text, parsed.latency_ms);
                        }
                    });
                }
                catch (Exception ex)
                {
                    EnqueueMainThread(() =>
                    {
                        string msg = $"本地语音引擎连接中，请稍候 3 秒再试 ({ex.Message})";
                        SetState(HvrVoiceServiceState.Idle, msg);
                        OnVoiceNotice?.Invoke(msg);
                    });
                }
            });
        }

        private void EnsureLocalGpuDaemonWarmAsync()
        {
            if (_isDaemonReady) return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (CheckDaemonHealthOnce())
                {
                    return;
                }

                if (_daemonSpawnAttempted)
                {
                    return;
                }
                _daemonSpawnAttempted = true;

                try
                {
                    string root = HvrPassthroughRuntimeBridge.ResolveWorkspaceRoot();
                    string pywExe = Path.Combine(root, "tools", ".asr-venv", "Scripts", "pythonw.exe");
                    string pyExe = File.Exists(pywExe)
                        ? pywExe
                        : Path.Combine(root, "tools", ".asr-venv", "Scripts", "python.exe");
                    string script = Path.Combine(root, "tools", "hvr-voice-daemon.py");
                    if (File.Exists(pyExe) && File.Exists(script))
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = pyExe,
                            Arguments = $"\"{script}\" --port 17890",
                            WorkingDirectory = Path.Combine(root, "tools"),
                            CreateNoWindow = true,
                            UseShellExecute = false,
                            WindowStyle = ProcessWindowStyle.Hidden
                        };
                        Process.Start(psi);
                        WaitForDaemonReady(12000);
                    }
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning($"[HvrVoiceAssistant] 自动拉起本地 Whisper+AI 守护失败：{ex.Message}");
                }
            });
        }

        private bool CheckDaemonHealthOnce()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(DaemonBaseUrl + "/health");
                req.Method = "GET";
                req.Timeout = 800;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var h = JsonUtility.FromJson<HvrVoiceDaemonResponse>(sr.ReadToEnd());
                    // 确保连接的是带 ai_provider 字段的新版守护进程
                    if (h != null && h.ok && h.ready && !string.IsNullOrEmpty(h.ai_provider))
                    {
                        _isDaemonReady = true;
                        _isAiConfigured = h.ai_configured;
                        _aiProviderLabel = h.ai_provider;
                        _aiModelLabel = h.ai_model ?? string.Empty;
                        if (!_syncedWakeFromDaemon)
                        {
                            _syncedWakeFromDaemon = true;
                            bool wantWake = h.always_on_wake_enabled;
                            if (wantWake != _alwaysOnWakeEnabled)
                            {
                                EnqueueMainThread(() => SetAlwaysOnWakeEnabled(wantWake));
                            }
                        }
                        if (!string.IsNullOrEmpty(h.device))
                        {
                            _daemonDeviceLabel = h.device.Equals("cuda", StringComparison.OrdinalIgnoreCase)
                                ? "RTX 4070S"
                                : h.device.ToUpperInvariant();
                        }
                        return true;
                    }
                }
            }
            catch
            {
                // Daemon not up yet
            }
            return false;
        }

        private void WaitForDaemonReady(int maxWaitMs)
        {
            int waited = 0;
            while (waited < maxWaitMs)
            {
                if (CheckDaemonHealthOnce()) return;
                Thread.Sleep(350);
                waited += 350;
            }
        }

        private void SetState(HvrVoiceServiceState nextState, string statusText)
        {
            State = nextState;
            OnStateChanged?.Invoke(nextState, statusText ?? string.Empty);
            if (_isFullDuplexConnected)
            {
                SyncFullDuplexStateIfChanged(force: false);
            }
        }

        private void HandleRawMicPcmChunk(byte[] pcmBytes, int byteCount)
        {
            if (!_isFullDuplexConnected || pcmBytes == null || byteCount <= 0)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _pendingAudioFrameCount, 0, 0) >= 24)
            {
                return; // 丢弃积压旧帧，保证实时低延迟绝不飘移
            }
            Interlocked.Increment(ref _pendingAudioFrameCount);
            _wsSendQueue.Enqueue(new WsOutboundFrame { IsBinary = true, Data = pcmBytes });
            _wsSendSignal.Release();
        }

        private void EnqueueWsTextJson(string json)
        {
            if (!_isFullDuplexConnected || string.IsNullOrEmpty(json))
            {
                return;
            }
            _wsSendQueue.Enqueue(new WsOutboundFrame { IsBinary = false, Data = Encoding.UTF8.GetBytes(json) });
            _wsSendSignal.Release();
        }

        private void SendWsControl(string controlType)
        {
            EnqueueWsTextJson(JsonUtility.ToJson(new HvrVoiceStreamControlMessage { type = controlType }, false));
        }

        private void SyncFullDuplexStateIfChanged(bool force)
        {
            if (!_isFullDuplexConnected) return;

            string stateStr;
            if (_speaker.IsPlaying || State == HvrVoiceServiceState.Speaking) stateStr = "speaking";
            else if (State == HvrVoiceServiceState.Listening) stateStr = "listening";
            else if (State == HvrVoiceServiceState.Transcribing) stateStr = "transcribing";
            else if (State == HvrVoiceServiceState.Thinking) stateStr = "thinking";
            else stateStr = "idle";

            var msg = new HvrVoiceStreamStateMessage
            {
                type = "state",
                state = stateStr,
                always_on_wake = _alwaysOnWakeEnabled,
                in_followup = _followUpGraceTimer > 0f && _lastTurnWasAiDialogue,
                barge_in_enabled = _voiceBargeInEnabled
            };
            string json = JsonUtility.ToJson(msg, false);
            if (!force && string.Equals(json, _lastSentWsStateJson, StringComparison.Ordinal))
            {
                return;
            }
            _lastSentWsStateJson = json;
            EnqueueWsTextJson(json);
        }

        private void StartFullDuplexWebSocketLoop()
        {
            StopFullDuplexWebSocketLoop();
            _wsCts = new CancellationTokenSource();
            CancellationToken ct = _wsCts.Token;
            Task.Run(() => RunFullDuplexWebSocketLoopAsync(ct), ct);
        }

        private void StopFullDuplexWebSocketLoop()
        {
            _isFullDuplexConnected = false;
            try
            {
                _wsCts?.Cancel();
                _wsCts?.Dispose();
            }
            catch { }
            _wsCts = null;
        }

        private async Task RunFullDuplexWebSocketLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                ClientWebSocket ws = null;
                try
                {
                    ws = new ClientWebSocket();
                    ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                    using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectCts.CancelAfter(3500);
                        await ws.ConnectAsync(new Uri(DaemonWsUrl), connectCts.Token).ConfigureAwait(false);
                    }

                    // Drain stale outbound queue on fresh connection
                    while (_wsSendQueue.TryDequeue(out _)) { }
                    Interlocked.Exchange(ref _pendingAudioFrameCount, 0);
                    _lastSentWsStateJson = string.Empty;
                    _isFullDuplexConnected = true;

                    EnqueueMainThread(() =>
                    {
                        if (_alwaysOnWakeEnabled && !_recorder.IsHardwareStreamOpen)
                        {
                            _recorder.EnsureStreamingOpen(out string _);
                        }
                        SyncFullDuplexStateIfChanged(force: true);
                        if (_liveSubtitlesEnabled)
                        {
                            SetLiveSubtitlesEnabled(true);
                        }
                    });

                    using (var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        Task sendTask = WsSendLoopAsync(ws, sessionCts.Token);
                        Task recvTask = WsReceiveLoopAsync(ws, sessionCts.Token);
                        await Task.WhenAny(sendTask, recvTask).ConfigureAwait(false);
                        sessionCts.Cancel();
                        try { await Task.WhenAll(sendTask, recvTask).ConfigureAwait(false); } catch { }
                    }
                }
                catch
                {
                    // Auto-retry quietly while daemon warms up or restarts
                }
                finally
                {
                    _isFullDuplexConnected = false;
                    try { ws?.Dispose(); } catch { }
                }

                if (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(1800, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private async Task WsSendLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await _wsSendSignal.WaitAsync(ct).ConfigureAwait(false);
                while (_wsSendQueue.TryDequeue(out WsOutboundFrame frame))
                {
                    if (frame.IsBinary)
                    {
                        Interlocked.Decrement(ref _pendingAudioFrameCount);
                    }
                    if (frame.Data == null || frame.Data.Length == 0) continue;
                    if (ws.State != WebSocketState.Open) return;

                    await ws.SendAsync(
                        new ArraySegment<byte>(frame.Data),
                        frame.IsBinary ? WebSocketMessageType.Binary : WebSocketMessageType.Text,
                        endOfMessage: true,
                        cancellationToken: ct).ConfigureAwait(false);
                }
            }
        }

        private async Task WsReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            byte[] recvBuf = new byte[65536];
            using (var ms = new MemoryStream(65536))
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(recvBuf), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            return;
                        }
                        if (result.Count > 0)
                        {
                            ms.Write(recvBuf, 0, result.Count);
                        }
                    }
                    while (!result.EndOfMessage);

                    int totalLen = (int)ms.Length;
                    if (totalLen <= 0) continue;

                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        byte[] binFrame = ms.ToArray();
                        EnqueueMainThread(() => HandleBinaryPcm2FrameOnMainThread(binFrame, binFrame.Length));
                    }
                    else if (result.MessageType == WebSocketMessageType.Text)
                    {
                        string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, totalLen);
                        HvrVoiceStreamEvent ev = null;
                        try { ev = JsonUtility.FromJson<HvrVoiceStreamEvent>(json); }
                        catch (Exception ex) { HvrRuntimeConfigStore.LogWarningRateLimited("ws_json", $"[HvrVoiceAssistant] 解析全双工事件失败：{ex.Message}"); }
                        if (ev != null && !string.IsNullOrEmpty(ev.type))
                        {
                            EnqueueMainThread(() => HandleStreamEventOnMainThread(ev));
                        }
                    }
                }
            }
        }

        private void HandleBinaryPcm2FrameOnMainThread(byte[] frame, int length)
        {
            if (!HvrVoiceStreamProtocol.TryParsePcm2BinaryFrame(
                    frame, length, out int speechId, out int sampleRate, out int pcmOffset, out int pcmCount))
            {
                return;
            }

            if (speechId != _activeStreamSpeechId)
            {
                return; // 已被用户插话打断或发起新对话，静默丢弃旧语音帧
            }

            if (!_speaker.IsStreamingSession)
            {
                _speaker.BeginStreaming(sampleRate, out string _);
            }

            if (_speaker.EnqueueStreamingPcm16(frame, pcmOffset, pcmCount, out string _))
            {
                if (State != HvrVoiceServiceState.Speaking)
                {
                    SetState(HvrVoiceServiceState.Speaking, LastAiReply);
                }
            }
        }

        private void HandleStreamEventOnMainThread(HvrVoiceStreamEvent ev)
        {
            switch (ev.type)
            {
                case "ready":
                    _isDaemonReady = true;
                    if (!string.IsNullOrEmpty(ev.device))
                    {
                        _daemonDeviceLabel = ev.device.IndexOf("cuda", StringComparison.OrdinalIgnoreCase) >= 0
                            ? "RTX 4070S"
                            : ev.device.ToUpperInvariant();
                    }
                    SyncFullDuplexStateIfChanged(force: true);
                    break;

                case "barge_in":
                    Interlocked.Increment(ref _activeAiRequestId);
                    Interlocked.Increment(ref _activeStreamSpeechId);
                    _pendingPostChimeListenDelay = -1f;
                    if (_speaker.IsPlaying)
                    {
                        _speaker.Stop();
                    }
                    SetState(HvrVoiceServiceState.Listening, "已插话打断 · 正在聆听…");
                    OnBargeInTriggered?.Invoke(ev.reason ?? "voice_vad");
                    break;

                case "wake_detected":
                    if (State == HvrVoiceServiceState.Speaking || _speaker.IsPlaying || State == HvrVoiceServiceState.Thinking)
                    {
                        Interlocked.Increment(ref _activeAiRequestId);
                        Interlocked.Increment(ref _activeStreamSpeechId);
                        _pendingPostChimeListenDelay = -1f;
                        if (_speaker.IsPlaying) _speaker.Stop();
                        SetState(HvrVoiceServiceState.Listening, "已唤醒打断 · 正在聆听…");
                        OnBargeInTriggered?.Invoke("kws");
                    }
                    else
                    {
                        if (!ev.mid_utterance && _cachedTwoToneWakeChimeWav != null)
                        {
                            _speaker.PlayWavBytes(_cachedTwoToneWakeChimeWav, out string _);
                        }
                        SetState(HvrVoiceServiceState.Listening, ev.mid_utterance ? "小艺正在听…" : "已唤醒 · 请说出指令或问题…");
                    }
                    break;

                case "speech_start":
                    if (State == HvrVoiceServiceState.Idle && ev.mode == "followup")
                    {
                        SetState(HvrVoiceServiceState.Listening, "连续追问聆听中…");
                    }
                    break;

                case "transcribing":
                    if (State == HvrVoiceServiceState.Listening || State == HvrVoiceServiceState.Idle)
                    {
                        SetState(HvrVoiceServiceState.Transcribing, "识别中…");
                    }
                    break;

                case "listen_idle":
                    if (State == HvrVoiceServiceState.Listening || State == HvrVoiceServiceState.Transcribing)
                    {
                        SetState(HvrVoiceServiceState.Idle, string.Empty);
                    }
                    break;

                case "transcript":
                    {
                        string text = (ev.text ?? string.Empty).Trim();
                        LastTranscript = text;
                        if (State == HvrVoiceServiceState.Listening || State == HvrVoiceServiceState.Transcribing)
                        {
                            SetState(HvrVoiceServiceState.Idle, text);
                        }
                        if (!string.IsNullOrEmpty(text))
                        {
                            if (_cachedOneShotAckChimeWav != null && !_speaker.IsPlaying && ev.source != "barge_in")
                            {
                                _speaker.PlayWavBytes(_cachedOneShotAckChimeWav, out string _);
                            }
                            OnTranscriptReady?.Invoke(text, ev.latency_ms);
                        }
                        break;
                    }

                case "ai_actions":
                    {
                        if (ev.request_id != _activeAiRequestId)
                        {
                            return; // 已被用户插话取消
                        }
                        var resp = new HvrAiAssistantResponse
                        {
                            ok = ev.ok,
                            needs_api_key = ev.needs_api_key,
                            reply_text = ev.reply_text ?? string.Empty,
                            provider = ev.provider ?? string.Empty,
                            model = ev.model ?? string.Empty,
                            used_vision = ev.used_vision,
                            vision_source = ev.vision_source ?? "none",
                            latency_ms = ev.latency_ms,
                            audio_ducking_ratio = ev.audio_ducking_ratio > 0.02f ? ev.audio_ducking_ratio : 0.22f,
                            error = ev.error ?? string.Empty,
                            actions = ev.actions
                        };

                        if (!resp.ok)
                        {
                            string fail = !string.IsNullOrEmpty(resp.error)
                                ? $"AI 助手请求失败：{resp.error}"
                                : "AI 助手服务未响应";
                            SetState(HvrVoiceServiceState.Idle, fail);
                            OnVoiceNotice?.Invoke(fail);
                            return;
                        }

                        _isAiConfigured = !resp.needs_api_key;
                        if (!string.IsNullOrEmpty(resp.provider)) _aiProviderLabel = resp.provider;
                        if (!string.IsNullOrEmpty(resp.model)) _aiModelLabel = resp.model;
                        if (resp.audio_ducking_ratio > 0.02f && resp.audio_ducking_ratio <= 1.0f)
                        {
                            _duckTargetRatio = resp.audio_ducking_ratio;
                        }

                        LastAiReply = resp.reply_text;
                        _lastTurnWasAiDialogue = true;
                        _followUpWindowDuration = AiFollowUpDurationSeconds;
                        _followUpGraceTimer = AiFollowUpDurationSeconds;
                        OnAiResponseReady?.Invoke(resp);
                        break;
                    }

                case "live_subtitle":
                    if (_liveSubtitlesEnabled)
                    {
                        var subEv = new HvrLiveSubtitleEvent
                        {
                            original = ev.original ?? string.Empty,
                            translated = ev.translated ?? string.Empty,
                            lang = ev.lang ?? string.Empty
                        };
                        if (!string.IsNullOrWhiteSpace(subEv.translated) || !string.IsNullOrWhiteSpace(subEv.original))
                        {
                            OnLiveSubtitleReceived?.Invoke(subEv);
                        }
                    }
                    break;

                case "live_subtitles_state":
                    if (_liveSubtitlesEnabled != ev.live_subtitles_enabled)
                    {
                        _liveSubtitlesEnabled = ev.live_subtitles_enabled;
                        OnLiveSubtitlesStateChanged?.Invoke(_liveSubtitlesEnabled);
                    }
                    break;

                case "tts_start":
                    if (ev.speech_id == _activeStreamSpeechId)
                    {
                        _speaker.BeginStreaming(ev.sample_rate > 0 ? ev.sample_rate : 24000, out string _);
                        SetState(HvrVoiceServiceState.Speaking, LastAiReply);
                    }
                    break;

                case "tts_end":
                    if (ev.speech_id == _activeStreamSpeechId)
                    {
                        if (_speaker.IsStreamingSession)
                        {
                            _speaker.EndStreamingInput();
                        }
                        else if (State == HvrVoiceServiceState.Speaking || State == HvrVoiceServiceState.Thinking)
                        {
                            SetState(HvrVoiceServiceState.Idle, LastAiReply);
                        }
                    }
                    break;

                case "notice":
                    if (!string.IsNullOrEmpty(ev.message))
                    {
                        OnVoiceNotice?.Invoke(ev.message);
                    }
                    break;
            }
        }

        private void EnqueueMainThread(Action action)
        {
            if (action == null) return;
            lock (_queueLock)
            {
                _mainThreadActions.Enqueue(action);
            }
        }
    }
}
