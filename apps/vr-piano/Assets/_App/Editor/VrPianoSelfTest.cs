using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace HvrApps.VrPiano.Editor
{
    /// <summary>
    /// VR 空间钢琴冒烟测试：验证主场景生成、25 键钢琴结构、内置曲库范围、实时合成器出声与瀑布流初始化。
    /// </summary>
    public static class VrPianoSelfTest
    {
        private static int _passed;
        private static int _failed;

        [MenuItem("HVR Glass/VR 空间钢琴/2. 运行冒烟测试", false, 52)]
        public static void RunAllTestsInteractive()
        {
            RunAllTestsCore(false);
        }

        public static void RunAllTestsBatchMode()
        {
            RunAllTestsCore(true);
        }

        private static void RunAllTestsCore(bool exitEditorWhenDone)
        {
            _passed = 0;
            _failed = 0;

            try
            {
                TestSceneGeneration();
                TestSongLibraryRange();
                TestRuntimeAssemblyAndSynth();
            }
            catch (Exception ex)
            {
                _failed++;
                Debug.LogError($"[VrPianoSelfTest] 未捕获异常：{ex}");
            }

            Debug.Log($"[VrPianoSelfTest] Summary: {_passed} passed, {_failed} failed");
            if (exitEditorWhenDone)
            {
                EditorApplication.Exit(_failed == 0 ? 0 : 1);
            }
        }

        private static void TestSceneGeneration()
        {
            VrPianoSceneCreator.ConfigureOpenXrForHuaweiVrGlass();
            VrPianoSceneCreator.GenerateVrPianoMainScene();

            AssertTrue(File.Exists(VrPianoSceneCreator.MainScenePath), "VrPianoMain.unity generated");
            AssertTrue(GameObject.Find("[HVR_Bootstrap]") != null, "Scene contains [HVR_Bootstrap]");
            AssertTrue(GameObject.Find("[HVR_PlayerRig]") != null, "Scene contains [HVR_PlayerRig]");
            AssertTrue(GameObject.Find("[VR_SpatialPiano]") != null, "Scene contains [VR_SpatialPiano]");
        }

        private static void TestSongLibraryRange()
        {
            IReadOnlyList<PianoSong> songs = PianoSongLibrary.GetAllSongs();
            AssertTrue(songs.Count >= 6, $"Song library contains {songs.Count} built-in songs");
            AssertTrue(songs[0].Id == "qifengle", "Default song #0 is Qi Feng Le (qifengle)");

            bool allPlayable = true;
            for (int i = 0; i < songs.Count; i++)
            {
                PianoSong song = songs[i];
                AssertTrue(song.Notes.Count >= 16, $"Song '{song.Id}' has {song.Notes.Count} notes");
                for (int n = 0; n < song.Notes.Count; n++)
                {
                    int midi = song.Notes[n].MidiNote;
                    if (midi < PianoKeyboardInput.DefaultBaseMidi ||
                        midi >= PianoKeyboardInput.DefaultBaseMidi + PianoKeyboardInput.KeyCount)
                    {
                        allPlayable = false;
                    }
                }
            }

            AssertTrue(allPlayable, "All built-in song notes lie within playable C4..B6 keyboard range");
        }

        private static void TestRuntimeAssemblyAndSynth()
        {
            var sandbox = new GameObject("VrPianoSelfTestSandbox");
            try
            {
                AppController ctrl = sandbox.AddComponent<AppController>();
                ctrl.InitializeModules();

                AssertTrue(ctrl.KeyboardView != null && ctrl.KeyboardView.KeysByOffset.Count == 36,
                    "3D PianoKeyboardView builds all 36 keys (C4..B6)");
                AssertTrue(PianoKeyboardInput.GetKeycapLabelForOffset(12, PianoKeyLayoutMode.ThreeRowWhite) == "A",
                    "ThreeRowWhite maps C5 to home-row A");
                AssertTrue(PianoKeyboardInput.GetKeycapLabelForOffset(13, PianoKeyLayoutMode.ThreeRowWhite) == "^A",
                    "ThreeRowWhite maps C#5 to Shift+A (^A)");
                AssertTrue(PianoKeyboardInput.GetKeycapLabelForOffset(12, PianoKeyLayoutMode.DawChromatic) == "Q",
                    "DawChromatic maps C5 to Q");
                AssertTrue(ctrl.Waterfall != null && ctrl.Waterfall.SongCount >= 5,
                    "PianoWaterfallEngine initializes with built-in songs");

                // 离线验证 3 音和弦音频块渲染无静音且不削波
                ctrl.Synth.NoteOn(60, 0.9f);
                ctrl.Synth.NoteOn(64, 0.85f);
                ctrl.Synth.NoteOn(67, 0.85f);
                float[] buffer = new float[1024];
                ctrl.Synth.RenderInterleavedStereo(buffer, 2);

                float peak = 0f;
                for (int i = 0; i < buffer.Length; i++)
                {
                    float a = Mathf.Abs(buffer[i]);
                    if (a > peak) peak = a;
                }

                AssertTrue(peak > 0.05f && peak <= 1.0f, $"PianoAudioSynth renders valid stereo chord (peak={peak:F3})");
                ctrl.Synth.AllNotesOff();

                // 验证伴奏乐队（弦乐垫音 + 贝斯 + 轻鼓）能正常随曲目时间合成非静音音频
                AssertTrue(ctrl.BackingBand != null && ctrl.BackingBand.BackingEnabled, "PianoBackingBand initialized and enabled");
                ctrl.BackingBand.SyncToSong(ctrl.Waterfall.CurrentSong, 1.65f, true);
                float[] backingBuf = new float[1024];
                ctrl.BackingBand.RenderInterleavedStereo(backingBuf, 2);
                float backingPeak = 0f;
                for (int i = 0; i < backingBuf.Length; i++)
                {
                    float a = Mathf.Abs(backingBuf[i]);
                    if (a > backingPeak) backingPeak = a;
                }
                AssertTrue(backingPeak > 0.02f && backingPeak <= 1.0f, $"PianoBackingBand renders valid accompaniment (peak={backingPeak:F3})");
                ctrl.BackingBand.StopBacking();

                // 验证空间钢琴语音指令本地直控（倍速、伴奏开关、点歌）
                AssertTrue(ctrl.VoiceController != null, "PianoVoiceController initialized");
                AssertTrue(ctrl.VoiceController.TryHandlePianoLocalCommand("调到0.8倍速") && Mathf.Approximately(ctrl.Waterfall.SpeedMultiplier, 0.8f),
                    "Voice command sets playback speed to 0.8x");
                AssertTrue(ctrl.VoiceController.TryHandlePianoLocalCommand("关闭伴奏") && !ctrl.BackingBand.BackingEnabled,
                    "Voice command disables backing band");
                AssertTrue(ctrl.VoiceController.TryHandlePianoLocalCommand("打开伴奏") && ctrl.BackingBand.BackingEnabled,
                    "Voice command re-enables backing band");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(sandbox);
            }
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (condition)
            {
                _passed++;
                Debug.Log($"[VrPianoSelfTest] [PASS] {message}");
            }
            else
            {
                _failed++;
                Debug.LogError($"[VrPianoSelfTest] [FAIL] {message}");
            }
        }
    }
}
