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
