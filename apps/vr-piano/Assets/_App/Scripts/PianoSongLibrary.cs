using System.Collections.Generic;

namespace HvrApps.VrPiano
{
    public readonly struct PianoSongNote
    {
        public readonly float TimeSec;
        public readonly float DurationSec;
        public readonly int MidiNote;

        public PianoSongNote(float timeSec, float durationSec, int midiNote)
        {
            TimeSec = timeSec;
            DurationSec = durationSec;
            MidiNote = midiNote;
        }
    }

    public sealed class PianoSong
    {
        public string Id { get; }
        public string Title { get; }
        public string Difficulty { get; }
        public float Bpm { get; }
        public int BeatsPerBar { get; }
        public float TotalDurationSec { get; }
        public IReadOnlyList<PianoSongNote> Notes { get; }
        public IReadOnlyList<BackingChord> Chords { get; }

        public PianoSong(
            string id,
            string title,
            string difficulty,
            float bpm,
            List<PianoSongNote> notes,
            List<BackingChord> chords = null,
            int beatsPerBar = 4)
        {
            Id = id;
            Title = title;
            Difficulty = difficulty;
            Bpm = bpm;
            BeatsPerBar = beatsPerBar;
            Notes = notes;
            Chords = chords ?? new List<BackingChord>
            {
                new BackingChord(48, false),
                new BackingChord(55, false),
                new BackingChord(57, true),
                new BackingChord(53, false)
            };
            float maxEnd = 2f;
            for (int i = 0; i < notes.Count; i++)
            {
                float end = notes[i].TimeSec + notes[i].DurationSec;
                if (end > maxEnd) maxEnd = end;
            }
            TotalDurationSec = maxEnd + 1.5f;
        }
    }

    /// <summary>
    /// 内置 6 首经典可弹曲谱（所有音符严格落在 C4..B6 三八度范围内，直接对应三排白键 Z-M / A-J / Q-U）。
    /// </summary>
    public static class PianoSongLibrary
    {
        // MIDI 常量速查（C4..B6 三八度）
        private const int C4 = 60, D4 = 62, E4 = 64, F4 = 65, G4 = 67, A4 = 69, B4 = 71;
        private const int C5 = 72, D5 = 74, E5 = 76, F5 = 77, G5 = 79, A5 = 81, B5 = 83;
        private const int C6 = 84, D6 = 86, E6 = 88, F6 = 89, G6 = 91, A6 = 93, B6 = 95;
        private const int Gs4 = 68, Bb4 = 70, Fs5 = 78;

        private static List<PianoSong> _cachedSongs;

        public static IReadOnlyList<PianoSong> GetAllSongs()
        {
            if (_cachedSongs != null) return _cachedSongs;
            _cachedSongs = new List<PianoSong>
            {
                BuildQiFengLe(),
                BuildTwinkleStar(),
                BuildOdeToJoy(),
                BuildCanonInC(),
                BuildAlwaysWithMe(),
                BuildMariageDAmour()
            };
            return _cachedSongs;
        }

