using System.Collections.Generic;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// HVR 空间钢琴主协调器：只负责组装各独立模块、调度快捷键与舞台位姿重居中。
    /// </summary>
    public sealed class AppController : MonoBehaviour
    {
        private PianoAudioSynth _synth;
        private PianoBackingBand _backingBand;
        private PianoKeyboardInput _keyboardInput;
        private PianoStageEnvironment _stageEnv;
        private PianoKeyboardView _keyboardView;
        private PianoVisualEffects _vfx;
        private PianoWaterfallEngine _waterfall;
        private PianoHudView _hudView;
        private PianoVoiceController _voiceController;
        private Transform _pianoStageRoot;
        private Camera _mainCamera;

        private readonly SortedSet<int> _activeNotes = new SortedSet<int>();
        private float _pianoDistance = 0.96f;
        private float _pianoHeightOffset = -0.28f; // 宽幅 1.09m 大钢琴舒适环绕视野

        public PianoAudioSynth Synth => _synth;
        public PianoBackingBand BackingBand => _backingBand;
        public PianoKeyboardInput KeyboardInput => _keyboardInput;
        public PianoKeyboardView KeyboardView => _keyboardView;
        public PianoWaterfallEngine Waterfall => _waterfall;
        public PianoVoiceController VoiceController => _voiceController;

        private void Start()
        {
            HvrUnifiedInputManager.SuppressKeyboardSelect = true;
            _mainCamera = Camera.main;
            InitializeModules();
            RecenterStageToHead();
        }

        public void InitializeModules()
        {
            if (_pianoStageRoot != null) return;

            // 1. 暗夜星空音乐厅环境
            var envGo = new GameObject("PianoStageEnvironment");
            envGo.transform.SetParent(transform, false);
            _stageEnv = envGo.AddComponent<PianoStageEnvironment>();
            _stageEnv.BuildEnvironment();

            // 2. 可重居中的钢琴舞台根节点
            var stageGo = new GameObject("PianoStageRoot");
            stageGo.transform.SetParent(transform, false);
            _pianoStageRoot = stageGo.transform;

            // 3. 实时 24 复音钢琴音频引擎 + 实时伴奏乐队（弦乐垫音 + 贝斯 + 轻鼓点）
            var synthGo = new GameObject("PianoAudioSynth");
            synthGo.transform.SetParent(_pianoStageRoot, false);
            _synth = synthGo.AddComponent<PianoAudioSynth>();

            var backingGo = new GameObject("PianoBackingBand");
            backingGo.transform.SetParent(_pianoStageRoot, false);
            _backingBand = backingGo.AddComponent<PianoBackingBand>();

            // 4. 机械键盘输入映射
            var inputGo = new GameObject("PianoKeyboardInput");
            inputGo.transform.SetParent(_pianoStageRoot, false);
            _keyboardInput = inputGo.AddComponent<PianoKeyboardInput>();

            // 5. 3D 36 键宽幅钢琴键床 + 粒子与均衡器动效
            var kbGo = new GameObject("PianoKeyboard3D");
            kbGo.transform.SetParent(_pianoStageRoot, false);
            // 微微向玩家倾斜 18°，让白键与黑键键帽字母在 CV10 甜区中全部一览无余
            kbGo.transform.localRotation = Quaternion.Euler(-18f, 0f, 0f);
            _keyboardView = kbGo.AddComponent<PianoKeyboardView>();
            _keyboardView.BuildKeyboard(_keyboardInput.BaseMidi, _keyboardInput.LayoutMode);

            var vfxGo = new GameObject("PianoVisualEffects");
            vfxGo.transform.SetParent(_pianoStageRoot, false);
            _vfx = vfxGo.AddComponent<PianoVisualEffects>();
            _vfx.Initialize(kbGo.transform, _keyboardView.TotalWidth, _keyboardView.HitLineY, _keyboardView.HitLineZ);

            // 6. 3D 音符瀑布流与判定引擎
            var wfGo = new GameObject("PianoWaterfallEngine");
            wfGo.transform.SetParent(_pianoStageRoot, false);
            _waterfall = wfGo.AddComponent<PianoWaterfallEngine>();
            _waterfall.Initialize(_keyboardView, _synth, _backingBand);
            _waterfall.OnNoteHitFeedback += HandleWaterfallHitFeedback;

            // 7. 空间 HUD + 伴随式语音助手
            var hudGo = new GameObject("PianoHudView");
            _hudView = hudGo.AddComponent<PianoHudView>();
            _hudView.BuildHud(_pianoStageRoot);

            var voiceGo = new GameObject("PianoVoiceController");
            voiceGo.transform.SetParent(transform, false);
            _voiceController = voiceGo.AddComponent<PianoVoiceController>();
            _voiceController.Initialize(this);

            // 绑定输入事件
            _keyboardInput.OnNotePressed += HandleNotePressed;
            _keyboardInput.OnNoteReleased += HandleNoteReleased;
            _keyboardInput.OnSustainChanged += HandleSustainChanged;
            _keyboardInput.OnOctaveShiftChanged += HandleOctaveShiftChanged;
            _keyboardInput.OnLayoutModeChanged += HandleLayoutModeChanged;
        }

        private void OnDestroy()
        {
            HvrUnifiedInputManager.SuppressKeyboardSelect = false;
            if (_waterfall != null)
            {
                _waterfall.OnNoteHitFeedback -= HandleWaterfallHitFeedback;
            }
            if (_keyboardInput != null)
            {
                _keyboardInput.OnNotePressed -= HandleNotePressed;
                _keyboardInput.OnNoteReleased -= HandleNoteReleased;
                _keyboardInput.OnSustainChanged -= HandleSustainChanged;
                _keyboardInput.OnOctaveShiftChanged -= HandleOctaveShiftChanged;
                _keyboardInput.OnLayoutModeChanged -= HandleLayoutModeChanged;
            }
        }

        private void Update()
        {
            if (_keyboardInput == null) return;

            _keyboardInput.PollKeyboard();
            HandleControlShortcuts();
            _hudView?.Refresh(_waterfall, _keyboardInput, _activeNotes, _backingBand != null && _backingBand.BackingEnabled);
        }

        private void HandleNotePressed(int midiNote, float velocity)
        {
            _activeNotes.Add(midiNote);
            _synth?.NoteOn(midiNote, velocity);
            _keyboardView?.SetKeyPressed(midiNote, true);
            _waterfall?.NotifyPlayerKeyPressed(midiNote);

            if (_keyboardView != null && _keyboardView.TryGetKeyByMidi(midiNote, out PianoKeyVisual keyVis))
            {
                _vfx?.TriggerKeyImpact(keyVis.TopCenterLocal, keyVis.PressedColor, 0.85f, keyVis.WhiteColumnIndex);
                _keyboardView.PulseHitRail(keyVis.PressedColor, 0.72f);
                _stageEnv?.PulseStage(0.45f, keyVis.PressedColor);
                _hudView?.PulseImpact(keyVis.PressedColor, 0.45f);
            }
        }

        private void HandleWaterfallHitFeedback(int midiNote, float intensity, Color color, bool isPerfect)
        {
            if (_keyboardView != null && _keyboardView.TryGetKeyByMidi(midiNote, out PianoKeyVisual keyVis))
            {
                _vfx?.TriggerKeyImpact(keyVis.TopCenterLocal, color, intensity, keyVis.WhiteColumnIndex);
                _keyboardView.PulseHitRail(color, isPerfect ? 1.0f : 0.75f);
            }
            _stageEnv?.PulseStage(isPerfect ? 0.92f : 0.60f, color);
            _stageEnv?.SetComboIntensity(_waterfall?.Combo ?? 0);
            _vfx?.SetComboIntensity(_waterfall?.Combo ?? 0);
            _hudView?.PulseImpact(color, isPerfect ? 1.15f : 0.75f);
        }

        private void HandleNoteReleased(int midiNote)
        {
            _activeNotes.Remove(midiNote);
            _synth?.NoteOff(midiNote);
            _keyboardView?.SetKeyPressed(midiNote, false);
        }

        private void HandleSustainChanged(bool held)
        {
            _synth?.SetSustainPedal(held);
        }

        private void HandleOctaveShiftChanged(int shift)
        {
            _activeNotes.Clear();
            _synth?.AllNotesOff();
            _keyboardView?.SetBaseMidi(_keyboardInput.BaseMidi);
        }

        private void HandleLayoutModeChanged(PianoKeyLayoutMode mode)
        {
            _activeNotes.Clear();
            _synth?.AllNotesOff();
            _keyboardView?.RefreshKeycapLabels(mode);
        }

        private void HandleControlShortcuts()
        {
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            {
                _waterfall?.TogglePlayPause();
            }
            else if (Input.GetKeyDown(KeyCode.Tab))
            {
                _waterfall?.CycleMode();
            }
            else if (Input.GetKeyDown(KeyCode.LeftArrow))
            {
                _waterfall?.SelectSong(_waterfall.SongIndex - 1, autoStart: _waterfall.IsPlaying);
            }
            else if (Input.GetKeyDown(KeyCode.RightArrow))
            {
                _waterfall?.SelectSong(_waterfall.SongIndex + 1, autoStart: _waterfall.IsPlaying);
            }
            else if (Input.GetKeyDown(KeyCode.LeftBracket) || Input.GetKeyDown(KeyCode.KeypadMinus))
            {
                _waterfall?.AdjustSpeed(-0.1f);
                _hudView?.PulseImpact(new Color(0.45f, 0.90f, 1.0f), 0.7f);
            }
            else if (Input.GetKeyDown(KeyCode.RightBracket) || Input.GetKeyDown(KeyCode.KeypadPlus))
            {
                _waterfall?.AdjustSpeed(0.1f);
                _hudView?.PulseImpact(new Color(0.45f, 0.90f, 1.0f), 0.7f);
            }
            else if (Input.GetKeyDown(KeyCode.F8))
            {
                _backingBand?.ToggleEnabled();
                _hudView?.PulseImpact(new Color(0.75f, 0.55f, 1.0f), 0.7f);
            }
            else if (Input.GetKeyDown(KeyCode.F9))
            {
                _waterfall?.ToggleAutoDemo();
            }
            else if (Input.GetKeyDown(KeyCode.F5) || Input.GetMouseButtonDown(2))
            {
                RecenterStageToHead();
            }
            else if (Input.GetKeyDown(KeyCode.UpArrow))
            {
                _pianoHeightOffset = Mathf.Clamp(_pianoHeightOffset + 0.04f, -0.60f, 0.15f);
                RecenterStageToHead();
            }
            else if (Input.GetKeyDown(KeyCode.DownArrow))
            {
                _pianoHeightOffset = Mathf.Clamp(_pianoHeightOffset - 0.04f, -0.60f, 0.15f);
                RecenterStageToHead();
            }
            else if (Input.GetKeyDown(KeyCode.PageUp))
            {
                _pianoDistance = Mathf.Clamp(_pianoDistance + 0.06f, 0.45f, 1.35f);
                RecenterStageToHead();
            }
            else if (Input.GetKeyDown(KeyCode.PageDown))
            {
                _pianoDistance = Mathf.Clamp(_pianoDistance - 0.06f, 0.45f, 1.35f);
                RecenterStageToHead();
            }
            else if (Input.GetKeyDown(KeyCode.Home) || Input.GetKeyDown(KeyCode.Escape))
            {
                Application.Quit();
            }
        }

        public void RecenterStageToHead()
        {
            if (_pianoStageRoot == null) return;
            if (_mainCamera == null) _mainCamera = Camera.main;

            if (_mainCamera == null)
            {
                _pianoStageRoot.position = new Vector3(0f, 0.91f, _pianoDistance);
                _pianoStageRoot.rotation = Quaternion.identity;
                return;
            }

            Vector3 forward = _mainCamera.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 1e-4f) forward = Vector3.forward;
            forward.Normalize();

            Vector3 eyePos = _mainCamera.transform.position;
            _pianoStageRoot.position = eyePos + forward * _pianoDistance + Vector3.up * _pianoHeightOffset;
            _pianoStageRoot.rotation = Quaternion.LookRotation(forward, Vector3.up);
        }
    }
}
