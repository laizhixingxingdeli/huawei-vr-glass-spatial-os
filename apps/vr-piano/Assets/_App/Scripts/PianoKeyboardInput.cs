using System;
using System.Collections.Generic;
using UnityEngine;

namespace HvrApps.VrPiano
{
    public readonly struct PianoKeyMapping
    {
        public readonly KeyCode Key;
        public readonly int SemitoneOffset; // 0..24 relative to BaseMidi (default C4=60)
        public readonly string KeycapLabel;

        public PianoKeyMapping(KeyCode key, int semitoneOffset, string keycapLabel)
        {
            Key = key;
            SemitoneOffset = semitoneOffset;
            KeycapLabel = keycapLabel;
        }
    }

    /// <summary>
    /// 机械键盘两八度 + 顶 C（25 键）零延迟全键无冲输入映射。
    /// 下排 Z~M / S D G H J 对应低八度 C4..B4，上排 Q~I / 2 3 5 6 7 对应高八度 C5..C6。
    /// Space 为延音踏板，- / = 为全局升降八度。
    /// </summary>
    public sealed class PianoKeyboardInput : MonoBehaviour
    {
        public const int DefaultBaseMidi = 60; // C4
        public const int KeyCount = 25;        // C4..C6 inclusive

        public static readonly PianoKeyMapping[] DefaultMappings =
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

            // Upper octave: C5 (12) .. C6 (24)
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
            new PianoKeyMapping(KeyCode.I, 24, "I")
        };

        private static readonly string[] NoteNames =
        {
            "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"
        };

        private readonly Dictionary<KeyCode, int> _heldMidiByKey = new Dictionary<KeyCode, int>(32);
        private int _octaveShift; // -1, 0, +1
        private bool _sustainHeld;

        public int OctaveShift => _octaveShift;
        public int BaseMidi => DefaultBaseMidi + _octaveShift * 12;
        public bool SustainHeld => _sustainHeld;

        public event Action<int, float> OnNotePressed;
        public event Action<int> OnNoteReleased;
        public event Action<bool> OnSustainChanged;
        public event Action<int> OnOctaveShiftChanged;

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

        public static string GetKeycapLabelForOffset(int semitoneOffset)
        {
            for (int i = 0; i < DefaultMappings.Length; i++)
            {
                if (DefaultMappings[i].SemitoneOffset == semitoneOffset)
                {
                    return DefaultMappings[i].KeycapLabel;
                }
            }
            return string.Empty;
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

            int baseMidi = BaseMidi;
            for (int i = 0; i < DefaultMappings.Length; i++)
            {
                PianoKeyMapping map = DefaultMappings[i];
                if (Input.GetKeyDown(map.Key))
                {
                    int midi = baseMidi + map.SemitoneOffset;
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
