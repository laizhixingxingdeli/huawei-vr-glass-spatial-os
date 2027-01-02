using System.Collections.Generic;
using HvrGlass.Core;
using UnityEngine;

namespace HvrApps.VrPiano
{
    public enum PianoPlayMode
    {
        FreePlay = 0,
        RhythmGame = 1,
        WaitPractice = 2
    }

    public sealed class PianoWaterfallEngine : MonoBehaviour
    {
        private sealed class ActiveNoteBar
        {
            public PianoSongNote Note;
            public GameObject BarGo;
            public Renderer BarRenderer;
            public bool Judged;
            public bool AutoTriggered;
            public bool AutoReleased;
        }

        private const float LookAheadSec = 2.4f;
        private const float HighwayHeight = 0.78f;
        private const float PerfectWindowSec = 0.090f;
        private const float GoodWindowSec = 0.175f;
        private const float MissPastSec = 0.195f;

        private readonly List<ActiveNoteBar> _bars = new List<ActiveNoteBar>(64);
        private PianoKeyboardView _keyboard;
        private PianoAudioSynth _synth;
        private PianoBackingBand _backingBand;
        private IReadOnlyList<PianoSong> _songs;
        private Transform _highwayRoot;

        private int _songIndex;
        private int _nextSpawnIndex;
        private float _songTime;
        private float _speedMultiplier = 1.0f;
        private bool _isPlaying;
        private bool _autoDemo;
        private bool _waitingForKey;

        public event System.Action<int, float, Color, bool> OnNoteHitFeedback;

        public PianoPlayMode Mode { get; private set; } = PianoPlayMode.RhythmGame;
        public PianoSong CurrentSong => _songs != null && _songs.Count > 0 ? _songs[_songIndex] : null;
        public int SongIndex => _songIndex;
        public int SongCount => _songs?.Count ?? 0;
        public bool IsPlaying => _isPlaying;
        public bool AutoDemo => _autoDemo;
        public bool IsWaitingForKey => _waitingForKey;
        public float SpeedMultiplier => _speedMultiplier;
        public float SongTime => _songTime;

        public int Score { get; private set; }
        public int Combo { get; private set; }
        public int MaxCombo { get; private set; }
        public int PerfectCount { get; private set; }
        public int GoodCount { get; private set; }
        public int MissCount { get; private set; }
        public string LastJudgement { get; private set; } = "按 Enter 开始演奏";
        public Color LastJudgementColor { get; private set; } = new Color(0.65f, 0.85f, 1.0f);
        public float JudgementFlashTimer { get; private set; }

        public float AccuracyPercent
        {
            get
            {
                int total = PerfectCount + GoodCount + MissCount;
                if (total == 0) return 100f;
                return ((PerfectCount + GoodCount * 0.65f) / total) * 100f;
            }
        }

        public void Initialize(PianoKeyboardView keyboard, PianoAudioSynth synth, PianoBackingBand backingBand = null)
        {
            _keyboard = keyboard;
            _synth = synth;
            _backingBand = backingBand;
            _songs = PianoSongLibrary.GetAllSongs();

            if (_highwayRoot == null)
            {
                var rootGo = new GameObject("NoteHighwayRoot");
                rootGo.transform.SetParent(keyboard.transform, false);
                // 向后仰 +20°（远离玩家、伸向星空深处），与键盘倾角抵消后形成自然的透视瀑布流
                rootGo.transform.localPosition = new Vector3(0f, keyboard.HitLineY, keyboard.HitLineZ);
                rootGo.transform.localRotation = Quaternion.Euler(20f, 0f, 0f);
                _highwayRoot = rootGo.transform;

                BuildHighwayBackdrop(keyboard.TotalWidth);
            }

            SelectSong(0, autoStart: false);
        }

