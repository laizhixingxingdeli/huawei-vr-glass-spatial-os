using System;
using System.Collections.Generic;
using UnityEngine;

namespace HvrApps.VrPiano
{
    public enum PianoKeyLayoutMode
    {
        /// <summary>三排纯白键（类似自由钢琴 / 原神琴）：Z-M 低八度、A-J 中八度、Q-U 高八度，按住 Shift 升半音弹黑键。</summary>
        ThreeRowWhite = 0,

        /// <summary>DAW 标准黑白键物理对齐：Z-M + SDGHJ 低八度，Q-I + 23567 高八度。</summary>
        DawChromatic = 1
    }

    public readonly struct PianoKeyMapping
    {
        public readonly KeyCode Key;
        public readonly int SemitoneOffset; // 0..35 relative to BaseMidi (default C4=60)
        public readonly string KeycapLabel;
        public readonly bool SupportsShiftSharp;

        public PianoKeyMapping(KeyCode key, int semitoneOffset, string keycapLabel, bool supportsShiftSharp = false)
        {
            Key = key;
            SemitoneOffset = semitoneOffset;
            KeycapLabel = keycapLabel;
            SupportsShiftSharp = supportsShiftSharp;
        }
    }

    /// <summary>
    /// 机械键盘三八度（36 键 C4..B6）零延迟全键无冲输入映射：
    /// - 默认「三排白键」：Z-M (C4..B4) / A-J (C5..B5，踩在 F/J 盲打凸点上) / Q-U (C6..B6)，按住 Shift 升半音弹黑键；
    /// - 按 K 键可随时切回「DAW 黑白键」布局；
    /// - Space 延音踏板，- / = 全局升降八度。
    /// </summary>
    public sealed class PianoKeyboardInput : MonoBehaviour
    {
        public const int DefaultBaseMidi = 60; // C4
        public const int KeyCount = 36;        // 3 full octaves: C4..B6 (21 white + 15 black)

        public static readonly PianoKeyMapping[] ThreeRowWhiteMappings =
        {
            // Low octave C4..B4 (Bottom row Z..M)
            new PianoKeyMapping(KeyCode.Z, 0,  "Z", true),  // C4  (+Shift -> C#4)
            new PianoKeyMapping(KeyCode.X, 2,  "X", true),  // D4  (+Shift -> D#4)
            new PianoKeyMapping(KeyCode.C, 4,  "C", false), // E4
            new PianoKeyMapping(KeyCode.V, 5,  "V", true),  // F4  (+Shift -> F#4)
            new PianoKeyMapping(KeyCode.B, 7,  "B", true),  // G4  (+Shift -> G#4)
            new PianoKeyMapping(KeyCode.N, 9,  "N", true),  // A4  (+Shift -> A#4)
            new PianoKeyMapping(KeyCode.M, 11, "M", false), // B4

            // Mid octave C5..B5 (Home row A..J — aligned with F/J tactile bumps!)
            new PianoKeyMapping(KeyCode.A, 12, "A", true),  // C5
            new PianoKeyMapping(KeyCode.S, 14, "S", true),  // D5
            new PianoKeyMapping(KeyCode.D, 16, "D", false), // E5
            new PianoKeyMapping(KeyCode.F, 17, "F", true),  // F5
            new PianoKeyMapping(KeyCode.G, 19, "G", true),  // G5
            new PianoKeyMapping(KeyCode.H, 21, "H", true),  // A5
            new PianoKeyMapping(KeyCode.J, 23, "J", false), // B5

            // High octave C6..B6 (Top row Q..U)
            new PianoKeyMapping(KeyCode.Q, 24, "Q", true),  // C6
            new PianoKeyMapping(KeyCode.W, 26, "W", true),  // D6
            new PianoKeyMapping(KeyCode.E, 28, "E", false), // E6
            new PianoKeyMapping(KeyCode.R, 29, "R", true),  // F6
            new PianoKeyMapping(KeyCode.T, 31, "T", true),  // G6
            new PianoKeyMapping(KeyCode.Y, 33, "Y", true),  // A6
            new PianoKeyMapping(KeyCode.U, 35, "U", false)  // B6
        };

