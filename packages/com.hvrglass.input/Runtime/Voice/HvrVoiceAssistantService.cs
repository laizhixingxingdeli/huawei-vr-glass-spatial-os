using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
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

        private readonly HvrGlassesMicRecorder _recorder = new HvrGlassesMicRecorder();
        private readonly HvrGlassesSpeakerPlayer _speaker = new HvrGlassesSpeakerPlayer();
        private readonly object _queueLock = new object();
        private readonly Queue<Action> _mainThreadActions = new Queue<Action>();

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
        private const float AiFollowUpDurationSeconds = 7.5f;
        private bool _lastTurnWasAiDialogue;
        private int _activeTtsFeedbackId;
        private byte[] _cachedTwoToneWakeChimeWav;
        private byte[] _cachedOneShotAckChimeWav;

        public HvrVoiceServiceState State { get; private set; } = HvrVoiceServiceState.Idle;
        public bool AlwaysOnWakeEnabled => _alwaysOnWakeEnabled;
        public bool IsStandbyWakeListening => _recorder.IsStandbyListening;
        public bool IsInFollowUpWindow => _followUpGraceTimer > 0f;
        public float FollowUpRemainingSeconds => Mathf.Max(0f, _followUpGraceTimer);
        public float FollowUpProgress01 => Mathf.Clamp01(_followUpGraceTimer / AiFollowUpDurationSeconds);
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
        }

        private void OnDestroy()
        {
            _recorder.OnUtteranceFinished -= HandleUtteranceFinished;
            _recorder.OnWakeCandidateUtterance -= HandleWakeCandidateUtterance;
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

            _recorder.SuppressStandbyWakeCapture =
                _speaker.IsPlaying ||
                _speakerEchoCooldownTimer > 0f ||
                _pendingPostChimeListenDelay >= 0f ||
                State != HvrVoiceServiceState.Idle;

            if (State == HvrVoiceServiceState.Listening || _recorder.IsStandbyListening)
            {
                _recorder.Tick(dt);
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
                _recorder.FinishImmediately();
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
                _recorder.Cancel("已取消语音输入");
                SetState(HvrVoiceServiceState.Idle, "已取消");
            }
            else if (State == HvrVoiceServiceState.Speaking || _speaker.IsPlaying)
            {
                StopSpeaking();
            }
        }

        public void StopSpeaking()
        {
            if (_speaker.IsPlaying)
            {
                _speaker.Stop();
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

            string visualBadge = visualSource == HvrAiVisualSource.ActiveScreen
                ? " · 正在读取当前画面"
                : (visualSource == HvrAiVisualSource.PassthroughCamera ? " · 正在读取透视双摄" : string.Empty);
            SetState(HvrVoiceServiceState.Thinking, $"AI 助手正在思考{visualBadge}...");

            var reqPayload = new HvrAiAssistantRequest
            {
                query = query.Trim(),
                visual_source = visualSource == HvrAiVisualSource.ActiveScreen
                    ? "screen"
                    : (visualSource == HvrAiVisualSource.PassthroughCamera ? "passthrough" : "none"),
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
                catch
                {
                }
            });
        }

        private void HandleSpeakerPlaybackFinished()
        {
            if (_lastTurnWasAiDialogue)
            {
                _followUpGraceTimer = AiFollowUpDurationSeconds;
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
                catch { }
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
                catch
                {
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