        public void CycleMode()
        {
            Mode = (PianoPlayMode)(((int)Mode + 1) % 3);
            if (Mode == PianoPlayMode.FreePlay)
            {
                StopSong();
                LastJudgement = "自由演奏模式 · 尽情即兴";
                LastJudgementColor = new Color(0.45f, 0.92f, 1.0f);
            }
            else if (Mode == PianoPlayMode.RhythmGame)
            {
                LastJudgement = "节奏打歌模式 · Enter 开始";
                LastJudgementColor = new Color(1.0f, 0.84f, 0.30f);
            }
            else
            {
                LastJudgement = "练琴等待模式 · 落键等你按对";
                LastJudgementColor = new Color(0.45f, 1.0f, 0.68f);
            }
        }

        public void SetMode(PianoPlayMode mode)
        {
            Mode = mode;
            if (mode == PianoPlayMode.FreePlay)
            {
                StopSong();
            }
        }

        public void ToggleAutoDemo()
        {
            _autoDemo = !_autoDemo;
            if (_autoDemo)
            {
                if (Mode == PianoPlayMode.FreePlay) Mode = PianoPlayMode.RhythmGame;
                if (!_isPlaying) StartSong();
                LastJudgement = "自动演示中 (F9 关闭)";
                LastJudgementColor = new Color(0.75f, 0.58f, 1.0f);
            }
            else
            {
                _synth?.AllNotesOff();
                ReleaseAllAutoVisuals();
                LastJudgement = "已退出自动演示";
                LastJudgementColor = new Color(0.72f, 0.82f, 0.95f);
            }
        }

        public void SetSpeed(float multiplier)
        {
            _speedMultiplier = Mathf.Clamp(Mathf.Round(multiplier * 10f) / 10f, 0.5f, 1.5f);
            LastJudgement = $"倍速：{_speedMultiplier:0.0}x  ([ 减速 / ] 加速)";
            LastJudgementColor = new Color(0.50f, 0.92f, 1.0f);
            JudgementFlashTimer = 0.25f;
        }

        public void AdjustSpeed(float delta)
        {
            SetSpeed(_speedMultiplier + delta);
        }

        public void SelectSong(int index, bool autoStart = false)
        {
            if (_songs == null || _songs.Count == 0) return;
            _songIndex = ((index % _songs.Count) + _songs.Count) % _songs.Count;
            StopSong();
            LastJudgement = $"已选曲：{CurrentSong.Title}";
            LastJudgementColor = new Color(0.68f, 0.88f, 1.0f);
            if (autoStart && Mode != PianoPlayMode.FreePlay)
            {
                StartSong();
            }
        }

        public void TogglePlayPause()
        {
            if (Mode == PianoPlayMode.FreePlay)
            {
                Mode = PianoPlayMode.RhythmGame;
            }

            if (_isPlaying)
            {
                _isPlaying = false;
                _synth?.AllNotesOff();
                _backingBand?.StopBacking();
                LastJudgement = "已暂停 (Enter 继续)";
                LastJudgementColor = new Color(0.85f, 0.88f, 0.95f);
            }
            else
            {
                if (CurrentSong != null && (_songTime <= 0.01f || _songTime >= CurrentSong.TotalDurationSec))
                {
                    StartSong();
                }
                else
                {
                    _isPlaying = true;
                    LastJudgement = "继续演奏";
                    LastJudgementColor = new Color(0.45f, 0.95f, 0.72f);
                }
            }
        }

        public void StartSong()
        {
            ClearBars();
            Score = 0;
            Combo = 0;
            MaxCombo = 0;
            PerfectCount = 0;
            GoodCount = 0;
            MissCount = 0;
            _songTime = 0f;
            _nextSpawnIndex = 0;
            _waitingForKey = false;
            _isPlaying = true;
            _keyboard?.ClearAllGuideLights();
            LastJudgement = "准备演奏...";
            LastJudgementColor = new Color(0.45f, 0.95f, 1.0f);
        }

        public void StopSong()
        {
            _isPlaying = false;
            _waitingForKey = false;
            _songTime = 0f;
            _nextSpawnIndex = 0;
            ClearBars();
            _keyboard?.ClearAllGuideLights();
            _synth?.AllNotesOff();
            _backingBand?.StopBacking();
        }