        private static PianoSong BuildQiFengLe()
        {
            // 《起风了》(C 调纯白键三八度编配：低音 Z-M 和声 + 主歌/预副歌 A-J + 副歌高潮 Q-U)
            const float bpm = 112f;
            float beat = 60f / bpm;
            var notes = new List<PianoSongNote>(180);
            float t = 1.6f;

            void Add(int midi, float beats, int bass = 0)
            {
                notes.Add(new PianoSongNote(t, beats * beat * 0.88f, midi));
                if (bass > 0)
                {
                    notes.Add(new PianoSongNote(t, beats * beat * 2.2f, bass));
                }
                t += beats * beat;
            }

            void Rest(float beats)
            {
                t += beats * beat;
            }

            // === 主歌 1：这一路上走走停停 / 顺着少年漂流的痕迹 ===
            Add(D5, 0.5f, F4); Add(C5, 0.5f); Add(D5, 0.5f); Add(C5, 0.5f);
            Add(D5, 0.5f, G4); Add(E5, 0.5f); Add(G5, 0.5f); Add(E5, 1.5f);

            Add(D5, 0.5f, E4); Add(C5, 0.5f); Add(D5, 0.5f); Add(C5, 0.5f);
            Add(D5, 0.5f, A4); Add(E5, 0.5f); Add(D5, 0.5f); Add(C5, 0.5f); Add(A4, 1.5f);
            Rest(0.5f);

            // 迈出车站的前一刻 / 竟有些犹豫
            Add(D5, 0.5f, F4); Add(C5, 0.5f); Add(D5, 0.5f); Add(C5, 0.5f);
            Add(D5, 0.5f, G4); Add(E5, 0.5f); Add(G5, 0.5f); Add(E5, 1.5f);

            Add(D5, 0.5f, E4); Add(E5, 0.5f); Add(D5, 0.5f); Add(C5, 0.5f); Add(D5, 2.0f, A4);

            // === 预副歌：从前初识这世间 / 万般流连 ===
            Add(C5, 0.5f, F4); Add(D5, 0.5f); Add(E5, 0.5f); Add(C5, 0.5f);
            Add(A5, 0.5f, G4); Add(G5, 0.5f); Add(A5, 1.5f);

            Add(C5, 0.5f, E4); Add(B5, 0.5f); Add(A5, 0.5f); Add(B5, 0.5f);
            Add(B5, 0.5f, A4); Add(A5, 0.5f); Add(B5, 0.5f); Add(E5, 1.5f);

            // 也甘愿赴汤蹈火去走它一遍
            Add(C6, 0.5f, F4); Add(D6, 0.5f); Add(C6, 0.5f); Add(B5, 0.5f); Add(A5, 0.5f);
            Add(G5, 0.5f, G4); Add(A5, 0.5f); Add(G5, 0.5f); Add(A5, 0.5f);
            Add(G5, 0.5f, E4); Add(A5, 0.5f); Add(G5, 0.5f); Add(D5, 0.5f); Add(G5, 0.5f); Add(E5, 1.5f, A4);

            // 如今走过这世间 / 万般流连 / 措不及防闯入你的笑颜
            Add(C5, 0.5f, F4); Add(D5, 0.5f); Add(E5, 0.5f); Add(C5, 0.5f);
            Add(A5, 0.5f, G4); Add(G5, 0.5f); Add(A5, 1.5f);

            Add(C5, 0.5f, E4); Add(B5, 0.5f); Add(A5, 0.5f); Add(B5, 0.5f);
            Add(B5, 0.5f, A4); Add(A5, 0.5f); Add(B5, 0.5f); Add(E5, 1.0f);

            Add(C6, 0.5f, F4); Add(D6, 0.5f); Add(C6, 0.5f); Add(B5, 0.5f); Add(A5, 0.5f);
            Add(G5, 0.5f, G4); Add(A5, 0.5f); Add(E6, 0.5f); Add(E6, 0.5f);
            Add(G5, 0.5f); Add(A5, 0.5f); Add(E6, 0.5f); Add(E6, 0.5f);
            Add(G5, 0.5f, G4); Add(A5, 0.5f); Add(A5, 1.5f);

            // === 副歌高潮：我曾难自拔于世界之大 / 也沉溺于其中梦话 ===
            Add(C6, 0.5f, F4); Add(D6, 0.5f); Add(E6, 0.5f);
            Add(A6, 0.5f, F4); Add(G6, 0.5f); Add(A6, 0.5f); Add(G6, 0.5f);
            Add(A6, 0.5f, G4); Add(G6, 0.5f); Add(D6, 1.5f);

            Add(E6, 0.5f, E4); Add(A6, 0.5f); Add(G6, 0.5f); Add(A6, 0.5f);
            Add(G6, 0.5f, A4); Add(A6, 0.5f); Add(G6, 0.5f); Add(E6, 1.5f);

            // 不得真假 / 不做挣扎 / 不惧笑话
            Add(D6, 0.5f, F4); Add(C6, 0.5f); Add(A5, 0.5f); Add(C6, 1.0f);
            Add(C6, 0.5f, G4); Add(D6, 0.5f); Add(C6, 0.5f); Add(A5, 0.5f);
            Add(C6, 0.5f, C4); Add(E6, 0.5f); Add(F6, 0.5f); Add(E6, 0.5f); Add(D6, 0.5f); Add(D6, 1.5f, G4);

            // 我曾将青春翻涌成她 / 也曾指尖弹出盛夏
            Add(C6, 0.5f, F4); Add(D6, 0.5f); Add(E6, 0.5f);
            Add(A6, 0.5f, F4); Add(G6, 0.5f); Add(A6, 0.5f); Add(G6, 0.5f);
            Add(A6, 0.5f, G4); Add(G6, 0.5f); Add(D6, 1.5f);

            Add(E6, 0.5f, E4); Add(A6, 0.5f); Add(G6, 0.5f); Add(A6, 0.5f);
            Add(G6, 0.5f, A4); Add(A6, 0.5f); Add(G6, 1.5f);

            // 心之所动 / 且就随缘去吧 / 逆着光行走 任风吹雨打
            Add(E6, 0.5f, F4); Add(D6, 0.5f); Add(C6, 0.5f); Add(A5, 0.5f);
            Add(E6, 0.5f, G4); Add(D6, 0.5f); Add(C6, 0.5f); Add(A5, 0.5f); Add(C6, 0.5f); Add(C6, 1.5f, C4);

            Add(A5, 0.5f, F4); Add(E6, 0.5f); Add(D6, 0.5f); Add(C6, 0.5f); Add(A5, 0.5f);
            Add(E6, 0.5f, G4); Add(D6, 0.5f); Add(C6, 0.5f); Add(A5, 0.5f); Add(C6, 0.5f); Add(C6, 2.5f, C4);

            var chords = new List<BackingChord>
            {
                new BackingChord(53, false), // F
                new BackingChord(55, false), // G
                new BackingChord(52, true),  // Em
                new BackingChord(57, true)   // Am
            };
            return new PianoSong("qifengle", "起风了 (主歌+副歌 C调)", "★★☆ 热门", bpm, notes, chords, beatsPerBar: 4);
        }