        public static readonly PianoKeyMapping[] DawChromaticMappings =
        {
            // Lower octave: C4 (0) .. B4 (11)
            new PianoKeyMapping(KeyCode.Z, 0, "Z"),
            new PianoKeyMapping(KeyCode.S, 1, "S"),
            new PianoKeyMapping(KeyCode.X, 2, "X"),
            new PianoKeyMapping(KeyCode.D, 3, "D"),
            new PianoKeyMapping(KeyCode.C, 4, "C"),
            new PianoKeyMapping(KeyCode.V, 5, "V"),
            new PianoKeyMapping(KeyCode.G, 6, "G"),
            new PianoKeyMapping(KeyCode.B, 7, "B"),
            new PianoKeyMapping(KeyCode.H, 8, "H"),
            new PianoKeyMapping(KeyCode.N, 9, "N"),
            new PianoKeyMapping(KeyCode.J, 10, "J"),
            new PianoKeyMapping(KeyCode.M, 11, "M"),

            // Mid/Upper octave: C5 (12) .. E6 (28)
            new PianoKeyMapping(KeyCode.Q, 12, "Q"),
            new PianoKeyMapping(KeyCode.Alpha2, 13, "2"),
            new PianoKeyMapping(KeyCode.W, 14, "W"),
            new PianoKeyMapping(KeyCode.Alpha3, 15, "3"),
            new PianoKeyMapping(KeyCode.E, 16, "E"),
            new PianoKeyMapping(KeyCode.R, 17, "R"),
            new PianoKeyMapping(KeyCode.Alpha5, 18, "5"),
            new PianoKeyMapping(KeyCode.T, 19, "T"),
            new PianoKeyMapping(KeyCode.Alpha6, 20, "6"),
            new PianoKeyMapping(KeyCode.Y, 21, "Y"),
            new PianoKeyMapping(KeyCode.Alpha7, 22, "7"),
            new PianoKeyMapping(KeyCode.U, 23, "U"),
            new PianoKeyMapping(KeyCode.I, 24, "I"),
            new PianoKeyMapping(KeyCode.Alpha9, 25, "9"),
            new PianoKeyMapping(KeyCode.O, 26, "O"),
            new PianoKeyMapping(KeyCode.Alpha0, 27, "0"),
            new PianoKeyMapping(KeyCode.P, 28, "P")
        };

        private static readonly string[] NoteNames =
        {
            "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"
        };

        private readonly Dictionary<KeyCode, int> _heldMidiByKey = new Dictionary<KeyCode, int>(36);
        private PianoKeyLayoutMode _layoutMode = PianoKeyLayoutMode.ThreeRowWhite;
        private int _octaveShift; // -1, 0, +1
        private bool _sustainHeld;

        public PianoKeyLayoutMode LayoutMode => _layoutMode;
        public int OctaveShift => _octaveShift;
        public int BaseMidi => DefaultBaseMidi + _octaveShift * 12;
        public bool SustainHeld => _sustainHeld;

        public event Action<int, float> OnNotePressed;
        public event Action<int> OnNoteReleased;
        public event Action<bool> OnSustainChanged;
        public event Action<int> OnOctaveShiftChanged;
        public event Action<PianoKeyLayoutMode> OnLayoutModeChanged;

        public static bool IsBlackKey(int midiNote)
        {
            int semi = ((midiNote % 12) + 12) % 12;
            return semi == 1 || semi == 3 || semi == 6 || semi == 8 || semi == 10;
        }

        public static string MidiToNoteName(int midiNote)
        {
            int semi = ((midiNote % 12) + 12) % 12;
            int octave = (midiNote / 12) - 1;
            return $"{NoteNames[semi]}{octave}";
        }