        /// <summary>
        /// 玩家按下某个机械键盘琴键时调用，判定是否命中即将落下的音符。
        /// </summary>
        public void NotifyPlayerKeyPressed(int midiNote)
        {
            if (!_isPlaying || Mode == PianoPlayMode.FreePlay || _autoDemo) return;

            ActiveNoteBar best = null;
            float bestAbsDelta = float.MaxValue;
            float window = Mode == PianoPlayMode.WaitPractice ? 0.35f : GoodWindowSec;

            for (int i = 0; i < _bars.Count; i++)
            {
                ActiveNoteBar bar = _bars[i];
                if (bar.Judged || bar.Note.MidiNote != midiNote) continue;
                float absDelta = Mathf.Abs(bar.Note.TimeSec - _songTime);
                if (absDelta <= window && absDelta < bestAbsDelta)
                {
                    best = bar;
                    bestAbsDelta = absDelta;
                }
            }

            if (best == null) return;

            best.Judged = true;
            if (best.BarRenderer != null)
            {
                best.BarRenderer.material.color = new Color(1.0f, 0.96f, 0.72f, 0.95f);
            }

            if (Mode == PianoPlayMode.WaitPractice || bestAbsDelta <= PerfectWindowSec)
            {
                PerfectCount++;
                Combo++;
                if (Combo > MaxCombo) MaxCombo = Combo;
                Score += 300 + Mathf.Min(Combo * 10, 200);
                LastJudgement = Combo >= 5 ? $"PERFECT!  {Combo} 连击" : "PERFECT!";
                LastJudgementColor = new Color(1.0f, 0.85f, 0.24f);
                JudgementFlashTimer = 0.35f;
                _keyboard?.TriggerHitFlash(midiNote, 1.0f);
                OnNoteHitFeedback?.Invoke(midiNote, 1.35f, new Color(1.0f, 0.86f, 0.25f, 1f), true);
            }
            else
            {
                GoodCount++;
                Combo++;
                if (Combo > MaxCombo) MaxCombo = Combo;
                Score += 150 + Mathf.Min(Combo * 5, 100);
                LastJudgement = "GOOD";
                LastJudgementColor = new Color(0.32f, 0.92f, 1.0f);
                JudgementFlashTimer = 0.28f;
                _keyboard?.TriggerHitFlash(midiNote, 0.65f);
                OnNoteHitFeedback?.Invoke(midiNote, 0.92f, new Color(0.32f, 0.92f, 1.0f, 1f), false);
            }
        }

        private void Update()
        {
            if (JudgementFlashTimer > 0f)
            {
                JudgementFlashTimer = Mathf.Max(0f, JudgementFlashTimer - Time.deltaTime);
            }

            if (!_isPlaying || CurrentSong == null || Mode == PianoPlayMode.FreePlay)
            {
                _backingBand?.StopBacking();
                return;
            }

            // 练琴等待模式：若有未按下的音符已落到判定线，暂停时间流动并高亮目标键提示玩家
            _waitingForKey = false;
            _keyboard?.ClearAllGuideLights();
            if (Mode == PianoPlayMode.WaitPractice && !_autoDemo)
            {
                for (int i = 0; i < _bars.Count; i++)
                {
                    ActiveNoteBar bar = _bars[i];
                    if (!bar.Judged && bar.Note.TimeSec <= _songTime + 0.025f)
                    {
                        _waitingForKey = true;
                        _keyboard?.SetGuideLight(bar.Note.MidiNote, true);
                    }
                }
            }

            if (!_waitingForKey)
            {
                _songTime += Time.deltaTime * _speedMultiplier;
            }

            _backingBand?.SyncToSong(CurrentSong, _songTime, _isPlaying && !_waitingForKey);
            SpawnUpcomingNotes();
            UpdateActiveBars();

            if (_songTime >= CurrentSong.TotalDurationSec && _bars.Count == 0)
            {
                _isPlaying = false;
                _autoDemo = false;
                _synth?.AllNotesOff();
                _backingBand?.StopBacking();
                LastJudgement = $"演奏完成！得分 {Score} · 准确率 {AccuracyPercent:F0}%";
                LastJudgementColor = new Color(1.0f, 0.88f, 0.35f);
            }
        }