        private static PianoSong BuildTwinkleStar()
        {
            const float bpm = 108f;
            float beat = 60f / bpm;
            var notes = new List<PianoSongNote>();
            float t = 1.6f;

            void Add(int midi, float beats)
            {
                notes.Add(new PianoSongNote(t, beats * beat * 0.86f, midi));
                t += beats * beat;
            }

            int[] seq =
            {
                C5, C5, G5, G5, A5, A5, G5,
                F5, F5, E5, E5, D5, D5, C5,
                G5, G5, F5, F5, E5, E5, D5,
                G5, G5, F5, F5, E5, E5, D5,
                C5, C5, G5, G5, A5, A5, G5,
                F5, F5, E5, E5, D5, D5, C5
            };
            for (int i = 0; i < seq.Length; i++)
            {
                bool phraseEnd = (i + 1) % 7 == 0;
                Add(seq[i], phraseEnd ? 2f : 1f);
            }

            return new PianoSong("twinkle", "小星星 (Twinkle Star)", "★☆☆ 入门", bpm, notes);
        }

        private static PianoSong BuildOdeToJoy()
        {
            const float bpm = 114f;
            float beat = 60f / bpm;
            var notes = new List<PianoSongNote>();
            float t = 1.6f;

            void Add(int midi, float beats, int bass = 0)
            {
                notes.Add(new PianoSongNote(t, beats * beat * 0.88f, midi));
                if (bass > 0)
                {
                    notes.Add(new PianoSongNote(t, beats * beat * 1.6f, bass));
                }
                t += beats * beat;
            }

            Add(E5, 1, C4); Add(E5, 1); Add(F5, 1); Add(G5, 1);
            Add(G5, 1, G4); Add(F5, 1); Add(E5, 1); Add(D5, 1);
            Add(C5, 1, C4); Add(C5, 1); Add(D5, 1); Add(E5, 1);
            Add(E5, 1.5f, G4); Add(D5, 0.5f); Add(D5, 2f);

            Add(E5, 1, C4); Add(E5, 1); Add(F5, 1); Add(G5, 1);
            Add(G5, 1, G4); Add(F5, 1); Add(E5, 1); Add(D5, 1);
            Add(C5, 1, C4); Add(C5, 1); Add(D5, 1); Add(E5, 1);
            Add(D5, 1.5f, G4); Add(C5, 0.5f); Add(C5, 2f, C4);

            Add(D5, 1, G4); Add(D5, 1); Add(E5, 1); Add(C5, 1);
            Add(D5, 1, G4); Add(E5, 0.5f); Add(F5, 0.5f); Add(E5, 1); Add(C5, 1);
            Add(D5, 1, G4); Add(E5, 0.5f); Add(F5, 0.5f); Add(E5, 1); Add(D5, 1);
            Add(C5, 1, C4); Add(D5, 1); Add(G4, 2f);

            Add(E5, 1, C4); Add(E5, 1); Add(F5, 1); Add(G5, 1);
            Add(G5, 1, G4); Add(F5, 1); Add(E5, 1); Add(D5, 1);
            Add(C5, 1, C4); Add(C5, 1); Add(D5, 1); Add(E5, 1);
            Add(D5, 1.5f, G4); Add(C5, 0.5f); Add(C5, 2f, C4);

            return new PianoSong("ode_to_joy", "欢乐颂 (Ode to Joy)", "★★☆ 轻松", bpm, notes);
        }

