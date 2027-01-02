using System;
using System.IO;
using System.Text;
using HvrApps.VrHome.Browser;
using HvrApps.VrHome.Cinema;
using HvrApps.VrHome.Desktop;
using HvrApps.VrHome.Driver;
using HvrApps.VrHome.Launcher;
using HvrApps.VrHome.UI;
using HvrGlass.Input;
using HvrGlass.Player.Playback;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace HvrApps.VrHome.Editor
{
    /// <summary>
    /// VR 空间桌面冒烟测试：只验证「能启动、关键组件能创建、原生 DLL 能加载、与运行时的配置/遥测约定没断」。
    /// 功能是否符合预期由 docs/features/ 功能地图 + 用户实机验收保证，这里不做细粒度单元测试。
    /// </summary>
    public static class VrHomeSelfTest
    {
        private static int _passed;
        private static int _failed;

        [MenuItem("HVR Glass/VR 空间桌面/2. 运行冒烟测试", false, 42)]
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
            if (!exitEditorWhenDone && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return;
            }

            _passed = 0;
            _failed = 0;

            string tempRoot = Path.Combine(Path.GetTempPath(), "hvr_vr_home_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);

            try
            {
                TestSceneGeneration();
                TestRuntimeComponentsAndNativeDlls();
                TestDriverConfigAndTelemetryContract(tempRoot);
                TestVoiceIntentParser();
            }
            catch (Exception ex)
            {
                _failed++;
                Debug.LogError($"[VrHomeSelfTest] 未捕获异常：{ex}");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempRoot))
                    {
                        Directory.Delete(tempRoot, true);
                    }
                }
                catch { }

                if (!exitEditorWhenDone && File.Exists(VrHomeSceneCreator.HomeScenePath))
                {
                    try
                    {
                        EditorSceneManager.OpenScene(VrHomeSceneCreator.HomeScenePath, OpenSceneMode.Single);
                    }
                    catch { }
                }
            }

            Debug.Log($"[VrHomeSelfTest] Summary: {_passed} passed, {_failed} failed");
            if (exitEditorWhenDone)
            {
                EditorApplication.Exit(_failed == 0 ? 0 : 1);
            }
        }

        private static void TestSceneGeneration()
        {
            VrHomeSceneCreator.ConfigureOpenXrForHuaweiVrGlass();
            VrHomeSceneCreator.EnsureVrHomeMainScene();

            AssertTrue(File.Exists(VrHomeSceneCreator.HomeScenePath), "VrHomeMain.unity exists on disk");

            Scene trackedScene = EditorSceneManager.OpenScene(VrHomeSceneCreator.HomeScenePath, OpenSceneMode.Single);
            AssertTrue(trackedScene.IsValid() &&
                       GameObject.Find("[HVR_Bootstrap]") != null &&
                       GameObject.Find("[HVR_PlayerRig]") != null &&
                       GameObject.Find("[VR_HomeDesktop]") != null,
                "Tracked VrHomeMain.unity loads with required spatial root nodes");

            // 在内存临时场景验证一键建场逻辑无回归（不落盘覆写 VrHomeMain.unity，避免产生随机 fileID 噪音）
            VrHomeSceneCreator.CreateVrHomeSceneInMemory();
            AssertTrue(GameObject.Find("[HVR_Bootstrap]") != null, "In-memory generated scene contains [HVR_Bootstrap]");
            AssertTrue(GameObject.Find("[HVR_PlayerRig]") != null, "In-memory generated scene contains [HVR_PlayerRig]");
            AssertTrue(GameObject.Find("[VR_HomeDesktop]") != null, "In-memory generated scene contains [VR_HomeDesktop]");
        }

        private static void TestRuntimeComponentsAndNativeDlls()
        {
            var testRoot = new GameObject("SelfTestRuntimeSandbox");
            try
            {
                var catalog = new VrHomeAppCatalog();
                var bridge = new HvrNativeDriverBridge();
                var panel = testRoot.AddComponent<VrHomeDashboardPanel>();
                panel.Initialize(null, catalog, bridge);
                panel.SwitchTab(VrHomeTab.DriverCalibration);
                AssertTrue(panel.ActiveTab == VrHomeTab.DriverCalibration, "Dashboard panel initializes and switches tab");

                var embeddedBrowser = testRoot.AddComponent<VrEmbeddedBrowserScreen>();
                embeddedBrowser.Initialize(null, bridge);
                AssertTrue(!embeddedBrowser.IsActive, "Embedded browser screen initializes (inactive)");

                var cinema = testRoot.AddComponent<VrCurvedDesktopScreen>();
                cinema.Initialize(null);
                AssertTrue(!cinema.IsActive, "Curved desktop screen initializes (inactive)");

                var fader = testRoot.AddComponent<VrSpatialTransitionFader>();
                fader.Initialize();
                var embeddedCinema = testRoot.AddComponent<VrHomeEmbeddedCinemaHost>();
                embeddedCinema.Initialize(null, fader, null, null, null);
                AssertTrue(!embeddedCinema.IsCinemaActive && embeddedCinema.CinemaController != null,
                    "Embedded 3D cinema host initializes dormant with zero active decoder");
                embeddedCinema.EnterCinema(null, fromBrowser: false, openBrowserDrawerIfEmpty: false, immediate: true);
                AssertTrue(embeddedCinema.IsCinemaActive && embeddedCinema.CinemaController.VideoBackend != null,
                    "Embedded 3D cinema hot-switches active in-process");
                embeddedCinema.ExitCinema(VrHomeEmbeddedCinemaHost.ExitDestination.Home, null, immediate: true);
                AssertTrue(!embeddedCinema.IsCinemaActive && embeddedCinema.CinemaController.VideoBackend == null,
                    "Exiting embedded 3D cinema releases video decoder immediately");

                AssertTrue(HvrDesktopCaptureNative.hvr_cap_get_render_event_func() != IntPtr.Zero,
                    "hvr_desktop_capture.dll loads and exports RenderEvent");
                AssertTrue(HvrVrBrowserNative.hvr_browser_get_render_event_func() != IntPtr.Zero,
                    "hvr_vr_browser.dll loads and exports RenderEvent");
                AssertTrue(HvrDxvaPlayerNative.hvr_dxva_get_render_event_func() != IntPtr.Zero,
                    "hvr_dxva_player.dll loads from com.hvrglass.player and exports RenderEvent");

                string snapRoot = Path.Combine(Path.GetTempPath(), "hvr_resume_snap_" + Guid.NewGuid().ToString("N"));
                try
                {
                    bool saved = VrHomeSessionSnapshot.SaveBeforeExternalLaunch(snapRoot, "Browser", "https://www.bilibili.com/video/BV1test");
                    bool restored = VrHomeSessionSnapshot.TryConsumeResumeSnapshot(snapRoot, out VrHomeResumeSnapshot snap);
                    bool consumedOnce = !VrHomeSessionSnapshot.TryConsumeResumeSnapshot(snapRoot, out _);
                    AssertTrue(saved && restored && consumedOnce && snap.surface == "Browser" && snap.browser_url.Contains("BV1test"),
                        "VrHomeSessionSnapshot saves, restores, and consumes one-shot resume state");
                }
                finally
                {
                    try { if (Directory.Exists(snapRoot)) Directory.Delete(snapRoot, true); } catch { }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(testRoot);
            }
        }

        private static void TestDriverConfigAndTelemetryContract(string tempRoot)
        {
            string hidPath = Path.Combine(tempRoot, "hvr_hid_protocol.json");
            string optPath = Path.Combine(tempRoot, "hvr_optics_profile.json");
            string telPath = Path.Combine(tempRoot, "hvr_runtime_telemetry.json");

            var bridge = new HvrNativeDriverBridge(tempRoot, hidPath, optPath, telPath);
            AssertTrue(bridge.ResetToCv10RecommendedPreset() && File.Exists(hidPath) && File.Exists(optPath),
                "Driver bridge writes runtime config JSON files");

            string sampleTelemetry =
                "{\n" +
                "  \"tracking_source\": \"BuiltInStereoVio6DoF\",\n" +
                "  \"hid_connected\": true,\n" +
                "  \"vio_tracking_active\": true,\n" +
                "  \"compositor_fps\": 90.0\n" +
                "}\n";
            File.WriteAllText(telPath, sampleTelemetry, new UTF8Encoding(false));
            AssertTrue(bridge.PollTelemetry() && Mathf.Abs(bridge.Telemetry.compositor_fps - 90f) < 0.1f,
                "Driver bridge parses runtime telemetry (compositor_fps)");
        }

        private static void TestVoiceIntentParser()
        {
            HvrVoiceIntent undoIntent = HvrVoiceIntentParser.Parse("撤回一下", false);
            AssertTrue(undoIntent.Kind == HvrVoiceIntentKind.UndoLastAction, "Voice intent '撤回一下' -> UndoLastAction");
        }

        private static void AssertTrue(bool cond, string label)
        {
            if (cond) { _passed++; }
            else { _failed++; Debug.LogError($"[FAIL] {label}"); }
        }
    }
}
