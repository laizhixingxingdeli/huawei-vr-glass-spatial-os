using System;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.Player;
using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Playback.Adapters;
using HvrGlass.Player.Projection;
using HvrGlass.Player.UI;
using HvrGlass.UI;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HvrApps.VrPlayer.Editor
{
    /// <summary>
    /// VR 视频播放器冒烟测试：只验证「Shader 能加载、关键组件能创建、主界面能打开」。
    /// 可通过 Unity 顶部菜单或 `-batchmode -executeMethod HvrApps.VrPlayer.Editor.VrPlayerSelfTest.RunAllTestsBatchMode` 执行。
    /// 功能是否符合预期由 docs/features/ 功能地图 + 用户实机验收保证，这里不做细粒度单元测试。
    /// </summary>
    public static class VrPlayerSelfTest
    {
        private static int _passed;
        private static int _failed;

        [MenuItem("HVR Glass/VR 视频播放器/3. 运行冒烟测试", false, 47)]
        public static void RunAllTestsInteractive()
        {
            bool ok = RunAllTestsInternal();
            Debug.Log(ok
                ? $"[VrPlayerSelfTest] ALL PASSED ({_passed} assertions)"
                : $"[VrPlayerSelfTest] FAILED ({_passed} passed, {_failed} failed)");
        }

        public static void RunAllTestsBatchMode()
        {
            bool ok = RunAllTestsInternal();
            if (!ok)
            {
                Debug.LogError($"[VrPlayerSelfTest] Batchmode test run FAILED ({_passed} passed, {_failed} failed).");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[VrPlayerSelfTest] Batchmode test run SUCCEEDED ({_passed} assertions passed, 0 failed).");
        }

        private static bool RunAllTestsInternal()
        {
            _passed = 0;
            _failed = 0;

            try
            {
                TestShaders();
                TestFormatDetector();
                TestPlayerUiConstruction();
                TestVoiceIntentParser();
            }
            catch (Exception ex)
            {
                Fail($"Unhandled exception during self-test: {ex}");
            }

            return _failed == 0;
        }

        private static void TestShaders()
        {
            Shader projShader = Resources.Load<Shader>("Shaders/HvrVrVideoProjection");
            AssertTrue(projShader != null && !ShaderUtil.ShaderHasError(projShader), "HvrVrVideoProjection shader loads cleanly");

            Shader stripShader = Resources.Load<Shader>("Shaders/HvrStereoDisparityStrip");
            AssertTrue(stripShader != null && !ShaderUtil.ShaderHasError(stripShader), "HvrStereoDisparityStrip shader loads cleanly");

            string[] sharedShaders =
            {
                "HvrGlass/SpatialGlassUI",
                "HvrGlass/SpatialReticle",
                "HvrGlass/AmbientCinemaDome",
                "HvrGlass/BinocularCalibrationChart"
            };
            bool allShared = true;
            for (int i = 0; i < sharedShaders.Length; i++)
            {
                Shader sh = Shader.Find(sharedShaders[i]);
                if (sh == null || ShaderUtil.ShaderHasError(sh))
                {
                    allShared = false;
                    Debug.LogError($"[FAIL] Shared shader missing or broken: {sharedShaders[i]}");
                }
            }
            AssertTrue(allShared, "All shared Spatial UI shaders load cleanly");
        }

        private static void TestFormatDetector()
        {
            var g = VrVideoFormatDetector.DetectFromPath(@"D:\Movies\Demo_180_SBS.mp4");
            AssertTrue(g.WasDetected && g.Projection == VrProjectionMode.Hemisphere180 && g.Stereo == VrStereoMode.SideBySide,
                "Format detector recognizes _180_SBS filename");
        }

        private static void TestPlayerUiConstruction()
        {
            var sandbox = new GameObject("PlayerSmokeSandbox");
            try
            {
                var rig = sandbox.AddComponent<VrVideoProjectionRig>();
                rig.SetEnvironmentTheme(HvrEnvironmentTheme.DarkCinemaGlow);
                var shell = sandbox.AddComponent<AppController>();
                var ctrl = shell.EnsureSession();
                var snap = ((IHvrControlCenterHost)ctrl).CaptureControlCenterSnapshot();
                AssertTrue(snap.IsPlayerContext, "Thin shell AppController attaches HvrCinemaPlayerController and reports player context");

                var controlBar = sandbox.AddComponent<VrPlayerControlBar>();
                var backend = VrVideoBackendFactory.Create(VrVideoBackendKind.UnityNative, sandbox.transform);
                controlBar.Initialize(backend, rig, ctrl);
                AssertTrue(controlBar.IsHudVisible, "Control bar initializes visible");

                controlBar.OpenSettingsDrawerExplicit();
                bool opened = controlBar.HasOpenDrawer;
                controlBar.CloseDrawers();
                AssertTrue(opened && !controlBar.HasOpenDrawer, "Settings drawer opens and closes");

                controlBar.OpenBrowserDrawerExplicit();
                AssertTrue(controlBar.HasOpenDrawer, "Media browser panel opens");

                controlBar.SetHudVisible(false, false);
                AssertTrue(!controlBar.IsHudVisible && !controlBar.HasOpenDrawer, "Pure cinema mode hides HUD and drawers");
                backend.Dispose();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(sandbox);
            }
        }

        private static void TestVoiceIntentParser()
        {
            HvrVoiceIntent undoIntent = HvrVoiceIntentParser.Parse("撤回一下", false);
            AssertTrue(undoIntent.Kind == HvrVoiceIntentKind.UndoLastAction, "Voice intent '撤回一下' -> UndoLastAction");
        }

        private static void AssertTrue(bool condition, string label)
        {
            if (condition) { _passed++; }
            else { _failed++; Debug.LogError($"[FAIL] {label}"); }
        }

        private static void Fail(string message)
        {
            _failed++;
            Debug.LogError($"[FAIL] {message}");
        }
    }
}