        private void SpawnUpcomingNotes()
        {
            IReadOnlyList<PianoSongNote> notes = CurrentSong.Notes;
            float spawnHorizon = _songTime + LookAheadSec;

            while (_nextSpawnIndex < notes.Count && notes[_nextSpawnIndex].TimeSec <= spawnHorizon)
            {
                PianoSongNote note = notes[_nextSpawnIndex++];
                if (_keyboard == null || !_keyboard.TryGetKeyByMidi(note.MidiNote, out PianoKeyVisual keyVis))
                {
                    continue;
                }

                float barHeight = Mathf.Max(0.032f, (note.DurationSec / LookAheadSec) * HighwayHeight);
                float barWidth = keyVis.KeyWidth * 0.84f;

                GameObject barGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
                barGo.name = $"NoteBar_{note.MidiNote}";
                barGo.transform.SetParent(_highwayRoot, false);
                barGo.transform.localScale = new Vector3(barWidth, barHeight, 0.012f);

                Collider col = barGo.GetComponent<Collider>();
                if (col != null) Destroy(col);

                Color baseColor = keyVis.IsBlack
                    ? new Color(0.76f, 0.44f, 1.0f, 0.92f)
                    : (keyVis.SemitoneOffset < 12
                        ? new Color(0.18f, 0.80f, 1.0f, 0.90f)
                        : (keyVis.SemitoneOffset < 24
                            ? new Color(0.28f, 0.94f, 0.68f, 0.90f)
                            : new Color(1.0f, 0.78f, 0.24f, 0.90f)));

                Renderer rend = barGo.GetComponent<Renderer>();
                if (rend != null)
                {
                    rend.material = HvrShaderUtils.CreateUnlitTransparentMaterial("NoteBarMat", baseColor);
                    rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    rend.receiveShadows = false;
                }

                _bars.Add(new ActiveNoteBar
                {
                    Note = note,
                    BarGo = barGo,
                    BarRenderer = rend
                });
            }
        }

        private void UpdateActiveBars()
        {
            for (int i = _bars.Count - 1; i >= 0; i--)
            {
                ActiveNoteBar bar = _bars[i];
                if (_keyboard == null || !_keyboard.TryGetKeyByMidi(bar.Note.MidiNote, out PianoKeyVisual keyVis))
                {
                    DestroyBarAt(i);
                    continue;
                }

                float timeToHit = bar.Note.TimeSec - _songTime;
                float barHeight = bar.BarGo.transform.localScale.y;
                float bottomY = (timeToHit / LookAheadSec) * HighwayHeight;
                float centerY = bottomY + barHeight * 0.5f;

                bar.BarGo.transform.localPosition = new Vector3(keyVis.TopCenterLocal.x, centerY, 0.004f);

                // 临近判定线时点亮目标键导引微光
                if (!bar.Judged && timeToHit <= 0.28f && timeToHit >= -0.05f)
                {
                    _keyboard.SetGuideLight(bar.Note.MidiNote, true);
                }

                // 自动演示模式：到点自动按琴键发声并触发完整星火/舞台律动反馈
                if (_autoDemo)
                {
                    if (!bar.AutoTriggered && _songTime >= bar.Note.TimeSec)
                    {
                        bar.AutoTriggered = true;
                        bar.Judged = true;
                        _synth?.NoteOn(bar.Note.MidiNote, 0.84f);
                        _keyboard.SetKeyPressed(bar.Note.MidiNote, true);
                        _keyboard.TriggerHitFlash(bar.Note.MidiNote, 0.95f);
                        OnNoteHitFeedback?.Invoke(bar.Note.MidiNote, 1.15f, keyVis.PressedColor, true);
                    }
                    if (bar.AutoTriggered && !bar.AutoReleased && _songTime >= bar.Note.TimeSec + bar.Note.DurationSec)
                    {
                        bar.AutoReleased = true;
                        _synth?.NoteOff(bar.Note.MidiNote);
                        _keyboard.SetKeyPressed(bar.Note.MidiNote, false);
                    }
                }
                else if (Mode == PianoPlayMode.RhythmGame && !bar.Judged && _songTime > bar.Note.TimeSec + MissPastSec)
                {
                    bar.Judged = true;
                    MissCount++;
                    Combo = 0;
                    LastJudgement = "MISS";
                    LastJudgementColor = new Color(1.0f, 0.36f, 0.42f);
                    JudgementFlashTimer = 0.25f;
                    if (bar.BarRenderer != null)
                    {
                        bar.BarRenderer.material.color = new Color(0.45f, 0.18f, 0.22f, 0.45f);
                    }
                }

                if (_songTime > bar.Note.TimeSec + bar.Note.DurationSec + 0.30f)
                {
                    if (bar.AutoTriggered && !bar.AutoReleased)
                    {
                        _synth?.NoteOff(bar.Note.MidiNote);
                        _keyboard.SetKeyPressed(bar.Note.MidiNote, false);
                    }
                    DestroyBarAt(i);
                }
            }
        }

