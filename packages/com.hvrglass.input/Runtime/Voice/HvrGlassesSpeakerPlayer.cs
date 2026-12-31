using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 华为 VR Glass 镜腿双定向扬声器原生低延迟语音播报器（Win32 WinMM waveOut）：
    /// - 无需手动切换 Windows 默认播放设备，自动按硬件名称优先锁定「扬声器 (HUAWEI GLASS CV10)」；
    /// - 采用 CALLBACK_NULL + GCHandle 固定内存主线程轮询，零非托管回调崩溃风险；
    /// - 实时输出 90Hz 语音朗读声纹包络（CurrentLevel01）并支持 <2ms 瞬时语音打断（Barge-In）。
    /// </summary>
    public sealed class HvrGlassesSpeakerPlayer : IDisposable
    {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        private const uint WAVE_MAPPER = 0xFFFFFFFFu;
        private const ushort WAVE_FORMAT_PCM = 1;
        private const uint CALLBACK_NULL = 0x00000000u;
        private const uint WHDR_DONE = 0x00000001u;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WAVEOUTCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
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
        private static extern uint waveOutGetNumDevs();

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern uint waveOutGetDevCapsW(UIntPtr uDeviceID, out WAVEOUTCAPS pwoc, uint cbwoc);

        [DllImport("winmm.dll")]
        private static extern uint waveOutOpen(
            out IntPtr phwo,
            uint uDeviceID,
            ref WAVEFORMATEX pwfx,
            IntPtr dwCallback,
            IntPtr dwInstance,
            uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveOutReset(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern uint waveOutClose(IntPtr hwo);
#endif

        private sealed class QueuedStreamBuffer
        {
            public IntPtr HeaderPtr;
            public GCHandle PcmPin;
            public short[] MonoSamples;
            public float DurationSeconds;
        }

        private IntPtr _hWaveOut = IntPtr.Zero;
        private IntPtr _headerPtr = IntPtr.Zero;
        private GCHandle _pcmPin;
        private short[] _monoEnvelopeSamples;
        private int _sampleRate = 24000;
        private float _durationSeconds;
        private float _elapsedSeconds;

        private readonly Queue<QueuedStreamBuffer> _streamQueue = new Queue<QueuedStreamBuffer>();
        private bool _isStreamingSession;
        private bool _streamInputEnded;
        private float _currentStreamChunkElapsed;

        public bool IsPlaying { get; private set; }
        public bool IsStreamingSession => _isStreamingSession;
        public int QueuedStreamBufferCount => _streamQueue.Count;
        public bool IsGlassesHardwareSpeaker { get; private set; }
        public string ActiveSpeakerName { get; private set; } = "系统默认扬声器";
        public float CurrentLevel01 { get; private set; }

        public event Action OnPlaybackFinished;

        /// <summary>
        /// 纯内存实时合成清脆柔和的双音空间唤醒提示音（D5 587.3Hz -> A5 880.0Hz，24kHz PCM16 WAV，<0.2ms 零文件依赖）：
        /// 用户喊“小艺小艺 / 你好小艺”后立刻在眼镜双扬声器听到温润的“叮咚~”响应音。
        /// </summary>
        public static byte[] GenerateWakeChimeWav(bool twoToneReady = true)
        {
            const int rate = 24000;
            float totalSec = twoToneReady ? 0.21f : 0.095f;
            int count = Mathf.RoundToInt(rate * totalSec);
            var samples = new short[count];

            int split = twoToneReady ? Mathf.RoundToInt(rate * 0.09f) : count;
            for (int i = 0; i < count; i++)
            {
                float t = i / (float)rate;
                bool secondNote = twoToneReady && i >= split;
                float localT = secondNote ? (i - split) / (float)rate : t;
                float freq = secondNote ? 880.0f : (twoToneReady ? 587.33f : 783.99f);

                float attack = Mathf.Clamp01(localT / 0.008f);
                float decay = Mathf.Exp(-localT * (secondNote ? 18.0f : 24.0f));
                float env = attack * decay * 0.26f;

                float wave = Mathf.Sin(2f * Mathf.PI * freq * localT) +
                             0.22f * Mathf.Sin(2f * Mathf.PI * (freq * 2f) * localT);
                samples[i] = (short)Mathf.Clamp(Mathf.RoundToInt(wave * env * 32767f), -32760, 32760);
            }

            int dataBytes = count * 2;
            byte[] wav = new byte[44 + dataBytes];
            Encoding.ASCII.GetBytes("RIFF", 0, 4, wav, 0);
            Buffer.BlockCopy(BitConverter.GetBytes(36 + dataBytes), 0, wav, 4, 4);
            Encoding.ASCII.GetBytes("WAVEfmt ", 0, 8, wav, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(16), 0, wav, 16, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)1), 0, wav, 20, 2);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)1), 0, wav, 22, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(rate), 0, wav, 24, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(rate * 2), 0, wav, 28, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)2), 0, wav, 32, 2);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)16), 0, wav, 34, 2);
            Encoding.ASCII.GetBytes("data", 0, 4, wav, 36);
            Buffer.BlockCopy(BitConverter.GetBytes(dataBytes), 0, wav, 40, 4);
            Buffer.BlockCopy(samples, 0, wav, 44, dataBytes);
            return wav;
        }

        public static uint DiscoverBestSpeakerDevice(out string friendlyLabel, out bool isHuaweiGlassesSpeaker)
        {
            friendlyLabel = "系统默认扬声器";
            isHuaweiGlassesSpeaker = false;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            try
            {
                uint count = waveOutGetNumDevs();
                uint capsSize = (uint)Marshal.SizeOf(typeof(WAVEOUTCAPS));

                for (uint i = 0; i < count; i++)
                {
                    if (waveOutGetDevCapsW(new UIntPtr(i), out WAVEOUTCAPS caps, capsSize) != 0)
                    {
                        continue;
                    }

                    string name = (caps.szPname ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(name)) continue;

                    if (name.IndexOf("HUAWEI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("CV10", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("GLASS", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        friendlyLabel = "眼镜双扬声器 (HUAWEI GLASS CV10)";
                        isHuaweiGlassesSpeaker = true;
                        return i;
                    }
                }
            }
            catch
            {
                // Fall back to WAVE_MAPPER
            }
            return WAVE_MAPPER;
#else
            return 0u;
#endif
        }

        public static bool TryParsePcm16Wav(
            byte[] wavBytes,
            out byte[] pcmPayload,
            out short[] monoSamples,
            out ushort channels,
            out int sampleRate)
        {
            pcmPayload = null;
            monoSamples = null;
            channels = 1;
            sampleRate = 24000;

            if (wavBytes == null || wavBytes.Length < 44)
            {
                return false;
            }

            if (Encoding.ASCII.GetString(wavBytes, 0, 4) != "RIFF" ||
                Encoding.ASCII.GetString(wavBytes, 8, 4) != "WAVE")
            {
                return false;
            }

            int pos = 12;
            ushort audioFormat = 0;
            ushort bitsPerSample = 16;
            int dataOffset = -1;
            int dataSize = 0;

            while (pos + 8 <= wavBytes.Length)
            {
                string chunkId = Encoding.ASCII.GetString(wavBytes, pos, 4);
                int chunkSize = BitConverter.ToInt32(wavBytes, pos + 4);
                pos += 8;
                if (chunkSize < 0 || pos > wavBytes.Length) break;

                if (chunkId == "fmt " && chunkSize >= 16 && pos + 16 <= wavBytes.Length)
                {
                    audioFormat = BitConverter.ToUInt16(wavBytes, pos);
                    channels = Math.Max((ushort)1, BitConverter.ToUInt16(wavBytes, pos + 2));
                    sampleRate = Math.Max(8000, BitConverter.ToInt32(wavBytes, pos + 4));
                    bitsPerSample = BitConverter.ToUInt16(wavBytes, pos + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = pos;
                    dataSize = Math.Min(chunkSize, wavBytes.Length - pos);
                    break;
                }

                pos += chunkSize + (chunkSize & 1);
            }

            if (audioFormat != 1 || bitsPerSample != 16 || dataOffset < 0 || dataSize <= 4)
            {
                return false;
            }

            pcmPayload = new byte[dataSize];
            Buffer.BlockCopy(wavBytes, dataOffset, pcmPayload, 0, dataSize);

            int frameBytes = channels * 2;
            int frameCount = dataSize / frameBytes;
            monoSamples = new short[frameCount];
            for (int f = 0; f < frameCount; f++)
            {
                int b = f * frameBytes;
                short s0 = (short)(pcmPayload[b] | (pcmPayload[b + 1] << 8));
                if (channels >= 2 && b + 3 < dataSize)
                {
                    short s1 = (short)(pcmPayload[b + 2] | (pcmPayload[b + 3] << 8));
                    monoSamples[f] = (short)((s0 + s1) / 2);
                }
                else
                {
                    monoSamples[f] = s0;
                }
            }

            return frameCount > 0;
        }

        /// <summary>
        /// 将 16-bit 小端单声道 PCM 字节切片解码为 short[]，供 90Hz HUD 实时声纹包络与单元测试复用。
        /// </summary>
        public static short[] DecodeMonoPcm16Samples(byte[] pcmBytes, int offset, int count)
        {
            if (pcmBytes == null || offset < 0 || count < 2 || offset + count > pcmBytes.Length)
            {
                return Array.Empty<short>();
            }
            int sampleCount = count / 2;
            var samples = new short[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                int b = offset + i * 2;
                samples[i] = (short)(pcmBytes[b] | (pcmBytes[b + 1] << 8));
            }
            return samples;
        }

        /// <summary>
        /// 开启低延迟流式语音播放会话（打开眼镜双扬声器一次，后续每个分句通过 EnqueueStreamingPcm16 无缝衔接零爆音播报）。
        /// </summary>
        public bool BeginStreaming(int sampleRate, out string errorMessage)
        {
            errorMessage = null;
            StopInternal(false);

            int safeRate = Math.Max(8000, sampleRate > 0 ? sampleRate : 24000);
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (!OpenWaveOutHandle(1, safeRate, out errorMessage))
            {
                return false;
            }

            _sampleRate = safeRate;
            _isStreamingSession = true;
            _streamInputEnded = false;
            _currentStreamChunkElapsed = 0f;
            CurrentLevel01 = 0.12f;
            IsPlaying = true;
            return true;
#else
            errorMessage = "当前平台不支持 WinMM 眼镜扬声器流式直出";
            return false;
#endif
        }

        /// <summary>
        /// 向已打开的流式会话压入一段 16-bit 单声道 PCM 语音块（WinMM 驱动内部多缓冲无间隙排队播放）。
        /// </summary>
        public bool EnqueueStreamingPcm16(byte[] pcmBytes, int offset, int count, out string errorMessage)
        {
            errorMessage = null;
            if (pcmBytes == null || offset < 0 || count < 2 || offset + count > pcmBytes.Length)
            {
                errorMessage = "空或非法的流式 PCM 音频块";
                return false;
            }

            int alignedCount = (count / 2) * 2;
            if (alignedCount <= 0)
            {
                errorMessage = "音频块长度不足 2 字节";
                return false;
            }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (!_isStreamingSession || _hWaveOut == IntPtr.Zero)
            {
                if (!BeginStreaming(_sampleRate > 0 ? _sampleRate : 24000, out errorMessage))
                {
                    return false;
                }
            }

            byte[] owned = new byte[alignedCount];
            Buffer.BlockCopy(pcmBytes, offset, owned, 0, alignedCount);
            short[] mono = DecodeMonoPcm16Samples(owned, 0, alignedCount);

            GCHandle pin = GCHandle.Alloc(owned, GCHandleType.Pinned);
            uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
            IntPtr hdrPtr = Marshal.AllocHGlobal((int)hdrSize);

            var hdr = new WAVEHDR
            {
                lpData = pin.AddrOfPinnedObject(),
                dwBufferLength = (uint)alignedCount,
                dwFlags = 0
            };
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            if (waveOutPrepareHeader(_hWaveOut, hdrPtr, hdrSize) != 0 ||
                waveOutWrite(_hWaveOut, hdrPtr, hdrSize) != 0)
            {
                try { waveOutUnprepareHeader(_hWaveOut, hdrPtr, hdrSize); } catch { }
                Marshal.FreeHGlobal(hdrPtr);
                pin.Free();
                errorMessage = "提交流式语音块到眼镜扬声器失败";
                return false;
            }

            _streamQueue.Enqueue(new QueuedStreamBuffer
            {
                HeaderPtr = hdrPtr,
                PcmPin = pin,
                MonoSamples = mono,
                DurationSeconds = mono.Length / (float)Math.Max(8000, _sampleRate)
            });
            IsPlaying = true;
            return true;
#else
            errorMessage = "当前平台不支持 WinMM 流式直出";
            return false;
#endif
        }

        /// <summary>
        /// 通知流式会话不再有新分句进入，等队列内所有已提交语音播完后自动触发 OnPlaybackFinished。
        /// </summary>
        public void EndStreamingInput()
        {
            if (!_isStreamingSession) return;
            _streamInputEnded = true;
            if (_streamQueue.Count == 0)
            {
                StopInternal(true);
            }
        }

        private bool OpenWaveOutHandle(ushort channels, int rate, out string errorMessage)
        {
            errorMessage = null;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            uint devId = DiscoverBestSpeakerDevice(out string speakerLabel, out bool isGlasses);
            ActiveSpeakerName = speakerLabel;
            IsGlassesHardwareSpeaker = isGlasses;

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = WAVE_FORMAT_PCM,
                nChannels = channels,
                nSamplesPerSec = (uint)rate,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)(channels * 2),
                nAvgBytesPerSec = (uint)(rate * channels * 2),
                cbSize = 0
            };

            if (waveOutOpen(out _hWaveOut, devId, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL) != 0 ||
                _hWaveOut == IntPtr.Zero)
            {
                if (devId != WAVE_MAPPER &&
                    waveOutOpen(out _hWaveOut, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL) == 0 &&
                    _hWaveOut != IntPtr.Zero)
                {
                    ActiveSpeakerName = "系统默认扬声器";
                    IsGlassesHardwareSpeaker = false;
                }
                else
                {
                    errorMessage = "无法打开眼镜扬声器或系统音频输出设备";
                    return false;
                }
            }
            return true;
#else
            errorMessage = "当前平台不支持 WinMM 眼镜扬声器直出";
            return false;
#endif
        }

        public bool PlayWavBytes(byte[] wavBytes, out string errorMessage)
        {
            errorMessage = null;
            StopInternal(false);

            if (!TryParsePcm16Wav(wavBytes, out byte[] pcmBytes, out short[] mono, out ushort channels, out int rate))
            {
                errorMessage = "TTS WAV 音频格式解析失败";
                return false;
            }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (!OpenWaveOutHandle(channels, rate, out errorMessage))
            {
                return false;
            }

            _pcmPin = GCHandle.Alloc(pcmBytes, GCHandleType.Pinned);
            uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
            _headerPtr = Marshal.AllocHGlobal((int)hdrSize);

            var hdr = new WAVEHDR
            {
                lpData = _pcmPin.AddrOfPinnedObject(),
                dwBufferLength = (uint)pcmBytes.Length,
                dwFlags = 0
            };
            Marshal.StructureToPtr(hdr, _headerPtr, false);

            if (waveOutPrepareHeader(_hWaveOut, _headerPtr, hdrSize) != 0 ||
                waveOutWrite(_hWaveOut, _headerPtr, hdrSize) != 0)
            {
                StopInternal(false);
                errorMessage = "推送 TTS 语音流至眼镜扬声器失败";
                return false;
            }

            _monoEnvelopeSamples = mono;
            _sampleRate = rate;
            _durationSeconds = mono.Length / (float)rate;
            _elapsedSeconds = 0f;
            CurrentLevel01 = 0.25f;
            IsPlaying = true;
            return true;
#else
            errorMessage = "当前平台不支持 WinMM 眼镜扬声器直出";
            return false;
#endif
        }

        public void Tick(float unscaledDt)
        {
            if (!IsPlaying) return;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (_isStreamingSession)
            {
                if (_hWaveOut == IntPtr.Zero)
                {
                    StopInternal(true);
                    return;
                }

                uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
                while (_streamQueue.Count > 0)
                {
                    QueuedStreamBuffer head = _streamQueue.Peek();
                    WAVEHDR shdr = (WAVEHDR)Marshal.PtrToStructure(head.HeaderPtr, typeof(WAVEHDR));
                    bool done = (shdr.dwFlags & WHDR_DONE) != 0 || _currentStreamChunkElapsed > head.DurationSeconds + 1.5f;
                    if (!done)
                    {
                        break;
                    }

                    _streamQueue.Dequeue();
                    try { waveOutUnprepareHeader(_hWaveOut, head.HeaderPtr, hdrSize); } catch { }
                    Marshal.FreeHGlobal(head.HeaderPtr);
                    if (head.PcmPin.IsAllocated) head.PcmPin.Free();
                    _currentStreamChunkElapsed = 0f;
                }

                if (_streamQueue.Count > 0)
                {
                    _currentStreamChunkElapsed += unscaledDt;
                    QueuedStreamBuffer active = _streamQueue.Peek();
                    UpdateEnvelopeFromSamples(active.MonoSamples, _currentStreamChunkElapsed);
                }
                else
                {
                    CurrentLevel01 = Mathf.Lerp(CurrentLevel01, 0f, 0.35f);
                    if (_streamInputEnded)
                    {
                        StopInternal(true);
                    }
                }
                return;
            }

            if (_hWaveOut == IntPtr.Zero || _headerPtr == IntPtr.Zero)
            {
                StopInternal(true);
                return;
            }

            _elapsedSeconds += unscaledDt;
            WAVEHDR hdr = (WAVEHDR)Marshal.PtrToStructure(_headerPtr, typeof(WAVEHDR));
            if ((hdr.dwFlags & WHDR_DONE) != 0 || _elapsedSeconds > _durationSeconds + 0.35f)
            {
                StopInternal(true);
                return;
            }

            UpdateEnvelopeFromSamples(_monoEnvelopeSamples, _elapsedSeconds);
#endif
        }

        private void UpdateEnvelopeFromSamples(short[] samples, float elapsedSec)
        {
            if (samples == null || samples.Length == 0) return;
            int centerIdx = Mathf.Clamp(Mathf.RoundToInt(elapsedSec * _sampleRate), 0, samples.Length - 1);
            int window = Math.Min(600, samples.Length - centerIdx);
            if (window <= 0) return;

            double sumSq = 0.0;
            for (int i = 0; i < window; i++)
            {
                double v = samples[centerIdx + i] / 32768.0;
                sumSq += v * v;
            }
            float rms = Mathf.Sqrt((float)(sumSq / window));
            CurrentLevel01 = Mathf.Lerp(CurrentLevel01, Mathf.Clamp01(rms * 6.5f), 0.38f);
        }

        public void Stop()
        {
            StopInternal(false);
        }

        public void Dispose()
        {
            StopInternal(false);
        }

        private void StopInternal(bool notifyFinished)
        {
            bool wasPlaying = IsPlaying;
            IsPlaying = false;
            _isStreamingSession = false;
            _streamInputEnded = false;
            _currentStreamChunkElapsed = 0f;
            CurrentLevel01 = 0f;
            _monoEnvelopeSamples = null;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (_hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(_hWaveOut); } catch { }
                uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
                if (_headerPtr != IntPtr.Zero)
                {
                    try { waveOutUnprepareHeader(_hWaveOut, _headerPtr, hdrSize); } catch { }
                }
                while (_streamQueue.Count > 0)
                {
                    QueuedStreamBuffer buf = _streamQueue.Dequeue();
                    if (buf.HeaderPtr != IntPtr.Zero)
                    {
                        try { waveOutUnprepareHeader(_hWaveOut, buf.HeaderPtr, hdrSize); } catch { }
                        Marshal.FreeHGlobal(buf.HeaderPtr);
                    }
                    if (buf.PcmPin.IsAllocated) buf.PcmPin.Free();
                }
                try { waveOutClose(_hWaveOut); } catch { }
                _hWaveOut = IntPtr.Zero;
            }
#endif
            while (_streamQueue.Count > 0)
            {
                QueuedStreamBuffer buf = _streamQueue.Dequeue();
                if (buf.HeaderPtr != IntPtr.Zero) Marshal.FreeHGlobal(buf.HeaderPtr);
                if (buf.PcmPin.IsAllocated) buf.PcmPin.Free();
            }

            if (_headerPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_headerPtr);
                _headerPtr = IntPtr.Zero;
            }
            if (_pcmPin.IsAllocated)
            {
                _pcmPin.Free();
            }

            if (wasPlaying && notifyFinished)
            {
                OnPlaybackFinished?.Invoke();
            }
        }
    }
}
