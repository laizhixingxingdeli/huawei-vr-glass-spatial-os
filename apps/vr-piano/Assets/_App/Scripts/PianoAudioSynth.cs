using System;
using UnityEngine;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// 零外部资源依赖、零 GC 分配的 24 复音实时立体声钢琴合成器（OnAudioFilterRead）。
    /// 支持延音踏板、力度响应、左右声场展开与软限幅防削波。
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public sealed class PianoAudioSynth : MonoBehaviour
    {
        private const int MaxVoices = 24;
        private const double TwoPi = Math.PI * 2.0;

        private struct Voice
        {
            public bool Active;
            public int MidiNote;
            public double Phase;
            public double PhaseInc;
            public double AgeSec;
            public float Velocity;
            public float DecayRate;
            public float BrightDecayRate;
            public float GainL;
            public float GainR;
            public bool KeyHeld;
            public bool Releasing;
            public float ReleaseGain;
        }

        private readonly object _lock = new object();
        private readonly Voice[] _voices = new Voice[MaxVoices];
        private int _sampleRate = 48000;
        private bool _sustainPedal;
        private float _masterGain = 0.42f;

        public bool SustainPedal => _sustainPedal;
        public float MasterGain
        {
            get => _masterGain;
            set => _masterGain = Mathf.Clamp(value, 0.05f, 1.0f);
        }

        public int ActiveVoiceCount
        {
            get
            {
                lock (_lock)
                {
                    int count = 0;
                    for (int i = 0; i < MaxVoices; i++)
                    {
                        if (_voices[i].Active) count++;
                    }
                    return count;
                }
            }
        }

        private void Awake()
        {
            _sampleRate = Mathf.Max(22050, AudioSettings.outputSampleRate);

            AudioSource src = GetComponent<AudioSource>();
            src.playOnAwake = true;
            src.loop = true;
            src.spatialBlend = 0f;
            src.volume = 1f;

            // 绑定一个极小静音 Clip 以驱动 Unity OnAudioFilterRead 音频线程
            AudioClip silentClip = AudioClip.Create("PianoSynthCarrier", 4096, 2, _sampleRate, false);
            src.clip = silentClip;
            src.Play();
        }

        public void NoteOn(int midiNote, float velocity = 0.85f)
        {
            float clampedVel = Mathf.Clamp(velocity, 0.15f, 1.0f);
            double freq = MidiToFrequency(midiNote);
            double phaseInc = TwoPi * freq / Math.Max(22050, _sampleRate);
            float pitchFactor = Mathf.Clamp((midiNote - 36f) / 36f, 0.45f, 1.85f);
            float pan = Mathf.Clamp((midiNote - 66f) / 28f, -0.55f, 0.55f);
            float gainL = Mathf.Sqrt(0.5f * (1f - pan));
            float gainR = Mathf.Sqrt(0.5f * (1f + pan));

            lock (_lock)
            {
                int slot = FindSlotForNoteLocked(midiNote);
                _voices[slot] = new Voice
                {
                    Active = true,
                    MidiNote = midiNote,
                    Phase = 0.0,
                    PhaseInc = phaseInc,
                    AgeSec = 0.0,
                    Velocity = clampedVel,
                    DecayRate = 1.45f * pitchFactor,
                    BrightDecayRate = 4.6f * pitchFactor,
                    GainL = gainL,
                    GainR = gainR,
                    KeyHeld = true,
                    Releasing = false,
                    ReleaseGain = 1.0f
                };
            }
        }

        public void NoteOff(int midiNote)
        {
            lock (_lock)
            {
                for (int i = 0; i < MaxVoices; i++)
                {
                    if (_voices[i].Active && _voices[i].MidiNote == midiNote)
                    {
                        _voices[i].KeyHeld = false;
                        if (!_sustainPedal)
                        {
                            _voices[i].Releasing = true;
                        }
                    }
                }
            }
        }

        public void SetSustainPedal(bool pressed)
        {
            lock (_lock)
            {
                if (_sustainPedal == pressed) return;
                _sustainPedal = pressed;
                if (!pressed)
                {
                    for (int i = 0; i < MaxVoices; i++)
                    {
                        if (_voices[i].Active && !_voices[i].KeyHeld)
                        {
                            _voices[i].Releasing = true;
                        }
                    }
                }
            }
        }

        public void AllNotesOff()
        {
            lock (_lock)
            {
                _sustainPedal = false;
                for (int i = 0; i < MaxVoices; i++)
                {
                    if (_voices[i].Active)
                    {
                        _voices[i].KeyHeld = false;
                        _voices[i].Releasing = true;
                    }
                }
            }
        }

        public static double MidiToFrequency(int midiNote)
        {
            return 440.0 * Math.Pow(2.0, (midiNote - 69) / 12.0);
        }

        /// <summary>
        /// 离线可测的音频块渲染函数（同时供 OnAudioFilterRead 与冒烟测试调用）。
        /// </summary>
        public void RenderInterleavedStereo(float[] data, int channels)
        {
            if (data == null || data.Length == 0 || channels < 1) return;

            int frameCount = data.Length / channels;
            double dt = 1.0 / Math.Max(22050, _sampleRate);
            float releaseStep = (float)Math.Exp(-15.0 * dt);
            float master = _masterGain;

            Array.Clear(data, 0, data.Length);

            lock (_lock)
            {
                for (int v = 0; v < MaxVoices; v++)
                {
                    if (!_voices[v].Active) continue;

                    Voice voice = _voices[v];
                    double phase = voice.Phase;
                    double inc = voice.PhaseInc;
                    double age = voice.AgeSec;
                    float vel = voice.Velocity;
                    float decay = voice.DecayRate;
                    float brightDecay = voice.BrightDecayRate;
                    float gL = voice.GainL * vel * master;
                    float gR = voice.GainR * vel * master;
                    bool releasing = voice.Releasing;
                    float relGain = voice.ReleaseGain;

                    for (int f = 0; f < frameCount; f++)
                    {
                        float attack = age < 0.0045 ? (float)(age / 0.0045) : 1.0f;
                        float bodyEnv = (float)Math.Exp(-decay * age);
                        float brightEnv = (float)Math.Exp(-brightDecay * age);

                        double s1 = Math.Sin(phase);
                        double s2 = Math.Sin(phase * 2.0);
                        double s3 = Math.Sin(phase * 3.0018);
                        double s4 = Math.Sin(phase * 4.0045);

                        float sample = (float)(s1 + 0.44 * brightEnv * s2 + 0.19 * brightEnv * s3 + 0.07 * brightEnv * s4);

                        if (age < 0.014)
                        {
                            float hammer = (float)(0.11 * vel * Math.Exp(-age * 270.0) * Math.Sin(phase * 7.13));
                            sample += hammer;
                        }

                        if (releasing)
                        {
                            relGain *= releaseStep;
                        }

                        float amp = sample * bodyEnv * attack * relGain;
                        int baseIdx = f * channels;
                        if (channels >= 2)
                        {
                            data[baseIdx] += amp * gL;
                            data[baseIdx + 1] += amp * gR;
                        }
                        else
                        {
                            data[baseIdx] += amp * (gL + gR) * 0.5f;
                        }

                        phase += inc;
                        if (phase > TwoPi * 1024.0) phase -= TwoPi * 1024.0;
                        age += dt;
                    }

                    voice.Phase = phase;
                    voice.AgeSec = age;
                    voice.ReleaseGain = relGain;

                    float endBody = (float)Math.Exp(-decay * age);
                    if (endBody * relGain < 0.0018f)
                    {
                        voice.Active = false;
                    }

                    _voices[v] = voice;
                }
            }

            // 软限幅防削波
            for (int i = 0; i < data.Length; i++)
            {
                float x = data[i];
                if (x > 0.75f || x < -0.75f)
                {
                    data[i] = (float)Math.Tanh(x);
                }
            }
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            RenderInterleavedStereo(data, channels);
        }

        private int FindSlotForNoteLocked(int midiNote)
        {
            int freeSlot = -1;
            int oldestSlot = 0;
            double oldestAge = -1.0;

            for (int i = 0; i < MaxVoices; i++)
            {
                if (!_voices[i].Active)
                {
                    if (freeSlot < 0) freeSlot = i;
                    continue;
                }
                if (_voices[i].MidiNote == midiNote)
                {
                    return i;
                }
                if (_voices[i].AgeSec > oldestAge)
                {
                    oldestAge = _voices[i].AgeSec;
                    oldestSlot = i;
                }
            }

            return freeSlot >= 0 ? freeSlot : oldestSlot;
        }
    }
}