        private void BuildHighwayBackdrop(float totalWidth)
        {
            GameObject back = GameObject.CreatePrimitive(PrimitiveType.Quad);
            back.name = "HighwayBackdrop";
            back.transform.SetParent(_highwayRoot, false);
            back.transform.localPosition = new Vector3(0f, HighwayHeight * 0.5f, 0.015f);
            back.transform.localScale = new Vector3(totalWidth + 0.05f, HighwayHeight, 1f);
            Collider col = back.GetComponent<Collider>();
            if (col != null)
            {
                if (Application.isPlaying) Destroy(col);
                else DestroyImmediate(col);
            }
            Renderer r = back.GetComponent<Renderer>();
            if (r != null)
            {
                r.sharedMaterial = HvrShaderUtils.CreateUnlitTransparentMaterial(
                    "HighwayBgMat",
                    new Color(0.025f, 0.045f, 0.095f, 0.52f));
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }

            // 三八度柔和竖向分区引导线（清晰区分 Z-M / A-J / Q-U 三区）
            float thirdW = totalWidth / 3f;
            float[] dividerXs = { -thirdW * 0.5f, thirdW * 0.5f };
            for (int i = 0; i < dividerXs.Length; i++)
            {
                GameObject div = GameObject.CreatePrimitive(PrimitiveType.Quad);
                div.name = $"OctaveDivider_{i}";
                div.transform.SetParent(_highwayRoot, false);
                div.transform.localPosition = new Vector3(dividerXs[i], HighwayHeight * 0.5f, 0.012f);
                div.transform.localScale = new Vector3(0.004f, HighwayHeight, 1f);
                Collider dc = div.GetComponent<Collider>();
                if (dc != null)
                {
                    if (Application.isPlaying) Destroy(dc);
                    else DestroyImmediate(dc);
                }
                Renderer dr = div.GetComponent<Renderer>();
                if (dr != null)
                {
                    dr.sharedMaterial = HvrShaderUtils.CreateUnlitTransparentMaterial(
                        $"OctDivMat_{i}",
                        new Color(0.45f, 0.80f, 1.0f, 0.36f));
                    dr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                }
            }
        }

        private void ReleaseAllAutoVisuals()
        {
            for (int i = 0; i < _bars.Count; i++)
            {
                if (_bars[i].AutoTriggered && !_bars[i].AutoReleased)
                {
                    _bars[i].AutoReleased = true;
                    _keyboard?.SetKeyPressed(_bars[i].Note.MidiNote, false);
                }
            }
        }

        private void DestroyBarAt(int idx)
        {
            if (_bars[idx].BarGo != null)
            {
                if (Application.isPlaying) Destroy(_bars[idx].BarGo);
                else DestroyImmediate(_bars[idx].BarGo);
            }
            _bars.RemoveAt(idx);
        }

        private void ClearBars()
        {
            for (int i = _bars.Count - 1; i >= 0; i--)
            {
                DestroyBarAt(i);
            }
        }
    }
}
