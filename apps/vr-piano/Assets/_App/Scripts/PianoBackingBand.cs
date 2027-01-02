using System;
using UnityEngine;

namespace HvrApps.VrPiano
{
    public readonly struct BackingChord
    {
        public readonly int RootMidi;
        public readonly bool IsMinor;

        public BackingChord(int rootMidi, bool isMinor)
        {
            RootMidi = rootMidi;
            IsMinor = isMinor;
        }
    }

    /// <summary>
    /// 零外部音频依赖、零 GC 分配的实时伴奏乐队合成器（OnAudioFilterRead）：
    /// - 温暖弦乐垫音和弦（带微合唱失谐与柔滑淡入淡出）
    /// - 低音贝斯律动（跟拍根音拨奏）
    /// - 轻柔流行鼓组（底鼓 + 边击军鼓 + 踩镲，支持 4/4 与 3/4 拍）
    /// 随曲目播放进度与倍速自动同步，变速不变调，按 F8 随时开关。
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public sealed class PianoBackingBand : MonoBehaviour
    {
        private const double TwoPi = Math.PI * 2.0;

        private readonly object _lock = new object();
        private int _sampleRate = 48000;
        private bool _enabled = true;
        private bool _playing;
        private float _masterGain = 0.28f;

        // 4-voice lush string pad (Root, 3rd, 5th, Octave)
        private readonly double[] _padPhases = new double[4];
        private readonly double[] _padDetunePhases = new double[4];
        private readonly double[] _padFreqs = { 174.61, 220.0, 261.63, 349.23 };
        private float _padEnv;

        // Bass pluck
        private double _bassPhase;
        private double _bassFreq = 87.31;
        private float _bassEnv;

        // Drum transients
        private float _kickAge = 10f;
        private double _kickPhase;
        private float _snareAge = 10f;
        private float _hatAge = 10f;
        private uint _noiseState = 0x12345678u;
        private float _prevNoise;

        // Musical beat scheduler state
        private int _lastEighthIndex = -1;
        private int _lastChordIdx = -1;

        public bool BackingEnabled => _enabled;
        public float MasterGain
        {
            get => _masterGain;
            set => _masterGain = Mathf.Clamp(value, 0.04f, 0.85f);
        }

        private void Awake()
        {
            _sampleRate = Mathf.Max(22050, AudioSettings.outputSampleRate);

            AudioSource src = GetComponent<AudioSource>();
            src.playOnAwake = true;
            src.loop = true;
            src.spatialBlend = 0f;
            src.volume = 1f;

            AudioClip silentClip = AudioClip.Create("PianoBackingCarrier", 4096, 2, _sampleRate, false);
            src.clip = silentClip;
            src.Play();
        }

        public void SetEnabled(bool enabled)
        {
            lock (_lock)
            {
                _enabled = enabled;
                if (!enabled)
                {
                    _playing = false;
                }
            }
        }

        public void ToggleEnabled()
        {
            SetEnabled(!_enabled);
        }

        public void StopBacking()
        {
            lock (_lock)
            {
                _playing = false;
                _lastEighthIndex = -1;
                _lastChordIdx = -1;
            }
        }

        /// <summary>
        /// 按当前歌曲时间推进伴奏和弦与鼓点，完全跟随倍速且不变调。
        /// </summary>
        public void SyncToSong(PianoSong song, float songTime, bool isActivelyPlaying)
        {
            if (song == null || !_enabled || !isActivelyPlaying || song.Chords == null || song.Chords.Count == 0)
            {
                lock (_lock)
                {
                    _playing = false;
                }
                return;
            }

            // 跳过开头 1.6s 预备时间（与曲谱首音对齐）
            const float leadInSec = 1.6f;
            if (songTime < leadInSec - 0.05f)
            {
                lock (_lock)
                {
                    _playing = false;
                    _lastEighthIndex = -1;
                    _lastChordIdx = -1;
                }
                return;
            }

            float beatsPerSec = Mathf.Max(0.5f, song.Bpm / 60f);
            float beatPos = Mathf.Max(0f, (songTime - leadInSec) * beatsPerSec);
            int beatsPerBar = Mathf.Clamp(song.BeatsPerBar, 3, 4);
            int barIndex = Mathf.FloorToInt(beatPos / beatsPerBar);
            int chordIdx = barIndex % song.Chords.Count;
            int eighthIndex = Mathf.FloorToInt(beatPos * 2f);
            int eighthInBar = eighthIndex % (beatsPerBar * 2);

            lock (_lock)
            {
                _playing = true;

                if (chordIdx != _lastChordIdx)
                {
                    _lastChordIdx = chordIdx;
                    BackingChord chord = song.Chords[chordIdx];
                    int root = chord.RootMidi;
                    int third = root + (chord.IsMinor ? 3 : 4);
                    int fifth = root + 7;
                    int oct = root + 12;

                    _padFreqs[0] = PianoAudioSynth.MidiToFrequency(root);
                    _padFreqs[1] = PianoAudioSynth.MidiToFrequency(third);
                    _padFreqs[2] = PianoAudioSynth.MidiToFrequency(fifth);
                    _padFreqs[3] = PianoAudioSynth.MidiToFrequency(oct);
                    _bassFreq = PianoAudioSynth.MidiToFrequency(root - 12);
                }

                if (eighthIndex != _lastEighthIndex)
                {
                    _lastEighthIndex = eighthIndex;

                    if (beatsPerBar == 3)
                    {
                        // 3/4 拍轻柔华尔兹律动（如《千与千寻 · 永远同在》）
                        if (eighthInBar == 0)
                        {
                            _kickAge = 0f;
                            _kickPhase = 0.0;
                            _bassEnv = 1.0f;
                        }
                        else if (eighthInBar == 2 || eighthInBar == 4)
                        {
                            _hatAge = 0f;
                            if (eighthInBar == 4) _bassEnv = Mathf.Max(_bassEnv, 0.45f);
                        }
                    }
                    else
                    {
                        // 4/4 拍现代抒情流行律动（如《起风了》《卡农》）
                        if (eighthInBar == 0 || eighthInBar == 5)
                        {
                            _kickAge = 0f;
                            _kickPhase = 0.0;
                            _bassEnv = eighthInBar == 0 ? 1.0f : 0.65f;
                        }
                        if (eighthInBar == 2 || eighthInBar == 6)
                        {
                            _snareAge = 0f;
                        }
                        if (eighthInBar % 2 == 0 || eighthInBar == 7)
                        {
                            _hatAge = 0f;
                        }
                    }
                }
            }
        }

        public void RenderInterleavedStereo(float[] data, int channels)
        {
            if (data == null || data.Length == 0 || channels < 1) return;
            Array.Clear(data, 0, data.Length);

            int frames = data.Length / channels;
            double dt = 1.0 / Math.Max(22050, _sampleRate);
            float bassDecay = (float)Math.Exp(-3.6 * dt);
            float padRate = (float)(dt * 4.5);
            float gain = _masterGain;

            lock (_lock)
            {
                if (!_enabled && _padEnv < 0.001f && _bassEnv < 0.001f) return;

                for (int f = 0; f < frames; f++)
                {
                    float targetPad = (_enabled && _playing) ? 1f : 0f;
                    _padEnv += (targetPad - _padEnv) * padRate;

                    // 1. 温暖立体声弦乐垫音（主音 + 微失谐合唱）
                    float padL = 0f;
                    float padR = 0f;
                    if (_padEnv > 0.001f)
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            double inc = TwoPi * _padFreqs[i] * dt;
                            double incDet = TwoPi * (_padFreqs[i] * 1.0038) * dt;
                            _padPhases[i] += inc;
                            _padDetunePhases[i] += incDet;
                            if (_padPhases[i] > TwoPi * 1024.0) _padPhases[i] -= TwoPi * 1024.0;
                            if (_padDetunePhases[i] > TwoPi * 1024.0) _padDetunePhases[i] -= TwoPi * 1024.0;

                            float vMain = (float)(Math.Sin(_padPhases[i]) + 0.24 * Math.Sin(_padPhases[i] * 2.0));
                            float vDet = (float)(Math.Sin(_padDetunePhases[i]) + 0.18 * Math.Sin(_padDetunePhases[i] * 2.0));
                            float weight = (i == 0) ? 0.24f : 0.18f;
                            padL += vMain * weight;
                            padR += vDet * weight;
                        }
                        padL *= _padEnv * 0.55f;
                        padR *= _padEnv * 0.55f;
                    }

                    // 2. 温暖低音贝斯拨奏
                    float bass = 0f;
                    if (_bassEnv > 0.002f)
                    {
                        _bassPhase += TwoPi * _bassFreq * dt;
                        if (_bassPhase > TwoPi * 1024.0) _bassPhase -= TwoPi * 1024.0;
                        bass = (float)(Math.Sin(_bassPhase) + 0.30 * Math.Sin(_bassPhase * 2.0)) * _bassEnv * 0.42f;
                        _bassEnv *= bassDecay;
                    }

                    // 3. 轻柔流行鼓组（底鼓 + 边击 + 踩镲）
                    float drums = 0f;
                    if (_kickAge < 0.14f)
                    {
                        double kFreq = 44.0 + 78.0 * Math.Exp(-_kickAge * 36.0);
                        _kickPhase += TwoPi * kFreq * dt;
                        float kEnv = (float)Math.Exp(-_kickAge * 24.0);
                        drums += (float)Math.Sin(_kickPhase) * kEnv * 0.46f;
                        _kickAge += (float)dt;
                    }

                    float white = NextNoise();
                    float hpNoise = white - _prevNoise;
                    _prevNoise = white;

                    if (_snareAge < 0.09f)
                    {
                        float sEnv = (float)Math.Exp(-_snareAge * 42.0);
                        float body = (float)Math.Sin(TwoPi * 185.0 * _snareAge) * (float)Math.Exp(-_snareAge * 55.0);
                        drums += (hpNoise * 0.14f + body * 0.16f) * sEnv;
                        _snareAge += (float)dt;
                    }

                    if (_hatAge < 0.045f)
                    {
                        float hEnv = (float)Math.Exp(-_hatAge * 95.0);
                        drums += hpNoise * hEnv * 0.075f;
                        _hatAge += (float)dt;
                    }

                    float outL = (padL + bass + drums) * gain;
                    float outR = (padR + bass + drums) * gain;

                    int baseIdx = f * channels;
                    if (channels >= 2)
                    {
                        data[baseIdx] = (float)Math.Tanh(outL);
                        data[baseIdx + 1] = (float)Math.Tanh(outR);
                    }
                    else
                    {
                        data[baseIdx] = (float)Math.Tanh(0.5f * (outL + outR));
                    }
                }
            }
        }

        private float NextNoise()
        {
            _noiseState ^= _noiseState << 13;
            _noiseState ^= _noiseState >> 17;
            _noiseState ^= _noiseState << 5;
            return ((_noiseState & 0xFFFFu) / 32768.0f) - 1.0f;
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            RenderInterleavedStereo(data, channels);
        }
    }
}