        public static string GetKeycapLabelForOffset(int semitoneOffset, PianoKeyLayoutMode mode)
        {
            if (mode == PianoKeyLayoutMode.ThreeRowWhite)
            {
                for (int i = 0; i < ThreeRowWhiteMappings.Length; i++)
                {
                    PianoKeyMapping m = ThreeRowWhiteMappings[i];
                    if (m.SemitoneOffset == semitoneOffset)
                    {
                        return m.KeycapLabel;
                    }
                    if (m.SupportsShiftSharp && m.SemitoneOffset + 1 == semitoneOffset)
                    {
                        return "^" + m.KeycapLabel;
                    }
                }
                return string.Empty;
            }

            for (int i = 0; i < DawChromaticMappings.Length; i++)
            {
                if (DawChromaticMappings[i].SemitoneOffset == semitoneOffset)
                {
                    return DawChromaticMappings[i].KeycapLabel;
                }
            }
            return string.Empty;
        }

        public static string GetLayoutDisplayName(PianoKeyLayoutMode mode)
        {
            return mode == PianoKeyLayoutMode.ThreeRowWhite
                ? "三排白键 (Z-M / A-J / Q-U, Shift黑键)"
                : "DAW黑白键 (Z-M/SDGHJ + Q-P/23567)";
        }

        public void SetLayoutMode(PianoKeyLayoutMode mode)
        {
            if (_layoutMode == mode) return;
            ReleaseAllHeldKeys();
            _layoutMode = mode;
            OnLayoutModeChanged?.Invoke(_layoutMode);
        }

        public void ToggleLayoutMode()
        {
            SetLayoutMode(_layoutMode == PianoKeyLayoutMode.ThreeRowWhite
                ? PianoKeyLayoutMode.DawChromatic
                : PianoKeyLayoutMode.ThreeRowWhite);
        }

        public void SetOctaveShift(int shift)
        {
            int clamped = Mathf.Clamp(shift, -1, 1);
            if (clamped == _octaveShift) return;

            ReleaseAllHeldKeys();
            _octaveShift = clamped;
            OnOctaveShiftChanged?.Invoke(_octaveShift);
        }

        public void ReleaseAllHeldKeys()
        {
            if (_heldMidiByKey.Count == 0) return;

            var released = new List<int>(_heldMidiByKey.Values);
            _heldMidiByKey.Clear();
            for (int i = 0; i < released.Count; i++)
            {
                OnNoteReleased?.Invoke(released[i]);
            }
        }

        public void PollKeyboard()
        {
            if (Input.GetKeyDown(KeyCode.K))
            {
                ToggleLayoutMode();
            }

            if (Input.GetKeyDown(KeyCode.Minus))
            {
                SetOctaveShift(_octaveShift - 1);
            }
            else if (Input.GetKeyDown(KeyCode.Equals))
            {
                SetOctaveShift(_octaveShift + 1);
            }

            bool sustainNow = Input.GetKey(KeyCode.Space);
            if (sustainNow != _sustainHeld)
            {
                _sustainHeld = sustainNow;
                OnSustainChanged?.Invoke(_sustainHeld);
            }

            bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            PianoKeyMapping[] mappings = _layoutMode == PianoKeyLayoutMode.ThreeRowWhite
                ? ThreeRowWhiteMappings
                : DawChromaticMappings;

            int baseMidi = BaseMidi;
            for (int i = 0; i < mappings.Length; i++)
            {
                PianoKeyMapping map = mappings[i];
                if (Input.GetKeyDown(map.Key))
                {
                    int sharp = (_layoutMode == PianoKeyLayoutMode.ThreeRowWhite && map.SupportsShiftSharp && shiftHeld) ? 1 : 0;
                    int midi = baseMidi + map.SemitoneOffset + sharp;
                    _heldMidiByKey[map.Key] = midi;
                    OnNotePressed?.Invoke(midi, 0.88f);
                }
                else if (Input.GetKeyUp(map.Key))
                {
                    if (_heldMidiByKey.TryGetValue(map.Key, out int midi))
                    {
                        _heldMidiByKey.Remove(map.Key);
                        OnNoteReleased?.Invoke(midi);
                    }
                }
            }
        }
    }
}
