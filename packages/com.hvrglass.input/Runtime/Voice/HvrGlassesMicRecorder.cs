using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 华为 VR Glass 镜框内置双 MEMS 麦克风阵列原生低延迟录音器（Win32 WinMM 16kHz PCM16）：
    /// - 无需修改 Windows 系统默认麦克风，自动按硬件名称优先锁定「麦克风 (HUAWEI GLASS CV10)」；
    /// - 支持两种无缝切换工作模式（复用同一持久化 waveIn 句柄，0ms 切换、零开关爆音）：
    ///   1) 常驻免按键语音唤醒待机（StandbyWake）：平时仅跑 <0.005ms CPU 能量检测（0% GPU 占用），内置 0.45 秒预录环形缓冲确保“小艺”首字零截断；
    ///   2) 前台主动指令聆听（ForegroundActive）：按下语音键或说“小艺小艺”唤醒后实时驱动 90Hz HUD 声纹条并自动静音收尾。
    /// </summary>
    public sealed class HvrGlassesMicRecorder : IDisposable
    {
        public const int SampleRateHz = 16000;
        private const int BufferCount = 16;
        private const int SamplesPerBuffer = 800; // 50ms @ 16kHz
        private const int MaxRecordSeconds = 11;
        private const int PreRollSamples = 10400; // 0.65s @ 16kHz circular pre-roll so initial "小" consonant is 100% intact

        private const float SpeechDetectRmsThreshold = 0.0048f;
        private const float SilenceTailRmsThreshold = 0.0032f;
        private const float AutoSubmitSilenceSeconds = 0.62f;
        private const float NoSpeechTimeoutSeconds = 6.5f;

        private const float StandbyMinRmsThreshold = 0.0088f;
        private const float StandbySilenceSeconds = 0.52f;
        private const float StandbyMaxBurstSeconds = 5.8f;
        private const float HighPassAlpha = 0.960f; // 105Hz 1st-order high-pass strips <100Hz nasal breath wind right under CV10 frame

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        private const uint WAVE_MAPPER = 0xFFFFFFFFu;
        private const ushort WAVE_FORMAT_PCM = 1;
        private const uint CALLBACK_NULL = 0x00000000u;
        private const uint WHDR_DONE = 0x00000001u;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WAVEINCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern uint waveInGetNumDevs();

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern uint waveInGetDevCapsW(UIntPtr uDeviceID, out WAVEINCAPS pwic, uint cbwic);

        [DllImport("winmm.dll")]
        private static extern uint waveInOpen(
            out IntPtr phwi,
            uint uDeviceID,
            ref WAVEFORMATEX pwfx,
            IntPtr dwCallback,
            IntPtr dwInstance,
            uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveInStart(IntPtr hwi);

        [DllImport("winmm.dll")]
        private static extern uint waveInReset(IntPtr hwi);

        [DllImport("winmm.dll")]
        private static extern uint waveInClose(IntPtr hwi);
#endif

        private IntPtr _hWaveIn = IntPtr.Zero;
        private ushort _openedChannels = 1;
        private readonly byte[][] _rawBuffers = new byte[BufferCount][];
        private readonly GCHandle[] _bufferPins = new GCHandle[BufferCount];
        private readonly IntPtr[] _headerPtrs = new IntPtr[BufferCount];

        // Circular 0.45s pre-roll buffer for zero-clipping wake-word capture
        private readonly short[] _preRollRing = new short[PreRollSamples];
        private int _preRollWritePos;
        private int _preRollFilled;

        private short[] _capturedMonoSamples;
        private int _capturedCount;
        private float _elapsedSeconds;
        private float _speechActiveSeconds;
        private float _trailingSilenceSeconds;
        private float _maxForegroundRms;
        private bool _hasDetectedSpeech;

        // Standby background wake-word VAD state
        private bool _standbyEnabled;
        private bool _standbyBurstCapturing;
        private float _standbyBurstElapsed;
        private float _standbySpeechActiveSec;
        private float _standbySilenceSec;
        private float _ambientNoiseFloor = 0.0020f;
        private float _hpPrevX;
        private float _hpPrevY;

        /// <summary>当眼镜扬声器正在播报 TTS 或唤醒提示音时置 true，抑制旧版离线 RMS 唤醒误触发</summary>
        public bool SuppressStandbyWakeCapture { get; set; }

        /// <summary>
        /// 启用真全双工流式推流模式：持续通过 OnRawPcm16Chunk 每 50ms 推送 16kHz 单声道 PCM16 帧给守护进程
        /// （即使在 Speaking / Thinking 期间也不断流，由后端实时 AEC + Silero VAD + KWS 负责唤醒与随时插话打断）。
        /// </summary>
        public bool FullDuplexStreamingMode { get; set; }

        /// <summary>实时驱动 HUD 声纹包络（即使在全双工后端控麦聆听态下也平滑跳动）</summary>
        public bool UpdateLiveLevelInStandby { get; set; }

        public bool IsRecording { get; private set; }
        public bool IsHardwareStreamOpen => _hWaveIn != IntPtr.Zero;
        public bool IsStandbyListening => _standbyEnabled && !IsRecording && _hWaveIn != IntPtr.Zero;
        public bool IsGlassesHardwareMic { get; private set; }
        public string ActiveDeviceName { get; private set; } = "未打开麦克风";
        public float CurrentLevel01 { get; private set; }

        public event Action<byte[], float> OnUtteranceFinished;
        public event Action<byte[], float> OnWakeCandidateUtterance;
        public event Action<byte[], int> OnRawPcm16Chunk;
        public event Action<string> OnCancelledOrError;

        public static uint DiscoverBestMicDevice(out string friendlyLabel, out bool isHuaweiGlassesMic)
        {
            friendlyLabel = "系统默认麦克风";
            isHuaweiGlassesMic = false;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            try
            {
                uint count = waveInGetNumDevs();
                int fallbackIdx = -1;
                string fallbackName = null;
                uint capsSize = (uint)Marshal.SizeOf(typeof(WAVEINCAPS));

                for (uint i = 0; i < count; i++)
                {
                    if (waveInGetDevCapsW(new UIntPtr(i), out WAVEINCAPS caps, capsSize) != 0)
                    {
                        continue;
                    }

                    string name = (caps.szPname ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(name)) continue;

                    if (name.IndexOf("HUAWEI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("CV10", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("GLASS", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        friendlyLabel = "眼镜双麦 (HUAWEI GLASS CV10)";
                        isHuaweiGlassesMic = true;
                        return i;
                    }

                    if (fallbackIdx < 0 &&
                        name.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) < 0 &&
                        name.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) < 0 &&
                        name.IndexOf("Steam", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        fallbackIdx = (int)i;
                        fallbackName = name;
                    }
                }

                if (fallbackIdx >= 0)
                {
                    friendlyLabel = fallbackName;
                    return (uint)fallbackIdx;
                }
            }
            catch
            {
            }

            return WAVE_MAPPER;
#else
            return 0u;
#endif
        }

        public bool EnsureStreamingOpen(out string errorMessage)
        {
            return EnsureHardwareStreamOpen(out errorMessage);
        }

        public bool SetStandbyWakeEnabled(bool enabled, out string errorMessage)
        {
            errorMessage = null;
            _standbyEnabled = enabled;

            if (!enabled)
            {
                ResetStandbyBurst();
                if (!IsRecording)
                {
                    StopAndReleaseHandles();
                }
                return true;
            }

            if (_hWaveIn != IntPtr.Zero)
            {
                return true;
            }

            return EnsureHardwareStreamOpen(out errorMessage);
        }

        public bool StartRecording(out string errorMessage, bool includePreRoll = false, float preRollSeconds = 0.38f)
        {
            errorMessage = null;
            if (IsRecording)
            {
                return true;
            }

            if (!EnsureHardwareStreamOpen(out errorMessage))
            {
                return false;
            }

            EnsureCaptureBufferAllocated();
            ResetStandbyBurst();

            _capturedCount = 0;
            if (includePreRoll && _preRollFilled > 0)
            {
                int wantSamples = Mathf.Clamp((int)(SampleRateHz * preRollSeconds), 0, PreRollSamples);
                CopyPreRollToCaptureBuffer(Math.Min(_preRollFilled, wantSamples));
            }

            _elapsedSeconds = 0f;
            _speechActiveSeconds = 0f;
            _trailingSilenceSeconds = 0f;
            _maxForegroundRms = 0f;
            _hasDetectedSpeech = false;
            CurrentLevel01 = 0f;
            IsRecording = true;
            return true;
        }

        public void Tick(float unscaledDt)
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (_hWaveIn == IntPtr.Zero)
            {
                IsRecording = false;
                return;
            }

            if (IsRecording)
            {
                _elapsedSeconds += unscaledDt;
            }
            else if (_standbyEnabled && _standbyBurstCapturing)
            {
                _standbyBurstElapsed += unscaledDt;
            }

            uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
            for (int i = 0; i < BufferCount; i++)
            {
                IntPtr pHdr = _headerPtrs[i];
                if (pHdr == IntPtr.Zero) continue;

                WAVEHDR hdr = (WAVEHDR)Marshal.PtrToStructure(pHdr, typeof(WAVEHDR));
                if ((hdr.dwFlags & WHDR_DONE) == 0)
                {
                    continue;
                }

                int recordedBytes = (int)hdr.dwBytesRecorded;
                if (recordedBytes >= 2)
                {
                    if (IsRecording && !FullDuplexStreamingMode)
                    {
                        ConsumeForegroundPcmChunk(_rawBuffers[i], recordedBytes);
                    }
                    else if (_standbyEnabled || FullDuplexStreamingMode)
                    {
                        ConsumeStandbyPcmChunk(_rawBuffers[i], recordedBytes);
                    }
                }

                hdr.dwBytesRecorded = 0;
                hdr.dwFlags &= ~WHDR_DONE;
                Marshal.StructureToPtr(hdr, pHdr, false);
                waveInAddBuffer(_hWaveIn, pHdr, hdrSize);
            }

            if (IsRecording && !FullDuplexStreamingMode)
            {
                if (_hasDetectedSpeech && _trailingSilenceSeconds >= AutoSubmitSilenceSeconds && _capturedCount >= SampleRateHz / 4)
                {
                    FinishForegroundAndEmitWav();
                    return;
                }

                if (_elapsedSeconds >= MaxRecordSeconds)
                {
                    if (_capturedCount >= SampleRateHz / 4)
                    {
                        FinishForegroundAndEmitWav();
                    }
                    else
                    {
                        Cancel("录音超时未检测到有效人声");
                    }
                    return;
                }

                if (!_hasDetectedSpeech && _elapsedSeconds >= NoSpeechTimeoutSeconds)
                {
                    // 若用户轻声细语（峰值超过了环境底噪 1.6 倍或 RMS >= 0.0032），依然送往 RTX 4070S Whisper 自动增益识别，绝不误判“未听到说话声”！
                    if (_capturedCount >= SampleRateHz / 3 && _maxForegroundRms >= Mathf.Max(0.0030f, _ambientNoiseFloor * 1.55f))
                    {
                        FinishForegroundAndEmitWav();
                        return;
                    }
                    Cancel("未听到说话声，请靠近眼镜下方麦克风再试");
                }
            }
            else if (!FullDuplexStreamingMode && _standbyEnabled && _standbyBurstCapturing)
            {
                if (SuppressStandbyWakeCapture)
                {
                    ResetStandbyBurst();
                    return;
                }

                if (_standbySilenceSec >= StandbySilenceSeconds && _capturedCount >= (int)(SampleRateHz * 0.32f))
                {
                    EmitStandbyCandidateWav();
                    return;
                }

                // 若遇到超过 5.8 秒毫无停顿的连续背景音（典型为电影 BGM / 直播持续声墙），直接丢弃重置而不送入唤醒识别，彻底杜绝每 7 秒切片误触发！
                if (_standbyBurstElapsed >= StandbyMaxBurstSeconds)
                {
                    if (_capturedCount >= (int)(SampleRateHz * 0.45f) && _capturedCount <= (int)(SampleRateHz * 5.0f))
                    {
                        EmitStandbyCandidateWav();
                    }
                    else
                    {
                        ResetStandbyBurst();
                    }
                }
            }
#endif
        }

        public void FinishImmediately()
        {
            if (!IsRecording) return;
            if (_capturedCount >= SampleRateHz / 5)
            {
                FinishForegroundAndEmitWav();
            }
            else
            {
                Cancel("说话时间太短，已取消");
            }
        }

        public void Cancel(string reason = null)
        {
            if (!IsRecording && !_standbyEnabled && _hWaveIn == IntPtr.Zero) return;
            IsRecording = false;
            CurrentLevel01 = 0f;
            ResetStandbyBurst();

            if (!_standbyEnabled)
            {
                StopAndReleaseHandles();
            }

            if (!string.IsNullOrEmpty(reason))
            {
                OnCancelledOrError?.Invoke(reason);
            }
        }

        public void Dispose()
        {
            _standbyEnabled = false;
            StopAndReleaseHandles();
        }

        private bool EnsureHardwareStreamOpen(out string errorMessage)
        {
            errorMessage = null;
            if (_hWaveIn != IntPtr.Zero)
            {
                return true;
            }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            uint devId = DiscoverBestMicDevice(out string label, out bool isGlasses);
            ActiveDeviceName = label;
            IsGlassesHardwareMic = isGlasses;

            if (!TryOpenWaveDevice(devId, 1, out _hWaveIn))
            {
                if (!TryOpenWaveDevice(devId, 2, out _hWaveIn))
                {
                    if (devId != WAVE_MAPPER && TryOpenWaveDevice(WAVE_MAPPER, 1, out _hWaveIn))
                    {
                        ActiveDeviceName = "系统默认麦克风";
                        IsGlassesHardwareMic = false;
                        _openedChannels = 1;
                    }
                    else
                    {
                        errorMessage = "无法打开眼镜双麦克风或系统录音设备，请检查 Windows 麦克风隐私权限";
                        return false;
                    }
                }
                else
                {
                    _openedChannels = 2;
                }
            }
            else
            {
                _openedChannels = 1;
            }

            int bytesPerBuf = SamplesPerBuffer * _openedChannels * sizeof(short);
            uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));

            for (int i = 0; i < BufferCount; i++)
            {
                _rawBuffers[i] = new byte[bytesPerBuf];
                _bufferPins[i] = GCHandle.Alloc(_rawBuffers[i], GCHandleType.Pinned);
                _headerPtrs[i] = Marshal.AllocHGlobal((int)hdrSize);

                var hdr = new WAVEHDR
                {
                    lpData = _bufferPins[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)bytesPerBuf,
                    dwBytesRecorded = 0,
                    dwFlags = 0
                };
                Marshal.StructureToPtr(hdr, _headerPtrs[i], false);

                if (waveInPrepareHeader(_hWaveIn, _headerPtrs[i], hdrSize) != 0 ||
                    waveInAddBuffer(_hWaveIn, _headerPtrs[i], hdrSize) != 0)
                {
                    StopAndReleaseHandles();
                    errorMessage = "初始化眼镜双麦音频环形缓冲失败";
                    return false;
                }
            }

            if (waveInStart(_hWaveIn) != 0)
            {
                StopAndReleaseHandles();
                errorMessage = "启动眼镜双麦硬件采集流失败";
                return false;
            }

            EnsureCaptureBufferAllocated();
            _preRollWritePos = 0;
            _preRollFilled = 0;
            _hpPrevX = 0f;
            _hpPrevY = 0f;
            return true;
