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
    public sealed partial class HvrVoiceAssistantService
    {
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

    }
}