        private static PianoSong BuildCanonInC()
        {
            const float bpm = 92f;
            float beat = 60f / bpm;
            var notes = new List<PianoSongNote>();
            float t = 1.6f;

            void Add(int midi, float beats, int bass = 0)
            {
                notes.Add(new PianoSongNote(t, beats * beat * 0.90f, midi));
                if (bass > 0)
                {
                    notes.Add(new PianoSongNote(t, beats * beat * 1.8f, bass));
                }
                t += beats * beat;
            }

            // 第一段：经典长音主题 + 低音进行
            Add(E5, 2, C4); Add(D5, 2, G4); Add(C5, 2, A4); Add(B4, 2, E4);
            Add(A4, 2, F4); Add(G4, 2, C4); Add(A4, 2, F4); Add(B4, 2, G4);

            // 第二段：八分音符流动旋律
            Add(C5, 1, C4); Add(E5, 1); Add(G5, 1, G4); Add(E5, 1);
            Add(F5, 1, A4); Add(E5, 1); Add(D5, 1, E4); Add(B4, 1);
            Add(C5, 1, F4); Add(A4, 1); Add(C5, 1, C4); Add(G4, 1);
            Add(A4, 1, F4); Add(F4, 1); Add(G4, 1, G4); Add(B4, 1);

            // 第三段：十六分音符卡农高潮简化版
            int[] run =
            {
                E5, D5, E5, C5, D5, G5, F5, E5,
                F5, E5, D5, C5, B4, A4, B4, G4,
                A4, C5, E5, F5, E5, D5, C5, E5,
                F5, A5, G5, F5, E5, D5, C5, C6
            };
            int[] bassRun = { C4, G4, A4, E4, F4, C4, F4, G4 };
            for (int i = 0; i < run.Length; i++)
            {
                int b = (i % 4 == 0) ? bassRun[i / 4] : 0;
                bool last = i == run.Length - 1;
                Add(run[i], last ? 2.5f : 0.5f, b);
            }

            var chords = new List<BackingChord>
            {
                new BackingChord(48, false), // C
                new BackingChord(55, false), // G
                new BackingChord(57, true),  // Am
                new BackingChord(52, true),  // Em
                new BackingChord(53, false), // F
                new BackingChord(48, false), // C
                new BackingChord(53, false), // F
                new BackingChord(55, false)  // G
            };
            return new PianoSong("canon", "卡农 C 调 (Canon)", "★★☆ 经典", bpm, notes, chords, beatsPerBar: 4);
        }