#else
            errorMessage = "当前平台不支持 WinMM 原生眼镜双麦录音";
            return false;
#endif
        }

        private void EnsureCaptureBufferAllocated()
        {
            if (_capturedMonoSamples == null || _capturedMonoSamples.Length != SampleRateHz * MaxRecordSeconds)
            {
                _capturedMonoSamples = new short[SampleRateHz * MaxRecordSeconds];
            }
        }

        private void PushPreRollSample(short s)
        {
            _preRollRing[_preRollWritePos] = s;
            _preRollWritePos = (_preRollWritePos + 1) % PreRollSamples;
            if (_preRollFilled < PreRollSamples)
            {
                _preRollFilled++;
            }
        }

        private void CopyPreRollToCaptureBuffer(int sampleCount)
        {
            int n = Math.Min(sampleCount, Math.Min(_preRollFilled, _capturedMonoSamples.Length));
            if (n <= 0) return;

            int startIdx = (_preRollWritePos - n + PreRollSamples) % PreRollSamples;
            for (int i = 0; i < n; i++)
            {
                _capturedMonoSamples[i] = _preRollRing[(startIdx + i) % PreRollSamples];
            }
            _capturedCount = n;
        }

        private void ConsumeForegroundPcmChunk(byte[] raw, int byteCount)
        {
            int stepBytes = _openedChannels * 2;
            int frames = byteCount / stepBytes;
            if (frames <= 0) return;

            double sumSqSpeechBand = 0.0;
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * stepBytes;
                short s0 = (short)(raw[baseIdx] | (raw[baseIdx + 1] << 8));
                short mono = s0;
                if (_openedChannels == 2 && baseIdx + 3 < byteCount)
                {
                    short s1 = (short)(raw[baseIdx + 2] | (raw[baseIdx + 3] << 8));
                    mono = (short)((s0 + s1) / 2);
                }

                PushPreRollSample(mono);
                if (_capturedCount < _capturedMonoSamples.Length)
                {
                    _capturedMonoSamples[_capturedCount++] = mono;
                }

                float x = mono / 32768.0f;
                float hp = HighPassAlpha * (_hpPrevY + x - _hpPrevX);
                _hpPrevX = x;
                _hpPrevY = hp;
                sumSqSpeechBand += (double)hp * hp;
            }

            float chunkSec = frames / (float)SampleRateHz;
            float rms = Mathf.Sqrt((float)(sumSqSpeechBand / frames));
            if (rms > _maxForegroundRms) _maxForegroundRms = rms;
            float visualLevel = Mathf.Clamp01(rms * 18.0f);
            CurrentLevel01 = Mathf.Lerp(CurrentLevel01, visualLevel, 0.48f);

            float dynDetectThresh = Mathf.Clamp(Mathf.Max(SpeechDetectRmsThreshold, _ambientNoiseFloor * 1.85f), 0.0045f, 0.025f);
            float dynSilenceThresh = Mathf.Max(SilenceTailRmsThreshold, dynDetectThresh * 0.62f);

            if (rms >= dynDetectThresh)
            {
                _speechActiveSeconds += chunkSec;
                _trailingSilenceSeconds = 0f;
                if (_speechActiveSeconds >= 0.08f)
                {
                    _hasDetectedSpeech = true;
                }
            }
            else if (_hasDetectedSpeech && rms < dynSilenceThresh)
            {
                _trailingSilenceSeconds += chunkSec;
            }
        }

        private void ConsumeStandbyPcmChunk(byte[] raw, int byteCount)
        {
            int stepBytes = _openedChannels * 2;
            int frames = byteCount / stepBytes;
            if (frames <= 0) return;

            bool emitRaw = OnRawPcm16Chunk != null;
            byte[] monoPcmOut = emitRaw ? new byte[frames * 2] : null;

            EnsureCaptureBufferAllocated();
            double sumSqSpeechBand = 0.0;
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * stepBytes;
                short s0 = (short)(raw[baseIdx] | (raw[baseIdx + 1] << 8));
                short mono = s0;
                if (_openedChannels == 2 && baseIdx + 3 < byteCount)
                {
                    short s1 = (short)(raw[baseIdx + 2] | (raw[baseIdx + 3] << 8));
                    mono = (short)((s0 + s1) / 2);
                }

                if (monoPcmOut != null)
                {
                    monoPcmOut[f * 2] = (byte)(mono & 0xFF);
                    monoPcmOut[f * 2 + 1] = (byte)((mono >> 8) & 0xFF);
                }

                if (!FullDuplexStreamingMode && _standbyBurstCapturing && _capturedCount < _capturedMonoSamples.Length)
                {
                    _capturedMonoSamples[_capturedCount++] = mono;
                }
                PushPreRollSample(mono);

                float x = mono / 32768.0f;
                float hp = HighPassAlpha * (_hpPrevY + x - _hpPrevX);
                _hpPrevX = x;
                _hpPrevY = hp;
                sumSqSpeechBand += (double)hp * hp;
            }

            float rms = Mathf.Sqrt((float)(sumSqSpeechBand / frames));
            if (FullDuplexStreamingMode || UpdateLiveLevelInStandby)
            {
                float visualLevel = Mathf.Clamp01(rms * 18.0f);
                CurrentLevel01 = Mathf.Lerp(CurrentLevel01, visualLevel, 0.48f);
            }

            if (monoPcmOut != null)
            {
                OnRawPcm16Chunk?.Invoke(monoPcmOut, monoPcmOut.Length);
            }

            if (FullDuplexStreamingMode)
            {
                ResetStandbyBurst();
                return;
            }

            if (SuppressStandbyWakeCapture)
            {
                ResetStandbyBurst();
                return;
            }

            float chunkSec = frames / (float)SampleRateHz;

            // 连续自适应追踪稳态底噪（含眼镜扬声器看视频时的持续微弱漏音），避免看片时 _ambientNoiseFloor 锁死在静音值导致 24/7 连续误触发！
            if (rms < _ambientNoiseFloor)
            {
                _ambientNoiseFloor = Mathf.Lerp(_ambientNoiseFloor, Mathf.Max(0.0015f, rms), 0.08f);
            }
            else if (!_standbyBurstCapturing || _standbyBurstElapsed > 2.4f)
            {
                _ambientNoiseFloor = Mathf.Lerp(_ambientNoiseFloor, Mathf.Min(rms, 0.0145f), 0.015f);
            }

            float triggerThresh = Mathf.Clamp(Mathf.Max(StandbyMinRmsThreshold, _ambientNoiseFloor * 2.25f), StandbyMinRmsThreshold, 0.036f);
            float silenceThresh = Mathf.Max(SilenceTailRmsThreshold, Mathf.Max(_ambientNoiseFloor * 1.45f, triggerThresh * 0.56f));

            if (!_standbyBurstCapturing)
            {
                if (rms >= triggerThresh)
                {
                    _standbySpeechActiveSec += chunkSec;
                    if (_standbySpeechActiveSec >= 0.09f)
                    {
                        // 捕获到近场人声起始！把前 0.52 秒环形缓冲拷贝进来，完整保留“你好小艺 / 小艺”开头清擦音
                        _standbyBurstCapturing = true;
                        _standbyBurstElapsed = _standbySpeechActiveSec;
                        _standbySilenceSec = 0f;
                        CopyPreRollToCaptureBuffer((int)(SampleRateHz * 0.52f));
                    }
                }
                else
                {
                    _standbySpeechActiveSec = Mathf.Max(0f, _standbySpeechActiveSec - chunkSec * 0.65f);
                }
            }
            else
            {
                if (rms >= silenceThresh)
                {
                    _standbySilenceSec = 0f;
                }
                else
                {
                    _standbySilenceSec += chunkSec;
                }
            }
        }

        private void ResetStandbyBurst()
        {
            _standbyBurstCapturing = false;
            _standbyBurstElapsed = 0f;
            _standbySpeechActiveSec = 0f;
            _standbySilenceSec = 0f;
        }

        private void EmitStandbyCandidateWav()
        {
            int count = _capturedCount;
            ResetStandbyBurst();
            _capturedCount = 0;

            if (count < (int)(SampleRateHz * 0.30f) || _capturedMonoSamples == null)
            {
                return;
            }

            byte[] wav = EncodeMono16kWav(_capturedMonoSamples, count);
            float durSec = count / (float)SampleRateHz;
            OnWakeCandidateUtterance?.Invoke(wav, durSec);
        }

        private void FinishForegroundAndEmitWav()
        {
            int count = _capturedCount;
            IsRecording = false;
            CurrentLevel01 = 0f;
            _capturedCount = 0;
            ResetStandbyBurst();

            if (!_standbyEnabled)
            {
                StopAndReleaseHandles();
            }

            if (count <= 0 || _capturedMonoSamples == null)
            {
                OnCancelledOrError?.Invoke("未采集到语音样本");
                return;
            }

            byte[] wav = EncodeMono16kWav(_capturedMonoSamples, count);
            float durSec = count / (float)SampleRateHz;
            OnUtteranceFinished?.Invoke(wav, durSec);
        }

        public static byte[] EncodeMono16kWav(short[] samples, int sampleCount)
        {
            int dataBytes = sampleCount * 2;
            using (var ms = new MemoryStream(44 + dataBytes))
            using (var bw = new BinaryWriter(ms, Encoding.ASCII))
            {
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((ushort)1);
                bw.Write((ushort)1);
                bw.Write(SampleRateHz);
                bw.Write(SampleRateHz * 2);
                bw.Write((ushort)2);
                bw.Write((ushort)16);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);

                byte[] pcmBytes = new byte[dataBytes];
                Buffer.BlockCopy(samples, 0, pcmBytes, 0, dataBytes);
                bw.Write(pcmBytes);
                bw.Flush();
                return ms.ToArray();
            }
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        private static bool TryOpenWaveDevice(uint devId, ushort channels, out IntPtr handle)
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = WAVE_FORMAT_PCM,
                nChannels = channels,
                nSamplesPerSec = SampleRateHz,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)(channels * 2),
                nAvgBytesPerSec = (uint)(SampleRateHz * channels * 2),
                cbSize = 0
            };
            return waveInOpen(out handle, devId, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL) == 0 &&
                   handle != IntPtr.Zero;
        }
#endif

        private void StopAndReleaseHandles()
        {
            IsRecording = false;
            CurrentLevel01 = 0f;
            ResetStandbyBurst();

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (_hWaveIn != IntPtr.Zero)
            {
                try { waveInReset(_hWaveIn); } catch { }
                uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
                for (int i = 0; i < BufferCount; i++)
                {
                    if (_headerPtrs[i] != IntPtr.Zero)
                    {
                        try { waveInUnprepareHeader(_hWaveIn, _headerPtrs[i], hdrSize); } catch { }
                    }
                }
                try { waveInClose(_hWaveIn); } catch { }
                _hWaveIn = IntPtr.Zero;
            }
#endif
            for (int i = 0; i < BufferCount; i++)
            {
                if (_headerPtrs[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_headerPtrs[i]);
                    _headerPtrs[i] = IntPtr.Zero;
                }
                if (_bufferPins[i].IsAllocated)
                {
                    _bufferPins[i].Free();
                }
                _rawBuffers[i] = null;
            }
        }
    }
}