        private static PianoSong BuildAlwaysWithMe()
        {
            const float bpm = 118f;
            float beat = 60f / bpm;
            var notes = new List<PianoSongNote>();
            float t = 1.6f;

            void Add(int midi, float beats, int bass = 0)
            {
                notes.Add(new PianoSongNote(t, beats * beat * 0.88f, midi));
                if (bass > 0)
                {
                    notes.Add(new PianoSongNote(t, beats * beat * 2.2f, bass));
                }
                t += beats * beat;
            }

            // 3/4 拍《永远同在》经典副歌旋律
            Add(C5, 0.5f); Add(D5, 0.5f); Add(E5, 0.5f); Add(C5, 0.5f);
            Add(G5, 1.5f, C4); Add(E5, 0.5f); Add(D5, 1f);
            Add(G5, 1f, G4); Add(D5, 1f); Add(C5, 1f);
            Add(A4, 1.5f, A4); Add(E5, 0.5f); Add(D5, 1f);
            Add(C5, 2f, E4); Add(B4, 1f);

            Add(A4, 0.5f, F4); Add(B4, 0.5f); Add(C5, 1f); Add(G4, 1f);
            Add(C5, 0.5f, C4); Add(D5, 0.5f); Add(E5, 1f); Add(F5, 1f);
            Add(F5, 0.5f, F4); Add(E5, 0.5f); Add(D5, 1f); Add(C5, 1f);
            Add(D5, 3f, G4);

            Add(C5, 0.5f); Add(D5, 0.5f); Add(E5, 0.5f); Add(C5, 0.5f);
            Add(G5, 1.5f, C4); Add(E5, 0.5f); Add(D5, 1f);
            Add(G5, 1f, G4); Add(D5, 1f); Add(C5, 1f);
            Add(A4, 1.5f, A4); Add(C5, 0.5f); Add(D5, 1f);
            Add(E5, 2f, E4); Add(C5, 1f);
            Add(D5, 1f, F4); Add(C5, 1f, G4); Add(C5, 3f, C4);

            var chords = new List<BackingChord>
            {
                new BackingChord(48, false), // C
                new BackingChord(55, false), // G
                new BackingChord(57, true),  // Am
                new BackingChord(52, true),  // Em
                new BackingChord(53, false), // F
                new BackingChord(48, false), // C
                new BackingChord(53, false), // F
                new BackingChord(55, false)  // G
            };
            return new PianoSong("spirited_away", "千与千寻 · 永远同在", "★★☆ 抒情", bpm, notes, chords, beatsPerBar: 3);
        }

        private static PianoSong BuildMariageDAmour()
        {
            const float bpm = 112f;
            float beat = 60f / bpm;
            var notes = new List<PianoSongNote>();
            float t = 1.6f;

            void Add(int midi, float beats, int bass = 0)
            {
                notes.Add(new PianoSongNote(t, beats * beat * 0.85f, midi));
                if (bass > 0)
                {
                    notes.Add(new PianoSongNote(t, beats * beat * 1.5f, bass));
                }
                t += beats * beat;
            }

            // 进阶旋律挑战（含黑键 Bb4 / G#4 / F#5）
            Add(E5, 0.5f, A4); Add(F5, 0.5f); Add(E5, 0.5f); Add(D5, 0.5f);
            Add(C5, 1.5f, F4); Add(A4, 0.5f);
            Add(D5, 0.5f, D4); Add(E5, 0.5f); Add(D5, 0.5f); Add(C5, 0.5f);
            Add(B4, 1.5f, E4); Add(Gs4, 0.5f);

            Add(E5, 0.5f, A4); Add(F5, 0.5f); Add(G5, 0.5f); Add(A5, 0.5f);
            Add(G5, 1f, C4); Add(F5, 0.5f); Add(E5, 0.5f);
            Add(D5, 0.5f, F4); Add(E5, 0.5f); Add(F5, 0.5f); Add(D5, 0.5f);
            Add(E5, 2f, E4);

            Add(A5, 0.5f, A4); Add(G5, 0.5f); Add(Fs5, 0.5f); Add(G5, 0.5f);
            Add(F5, 0.5f, D4); Add(E5, 0.5f); Add(D5, 0.5f); Add(E5, 0.5f);
            Add(C5, 0.5f, F4); Add(B4, 0.5f); Add(A4, 0.5f); Add(Bb4, 0.5f);
            Add(B4, 1f, E4); Add(E5, 1f);
            Add(A5, 2.5f, A4);

            var chords = new List<BackingChord>
            {
                new BackingChord(57, true),  // Am
                new BackingChord(53, false), // F
                new BackingChord(50, true),  // Dm
                new BackingChord(52, false)  // E
            };
            return new PianoSong("mariage", "梦中的婚礼 (进阶精选)", "★★★ 进阶", bpm, notes, chords, beatsPerBar: 4);
        }
    }
}
