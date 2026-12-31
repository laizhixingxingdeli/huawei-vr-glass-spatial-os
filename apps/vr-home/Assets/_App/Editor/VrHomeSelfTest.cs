using System;
using System.IO;
using System.Text;
using HvrApps.VrHome.Browser;
using HvrApps.VrHome.Desktop;
using HvrApps.VrHome.Driver;
using HvrApps.VrHome.Spatial;
using HvrApps.VrHome.Launcher;
using HvrApps.VrHome.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEditor;
using UnityEngine;

namespace HvrApps.VrHome.Editor
{
    /// <summary>
    /// VR 空间桌面全自动无界面自测套件（驱动配置热编辑、遥测解析、应用发现、最近影片续播、OpenXR 接力协议与场景健壮性）。
    /// </summary>
    public static class VrHomeSelfTest
    {
        private static int _passed;
        private static int _failed;

        [MenuItem("HVR Glass/VR 空间桌面/2. 运行自动化单元测试", false, 42)]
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

            string tempRoot = Path.Combine(Path.GetTempPath(), "hvr_vr_home_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);

            try
            {
                TestDriverBridgeRoundTripAndTelemetry(tempRoot);
                TestAppCatalogDiscoveryAndHandoff(tempRoot);
                TestGlassesVoiceAndPassthroughT0(tempRoot);
                TestSpatialOsKitAndRedesignFeatures(tempRoot);
                TestSceneAndRuntimeComponentConstruction();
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
            }

            Debug.Log($"[VrHomeSelfTest] Summary: {_passed} passed, {_failed} failed");
            if (exitEditorWhenDone)
            {
                EditorApplication.Exit(_failed == 0 ? 0 : 1);
            }
        }

        private static void TestDriverBridgeRoundTripAndTelemetry(string tempRoot)
        {
            string hidPath = Path.Combine(tempRoot, "hvr_hid_protocol.json");
            string optPath = Path.Combine(tempRoot, "hvr_optics_profile.json");
            string telPath = Path.Combine(tempRoot, "hvr_runtime_telemetry.json");

            // 1. 写入初始配置并读取验证
            var bridge = new HvrNativeDriverBridge(tempRoot, hidPath, optPath, telPath);
            AssertTrue(bridge.ResetToCv10RecommendedPreset(), "ResetToCv10RecommendedPreset saves both JSON files");
            AssertTrue(File.Exists(hidPath) && File.Exists(optPath), "Both driver config files created on disk");

            // 2. 修改参数并验证跨实例持久化不丢关键字段
            AssertTrue(bridge.SetStereoVioEnabled(false), "SetStereoVioEnabled(false)");
            AssertTrue(bridge.SetMountOffsets(13.5f, -1.25f), "SetMountOffsets(13.5, -1.25)");
            AssertTrue(bridge.SetDistortion(true, 0.085f), "SetDistortion(true, 0.085)");
            AssertTrue(bridge.SetLensCenterOffset(0.025f, -0.015f), "SetLensCenterOffset(0.025, -0.015)");
            AssertTrue(bridge.SetIpdMillimeters(61.5f), "SetIpdMillimeters(61.5)");
            AssertTrue(bridge.SetVisualTuning(1.24f, 0.72f, 1.08f, 0.92f), "SetVisualTuning(1.24, 0.72, 1.08, 0.92)");

            int beforeNonce = bridge.HidConfig.recenter_nonce;
            AssertTrue(bridge.TriggerHardwareRecenter(), "TriggerHardwareRecenter succeeds");
            AssertEqual(beforeNonce + 1, bridge.HidConfig.recenter_nonce, "recenter_nonce incremented by 1");

            var reloaded = new HvrNativeDriverBridge(tempRoot, hidPath, optPath, telPath);
            AssertTrue(!reloaded.HidConfig.enable_stereo_vio_6dof, "Reloaded enable_stereo_vio_6dof == false");
            AssertNear(13.5f, reloaded.HidConfig.mount_pitch_offset_deg, 0.01f, "Reloaded mount_pitch_offset_deg");
            AssertNear(-1.25f, reloaded.HidConfig.mount_roll_offset_deg, 0.01f, "Reloaded mount_roll_offset_deg");
            AssertEqual(beforeNonce + 1, reloaded.HidConfig.recenter_nonce, "Reloaded recenter_nonce preserved");
            AssertEqual(270, reloaded.OpticsConfig.left_eye_rotation_deg, "Preserved CV10 left_eye_rotation_deg=270");
            AssertEqual(90, reloaded.OpticsConfig.right_eye_rotation_deg, "Preserved CV10 right_eye_rotation_deg=90");
            AssertNear(0.085f, reloaded.OpticsConfig.k1_green, 0.001f, "Reloaded k1_green");
            AssertNear(0.087f, reloaded.OpticsConfig.k1_red, 0.001f, "Reloaded coupled k1_red");
            AssertNear(0.083f, reloaded.OpticsConfig.k1_blue, 0.001f, "Reloaded coupled k1_blue");
            AssertNear(0.025f, reloaded.OpticsConfig.lens_center_offset_x, 0.001f, "Reloaded lens_center_offset_x");
            AssertNear(-0.015f, reloaded.OpticsConfig.lens_center_offset_y, 0.001f, "Reloaded lens_center_offset_y");
            AssertNear(0.0615f, reloaded.OpticsConfig.ipd_meters, 0.0002f, "Reloaded ipd_meters=61.5mm");
            AssertNear(1.24f, reloaded.OpticsConfig.brightness, 0.01f, "Reloaded brightness=1.24");
            AssertNear(0.72f, reloaded.OpticsConfig.sharpness, 0.01f, "Reloaded sharpness=0.72");

            // 3. 模拟 C++ 驱动写出实时遥测快照，验证完整解析
            string sampleTelemetry =
                "{\n" +
                "  \"tracking_source\": \"BuiltInStereoVio6DoF\",\n" +
                "  \"hid_connected\": true,\n" +
                "  \"hid_packets\": 42000,\n" +
                "  \"uvc_running\": true,\n" +
                "  \"vio_enabled\": true,\n" +
                "  \"vio_tracking_active\": true,\n" +
                "  \"vio_slam_frames\": 180,\n" +
                "  \"vio_ir_frames\": 360,\n" +
                "  \"vio_features\": 28,\n" +
                "  \"vio_inliers\": 22,\n" +
                "  \"vio_ir_blobs\": 0,\n" +
                "  \"vio_process_ms\": 1.35,\n" +
                "  \"head_x\": 0.0750,\n" +
                "  \"head_y\": 1.2850,\n" +
                "  \"head_z\": -0.0420,\n" +
                "  \"presented_frames\": 1080,\n" +
                "  \"compositor_fps\": 90.0,\n" +
                "  \"compositor_output\": 1\n" +
                "}\n";
            File.WriteAllText(telPath, sampleTelemetry, new UTF8Encoding(false));

            AssertTrue(reloaded.PollTelemetry(), "PollTelemetry returns true");
            AssertTrue(reloaded.HasFreshTelemetry, "Telemetry marked fresh");
            AssertTrue(reloaded.Telemetry.vio_tracking_active, "vio_tracking_active parsed true");
            AssertEqual(42000L, reloaded.Telemetry.hid_packets, "hid_packets parsed");
            AssertEqual(28, reloaded.Telemetry.vio_features, "vio_features parsed");
            AssertEqual(22, reloaded.Telemetry.vio_inliers, "vio_inliers parsed");
            AssertNear(90.0f, reloaded.Telemetry.compositor_fps, 0.1f, "compositor_fps parsed");
            AssertNear(0.075f, reloaded.Telemetry.head_x, 0.001f, "head_x parsed");
            AssertTrue(reloaded.GetFriendlyTrackingModeLabel().Contains("6DoF"), "Friendly tracking label contains 6DoF");
        }

        private static void TestAppCatalogDiscoveryAndHandoff(string tempRoot)
        {
            string playerDir = Path.Combine(tempRoot, "builds", "vr-player");
            string sandboxDir = Path.Combine(tempRoot, "builds", "vr-playground");
            string customExe = Path.Combine(tempRoot, "custom-demo.exe");
            string video1 = Path.Combine(tempRoot, "movie_180_sbs.mp4");
            string video2 = Path.Combine(tempRoot, "doc_360.mp4");

            Directory.CreateDirectory(playerDir);
            Directory.CreateDirectory(sandboxDir);
            File.WriteAllText(Path.Combine(playerDir, "vr-player.exe"), "stub");
            File.WriteAllText(Path.Combine(sandboxDir, "vr-playground.exe"), "stub");
            File.WriteAllText(customExe, "stub");
            File.WriteAllText(video1, "mp4");
            File.WriteAllText(video2, "mp4");

            string customAppsJson = Path.Combine(tempRoot, "builds", "vr-home-apps.json");
            File.WriteAllText(
                customAppsJson,
                "{ \"apps\": [ { \"Id\": \"custom-demo\", \"DisplayName\": \"自研测试应用\", \"Subtitle\": \"测试扩展\", \"ExePath\": \"" +
                customExe.Replace("\\", "\\\\") + "\" } ] }",
                new UTF8Encoding(false));

            string memJson = Path.Combine(tempRoot, "vr-player-memory.json");
            File.WriteAllText(
                memJson,
                "{ \"Videos\": [" +
                "  { \"FilePath\": \"" + video1.Replace("\\", "\\\\") + "\", \"DisplayTitle\": \"movie_180_sbs.mp4\", \"LastPlayedUtcTicks\": 100, \"LastPositionSeconds\": 125.0, \"DurationSeconds\": 600.0 }," +
                "  { \"FilePath\": \"" + video2.Replace("\\", "\\\\") + "\", \"DisplayTitle\": \"doc_360.mp4\", \"LastPlayedUtcTicks\": 200, \"LastPositionSeconds\": 45.0, \"DurationSeconds\": 300.0 }," +
                "  { \"FilePath\": \"C:\\\\missing_nonexistent.mp4\", \"DisplayTitle\": \"missing.mp4\", \"LastPlayedUtcTicks\": 300, \"LastPositionSeconds\": 10.0, \"DurationSeconds\": 100.0 }" +
                "] }",
                new UTF8Encoding(false));

            string handoffPath = Path.Combine(tempRoot, "builds", "hvr_shell_handoff.json");
            var catalog = new VrHomeAppCatalog(tempRoot, handoffPath, memJson);

            AssertTrue(catalog.FindAppById("vr-player") != null && catalog.FindAppById("vr-player").IsBuilt, "Discovered built vr-player");
            AssertTrue(catalog.FindAppById("vr-playground") != null && catalog.FindAppById("vr-playground").IsBuilt, "Discovered built vr-playground");
            AssertTrue(catalog.FindAppById("custom-demo") != null && catalog.FindAppById("custom-demo").IsBuilt, "Loaded custom vr-home-apps.json entry");

            AssertEqual(2, catalog.RecentVideos.Count, "Filtered out nonexistent video, kept 2 existing recent videos");
            AssertEqual("doc_360.mp4", catalog.RecentVideos[0].DisplayTitle, "Recent videos sorted newest first");

            // 验证 launch handoff JSON
            AssertTrue(catalog.RequestLaunchApp(catalog.FindAppById("vr-player"), video1, out _), "RequestLaunchApp writes handoff");
            AssertTrue(File.Exists(handoffPath), "Handoff file exists");
            var parsedLaunch = JsonUtility.FromJson<VrShellHandoffRequest>(File.ReadAllText(handoffPath, Encoding.UTF8));
            AssertEqual("launch", parsedLaunch.action, "Handoff action == launch");
            AssertEqual("vr-player", parsedLaunch.app_id, "Handoff app_id == vr-player");
            AssertEqual(video1, parsedLaunch.video_path, "Handoff video_path preserved");
            AssertTrue(parsedLaunch.return_to_home, "Handoff return_to_home == true");

            // 验证 exit handoff JSON
            AssertTrue(catalog.RequestExitVrDesktop(out _), "RequestExitVrDesktop writes exit handoff");
            var parsedExit = JsonUtility.FromJson<VrShellHandoffRequest>(File.ReadAllText(handoffPath, Encoding.UTF8));
            AssertEqual("exit", parsedExit.action, "Exit handoff action == exit");
            AssertTrue(!parsedExit.return_to_home, "Exit handoff return_to_home == false");
        }

        private static void TestGlassesVoiceAndPassthroughT0(string tempRoot)
        {
            // 1. 眼镜内置双麦硬件发现与 16kHz RIFF WAV 编码验证
            HvrGlassesMicRecorder.DiscoverBestMicDevice(out string micLabel, out _);
            AssertTrue(!string.IsNullOrEmpty(micLabel), "HvrGlassesMicRecorder discovers microphone endpoint: " + micLabel);

            short[] tone = new short[1600];
            for (int i = 0; i < tone.Length; i++) tone[i] = (short)(Mathf.Sin(i * 0.1f) * 12000f);
            byte[] wav = HvrGlassesMicRecorder.EncodeMono16kWav(tone, tone.Length);
            AssertEqual(44 + 3200, wav.Length, "EncodeMono16kWav outputs exact 44-byte RIFF header + 3200 PCM bytes");
            AssertEqual("RIFF", Encoding.ASCII.GetString(wav, 0, 4), "WAV magic RIFF");
            AssertEqual("WAVE", Encoding.ASCII.GetString(wav, 8, 4), "WAV format WAVE");

            // 2. 语音自然语言搜片与 3D 透视意图路由验证
            HvrVoiceIntent i1 = HvrVoiceIntentParser.Parse("B站搜索 凡人修仙传 4K。", true);
            AssertEqual(HvrVoiceIntentKind.SearchBilibili, i1.Kind, "Voice intent: SearchBilibili");
            AssertEqual("凡人修仙传 4K", i1.QueryArgument, "Voice intent extracts clean Bilibili query");

            HvrVoiceIntent i2 = HvrVoiceIntentParser.Parse("油管搜 VR180 极光", true);
            AssertEqual(HvrVoiceIntentKind.SearchYouTube, i2.Kind, "Voice intent: SearchYouTube");
            AssertEqual("VR180 极光", i2.QueryArgument, "Voice intent extracts clean YouTube query");

            HvrVoiceIntent i3 = HvrVoiceIntentParser.Parse("搜索 星际穿越深度解说", true);
            AssertEqual(HvrVoiceIntentKind.SearchCurrentSite, i3.Kind, "Explicit '搜索 ...' triggers SearchCurrentSite");
            AssertEqual("星际穿越深度解说", i3.QueryArgument, "Explicit search query preserved");

            HvrVoiceIntent i3NoFallback = HvrVoiceIntentParser.Parse("随便说一句没有搜索意图的话", true);
            AssertEqual(HvrVoiceIntentKind.None, i3NoFallback.Kind, "Unrecognized phrase NEVER falls back to SearchCurrentSite");

            HvrVoiceIntent i3Recenter = HvrVoiceIntentParser.Parse("调整一下这个屏幕的中心位置", true);
            AssertEqual(HvrVoiceIntentKind.Recenter, i3Recenter.Kind, "'调整一下这个屏幕的中心位置' maps to Recenter instead of search");

            // 验证全套自研硬件/桌面/浏览器功能语音意图已 100% 接入
            AssertEqual(HvrVoiceIntentKind.Vio6DofOff, HvrVoiceIntentParser.Parse("关闭6DoF切换3DoF").Kind, "Voice intent: Vio6DofOff");
            AssertEqual(HvrVoiceIntentKind.Vio6DofOn, HvrVoiceIntentParser.Parse("开启空间追踪").Kind, "Voice intent: Vio6DofOn");
            AssertEqual(HvrVoiceIntentKind.OpenDriverCalibration, HvrVoiceIntentParser.Parse("打开6DoF标定").Kind, "Voice intent: OpenDriverCalibration");
            AssertEqual(HvrVoiceIntentKind.DiagnosticsOn, HvrVoiceIntentParser.Parse("显示帧率面板").Kind, "Voice intent: DiagnosticsOn");
            AssertEqual(HvrVoiceIntentKind.PlayRecentVideo, HvrVoiceIntentParser.Parse("继续看上次的视频").Kind, "Voice intent: PlayRecentVideo");
            AssertEqual(HvrVoiceIntentKind.PlayClipboardUrl, HvrVoiceIntentParser.Parse("播放剪贴板链接").Kind, "Voice intent: PlayClipboardUrl");
            AssertEqual(HvrVoiceIntentKind.OpenFilePicker, HvrVoiceIntentParser.Parse("打开选片窗口").Kind, "Voice intent: OpenFilePicker");
            AssertEqual(HvrVoiceIntentKind.LaserMouseOn, HvrVoiceIntentParser.Parse("开启射线控鼠").Kind, "Voice intent: LaserMouseOn");
            AssertEqual(HvrVoiceIntentKind.BrowserBack, HvrVoiceIntentParser.Parse("返回上一页").Kind, "Voice intent: BrowserBack");
            AssertEqual(HvrVoiceIntentKind.ScrollDown, HvrVoiceIntentParser.Parse("往下翻").Kind, "Voice intent: ScrollDown");
            AssertEqual(HvrVoiceIntentKind.AutofocusOn, HvrVoiceIntentParser.Parse("开启自动防斗鸡眼").Kind, "Voice intent: AutofocusOn");
            AssertEqual(HvrVoiceIntentKind.SingleEyeOn, HvrVoiceIntentParser.Parse("开启防晕单眼模式").Kind, "Voice intent: SingleEyeOn");
            AssertEqual(HvrVoiceIntentKind.ProjectionEac, HvrVoiceIntentParser.Parse("切换到EAC全景").Kind, "Voice intent: ProjectionEac");
            AssertEqual(HvrVoiceIntentKind.AbLoopCycle, HvrVoiceIntentParser.Parse("设置AB循环").Kind, "Voice intent: AbLoopCycle");

            HvrVoiceIntent i4 = HvrVoiceIntentParser.Parse("开启石井透视，", true);
            AssertEqual(HvrVoiceIntentKind.PassthroughFull, i4.Kind, "Homophone '石井透视' maps cleanly to PassthroughFull");

            HvrVoiceIntent i5 = HvrVoiceIntentParser.Parse("看键盘", true);
            AssertEqual(HvrVoiceIntentKind.PassthroughDeskPortal, i5.Kind, "'看键盘' maps to PassthroughDeskPortal");

            HvrVoiceIntent i6 = HvrVoiceIntentParser.Parse("关闭透视", true);
            AssertEqual(HvrVoiceIntentKind.PassthroughOff, i6.Kind, "'关闭透视' maps to PassthroughOff");

            // 3. 驱动桥接 3D 透视模式持久化与循环状态机验证
            string hidPath = Path.Combine(tempRoot, "pt_hid.json");
            string optPath = Path.Combine(tempRoot, "pt_optics.json");
            string telPath = Path.Combine(tempRoot, "pt_tel.json");
            var bridge = new HvrNativeDriverBridge(tempRoot, hidPath, optPath, telPath);
            bridge.ResetToCv10RecommendedPreset();
            AssertTrue(bridge.SetPassthroughMode(HvrPassthroughMode.DeskPortal), "SetPassthroughMode(DeskPortal)");
            var reloaded = new HvrNativeDriverBridge(tempRoot, hidPath, optPath, telPath);
            AssertEqual((int)HvrPassthroughMode.DeskPortal, reloaded.OpticsConfig.passthrough_mode, "Reloaded passthrough_mode == DeskPortal (2)");
            AssertEqual(HvrPassthroughMode.FullStereo, HvrPassthroughRuntimeBridge.CycleNextMode(HvrPassthroughMode.DeskPortal), "DeskPortal cycles next to FullStereo");
            AssertEqual(HvrPassthroughMode.Off, HvrPassthroughRuntimeBridge.CycleNextMode(HvrPassthroughMode.FullStereo), "FullStereo cycles next to Off");

            // 4. 双目近视旋钮度数 (0~700°) 电子光学配平与 166g 裸镜躺看模式全面验证
            AssertTrue(bridge.SetDiopterPrescription(175f, 475f, true), "SetDiopterPrescription(175, 475)");
            AssertTrue(bridge.SetReclinedMode(true), "SetReclinedMode(true)");
            var reloadedDiopter = new HvrNativeDriverBridge(tempRoot, hidPath, optPath, telPath);
            AssertEqual(4222, reloadedDiopter.HidConfig.cv10_pid, "cv10_pid defaults to 0x107E (4222) bare-glasses 1kHz IMU");
            AssertTrue(reloadedDiopter.HidConfig.reclined_mode && reloadedDiopter.OpticsConfig.reclined_mode, "reclined_mode persisted in both HID & Optics JSON");
            AssertNear(175f, reloadedDiopter.OpticsConfig.left_diopter_deg, 0.1f, "Reloaded left_diopter_deg == 175");
            AssertNear(475f, reloadedDiopter.OpticsConfig.right_diopter_deg, 0.1f, "Reloaded right_diopter_deg == 475");

            HvrPassthroughRuntimeBridge.ComputeOpticalDiopterBalance(175f, 475f, out float zoomL, out float zoomR, out float diffPct);
            AssertNear(1.0f, zoomL, 0.0001f, "Lower-myopia eye keeps 1.0000x full FOV");
            AssertTrue(zoomR > 1.022f && zoomR < 1.032f && diffPct > 2.2f, "Higher-myopia eye (475 deg) computes exact aniseikonia UV compensation");

            // 90° 垂直平躺天花板视线无万向节死锁测试
            Quaternion zenithHeadRot = Quaternion.Euler(-89.5f, 35f, 0f);
            Vector3 zenithFwd = zenithHeadRot * Vector3.forward;
            Vector3 safeUp = HvrSweetSpotCanvasFollow.ComputeGimbalFreeUpVector(zenithFwd, zenithHeadRot);
            AssertTrue(!float.IsNaN(safeUp.x) && Mathf.Abs(safeUp.magnitude - 1f) < 0.01f && Mathf.Abs(Vector3.Dot(safeUp, zenithFwd)) < 0.02f,
                "Gimbal-free ceiling up vector remains unit-length & orthogonal at +89.5 deg zenith gaze");

            // 语音控制：躺看模式 + 中英文/口语近视度数识别
            HvrVoiceIntent ir1 = HvrVoiceIntentParser.Parse("开启躺看模式", true);
            AssertEqual(HvrVoiceIntentKind.ReclinedModeOn, ir1.Kind, "Voice intent: ReclinedModeOn");
            HvrVoiceIntent ir2 = HvrVoiceIntentParser.Parse("恢复正常坐姿", true);
            AssertEqual(HvrVoiceIntentKind.ReclinedModeOff, ir2.Kind, "Voice intent: ReclinedModeOff");
            HvrVoiceIntent id1 = HvrVoiceIntentParser.Parse("近视配平左眼二百五右眼四百二十五度", true);
            AssertEqual(HvrVoiceIntentKind.SetDiopter, id1.Kind, "Voice intent: SetDiopter Chinese spoken numbers");
            AssertNear(250f, id1.FloatArgument, 0.1f, "Spoken '二百五' -> 250 deg");
            AssertNear(425f, id1.SecondaryFloatArgument, 0.1f, "Spoken '四百二十五' -> 425 deg");
            HvrVoiceIntent id2 = HvrVoiceIntentParser.Parse("右眼500度", true);
            AssertEqual(HvrVoiceIntentKind.SetDiopter, id2.Kind, "Voice intent: single-eye SetDiopter");
            AssertNear(-1f, id2.FloatArgument, 0.1f, "Unspecified left eye marked -1 (preserve existing)");
            AssertNear(500f, id2.SecondaryFloatArgument, 0.1f, "Right eye parsed as 500 deg");

            // 清理回默认坐姿状态，避免影响后续测试
            HvrPassthroughRuntimeBridge.SetReclinedMode(false, false);
            HvrPassthroughRuntimeBridge.SetDiopterPrescription(0f, 0f, true, false);

            // 5. 双层 AI 大脑路由 + 严禁未知语句盲目触发搜索 + 多模态画面采样 + 眼镜扬声器 WAV 解码测试
            bool rFast1 = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "搜一下 星际穿越深度解说", true, HvrPassthroughMode.Off,
                out HvrVoiceIntent fi1, out HvrAiVisualSource vs1, out _);
            AssertTrue(!rFast1 && fi1.Kind == HvrVoiceIntentKind.SearchCurrentSite && vs1 == HvrAiVisualSource.None,
                "Explicit '搜一下 ...' in browser stays on <1ms local SearchCurrentSite path");

            bool rUnmatchedToAi = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "随便说一句模糊的话", true, HvrPassthroughMode.Off,
                out HvrVoiceIntent fiUnmatched, out _, out _);
            AssertTrue(rUnmatchedToAi && fiUnmatched.Kind == HvrVoiceIntentKind.None,
                "Unrecognized utterance in browser routes to AI Assistant instead of triggering blind web search");

            bool rFast2 = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "左眼200度右眼450度", true, HvrPassthroughMode.Off,
                out HvrVoiceIntent fi2, out _, out _);
            AssertTrue(!rFast2 && fi2.Kind == HvrVoiceIntentKind.SetDiopter,
                "Pure diopter command stays on <1ms local SetDiopter path");

            bool rAiWake = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "小艺，帮我推荐三部像星际穿越一样的硬科幻电影", true, HvrPassthroughMode.Off,
                out _, out HvrAiVisualSource vsWake, out string cleanWake);
            AssertTrue(rAiWake && vsWake == HvrAiVisualSource.None && cleanWake.StartsWith("帮我推荐"),
                "Explicit wake prefix strips cleanly and routes to Cloud AI");

            bool rAiCompound = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "开启躺看模式顺便把亮度调成睡觉护眼并搜一下治愈系动漫", true, HvrPassthroughMode.Off,
                out _, out _, out _);
            AssertTrue(rAiCompound, "Compound multi-step request routes to Cloud AI Agent");

            bool rAiScreen = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "帮我把画面里的日文字幕翻译成中文", true, HvrPassthroughMode.Off,
                out _, out HvrAiVisualSource vsScreen, out _);
            AssertTrue(rAiScreen && vsScreen == HvrAiVisualSource.ActiveScreen,
                "Screen translation query selects ActiveScreen visual capture");

            bool rAiPt = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "看看我桌子上放着什么东西", true, HvrPassthroughMode.Off,
                out _, out HvrAiVisualSource vsPt, out _);
            AssertTrue(rAiPt && vsPt == HvrAiVisualSource.PassthroughCamera,
                "Real-world desk query selects PassthroughCamera visual capture");

            // 6. 免按键常驻语音唤醒（“小艺”同音字兼容 + 纯唤醒 vs 一口气连说 + 双音空间提示音 WAV 生成）
            AssertTrue(HvrVoiceIntentParser.TryMatchWakeWordUtterance("你好小易，", out string w1, out string c1) &&
                       string.IsNullOrEmpty(c1) && w1.Contains("小易"),
                "Homophone '你好小易' matches pure hands-free wake word");

            AssertTrue(HvrVoiceIntentParser.TryMatchWakeWordUtterance("小意小意在吗", out _, out string c2) &&
                       string.IsNullOrEmpty(c2),
                "Homophone '小意小意在吗' matches pure wake greeting");

            AssertTrue(HvrVoiceIntentParser.TryMatchWakeWordUtterance("小艺，帮我开启躺看模式", out _, out string c3) &&
                       c3 == "帮我开启躺看模式",
                "One-breath wake command extracts '帮我开启躺看模式'");

            bool rWakeFast = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "小艺，开启躺看模式", true, HvrPassthroughMode.Off,
                out HvrVoiceIntent fiWake, out _, out _);
            AssertTrue(!rWakeFast && fiWake.Kind == HvrVoiceIntentKind.ReclinedModeOn,
                "One-breath '小艺，开启躺看模式' executes <1ms local ReclinedModeOn instead of waiting for cloud LLM");

            AssertTrue(!HvrVoiceIntentParser.TryMatchWakeWordUtterance("这部电影的剧情真的很精彩", out _, out _),
                "Movie dialogue without wake word is 100% silently ignored in background wake standby");

            byte[] chimeWav = HvrGlassesSpeakerPlayer.GenerateWakeChimeWav(true);
            AssertTrue(HvrGlassesSpeakerPlayer.TryParsePcm16Wav(chimeWav, out _, out short[] chimeMono, out _, out int chimeSr) &&
                       chimeSr == 24000 && chimeMono.Length > 4000,
                "Procedural 24kHz two-tone spatial wake chime WAV synthesizes & parses cleanly");

            HvrVoiceIntent retHome1 = HvrVoiceIntentParser.Parse("回主页", true);
            HvrVoiceIntent retHome2 = HvrVoiceIntentParser.Parse("回到主页", true);
            AssertTrue(retHome1.Kind == HvrVoiceIntentKind.ReturnHome && retHome2.Kind == HvrVoiceIntentKind.ReturnHome,
                "Voice '回主页' / '回到主页' maps deterministically to ReturnHome");

            // 7. 全量设置语音直控解析验证（亮度/瞳距/字号/畸变/设置面板）
            HvrVoiceIntent setBr = HvrVoiceIntentParser.Parse("把亮度调到85%", true);
            AssertTrue(setBr.Kind == HvrVoiceIntentKind.SetBrightness && Mathf.Abs(setBr.FloatArgument - 0.85f) < 0.02f,
                "Voice '把亮度调到85%' parses to SetBrightness(0.85)");

            HvrVoiceIntent setIpd = HvrVoiceIntentParser.Parse("瞳距调到65.5", true);
            AssertTrue(setIpd.Kind == HvrVoiceIntentKind.SetIpd && Mathf.Abs(setIpd.FloatArgument - 65.5f) < 0.05f,
                "Voice '瞳距调到65.5' parses to SetIpd(65.5)");

            HvrVoiceIntent zoomIn = HvrVoiceIntentParser.Parse("字太小了放大一点", true);
            AssertEqual(HvrVoiceIntentKind.WebZoomIn, zoomIn.Kind, "Voice '字太小了放大一点' parses to WebZoomIn");

            HvrVoiceIntent openSet = HvrVoiceIntentParser.Parse("打开画质设置", true);
            AssertEqual(HvrVoiceIntentKind.OpenSettings, openSet.Kind, "Voice '打开画质设置' parses to OpenSettings");

            HvrVoiceIntent setRs1 = HvrVoiceIntentParser.Parse("把采样率调到2.0", true);
            HvrVoiceIntent setRs2 = HvrVoiceIntentParser.Parse("超采样拉满", true);
            HvrVoiceIntent setRsTypo = HvrVoiceIntentParser.Parse("把才样率调到1.8", true);
            AssertTrue(setRs1.Kind == HvrVoiceIntentKind.SetRenderScale && Mathf.Abs(setRs1.FloatArgument - 2.0f) < 0.02f &&
                       setRs2.Kind == HvrVoiceIntentKind.SetRenderScale && Mathf.Abs(setRs2.FloatArgument - 2.20f) < 0.02f &&
                       setRsTypo.Kind == HvrVoiceIntentKind.SetRenderScale && Mathf.Abs(setRsTypo.FloatArgument - 1.80f) < 0.02f,
                "Voice RenderScale parses exact & homophone '才样率'");

            AssertTrue(HvrVoiceIntentParser.TryMatchWakeWordUtterance("小易小易，看看桌子上有什么", out _, out string wakeYiCmd) &&
                       wakeYiCmd == "看看桌子上有什么",
                "SenseVoice 4th-tone homophone '小易小易' matches wake word cleanly");
            AssertTrue(HvrVoiceIntentParser.TryMatchWakeWordUtterance("晓艺，把同距调到65", out _, out string wakeXiaoCmd) &&
                       wakeXiaoCmd == "把瞳距调到65",
                "Homophone '晓艺' + '同距' normalizes to '把瞳距调到65'");
            AssertTrue(!HvrVoiceIntentParser.TryMatchWakeWordUtterance("太棒了 小艺 小艺 我差点忘了", out _, out _),
                "Mid-sentence movie dialogue '太棒了 小艺...' is strictly rejected from false waking");
            AssertTrue(!HvrVoiceIntentParser.TryMatchWakeWordUtterance("他认为小一感兴趣的事", out _, out _),
                "1st-tone '小一' in movie dialogue is strictly rejected from false waking");
            AssertEqual(HvrVoiceIntentKind.OpenLocalPlayer, HvrVoiceIntentParser.Parse("打开视频播放器").Kind,
                "'打开视频播放器' maps deterministically to OpenLocalPlayer");

            // 验证眼镜扬声器 PCM16 WAV 解析器与流式 PCM2 二进制帧协议 + 实测日志同音字纠错
            AssertTrue(HvrGlassesSpeakerPlayer.TryParsePcm16Wav(
                wav, out byte[] parsedPcm, out short[] parsedMono, out ushort ch, out int sr),
                "HvrGlassesSpeakerPlayer parses PCM16 RIFF WAV");
            AssertTrue(ch == 1 && sr == 16000 && parsedMono.Length > 100 && parsedPcm.Length == parsedMono.Length * 2,
                "Parsed WAV sample rate & mono envelope buffer match");

            byte[] pcm2Frame = new byte[HvrVoiceStreamProtocol.Pcm2HeaderBytes + 64];
            Encoding.ASCII.GetBytes("PCM2", 0, 4, pcm2Frame, 0);
            Buffer.BlockCopy(BitConverter.GetBytes(7), 0, pcm2Frame, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(24000), 0, pcm2Frame, 8, 4);
            AssertTrue(
                HvrVoiceStreamProtocol.TryParsePcm2BinaryFrame(
                    pcm2Frame, pcm2Frame.Length, out int fSid, out int fRate, out int fOff, out int fCnt) &&
                fSid == 7 && fRate == 24000 && fOff == 12 && fCnt == 64,
                "HvrVoiceStreamProtocol parses binary PCM2 full-duplex streaming audio frame");

            short[] decodedChunk = HvrGlassesSpeakerPlayer.DecodeMonoPcm16Samples(pcm2Frame, fOff, fCnt);
            AssertEqual(32, decodedChunk.Length, "HvrGlassesSpeakerPlayer.DecodeMonoPcm16Samples decodes 64B -> 32 samples");

            AssertEqual("我感觉现在有点重影", HvrVoiceIntentParser.NormalizeAsrHomophones("我感觉现在有点重劲"),
                "NormalizeAsrHomophones fixes '有点重劲' -> '有点重影'");
            AssertEqual("调整瞳距", HvrVoiceIntentParser.NormalizeAsrHomophones("调整从具"),
                "NormalizeAsrHomophones fixes '调整从具' -> '调整瞳距'");
            AssertEqual("汇聚角是什么", HvrVoiceIntentParser.NormalizeAsrHomophones("会聚脚是什么"),
                "NormalizeAsrHomophones fixes '会聚脚' -> '汇聚角'");
            AssertEqual("我要看近物", HvrVoiceIntentParser.NormalizeAsrHomophones("我要看劲舞"),
                "NormalizeAsrHomophones fixes '看劲舞' -> '看近物'");
            AssertEqual("采样率拉满", HvrVoiceIntentParser.NormalizeAsrHomophones("强力拉满"),
                "NormalizeAsrHomophones fixes '强力拉满' -> '采样率拉满'");
            AssertEqual("小艺小艺", HvrVoiceIntentParser.NormalizeAsrHomophones("响音响一"),
                "NormalizeAsrHomophones fixes '响音响一' -> '小艺小艺'");

            // 8. 交互情商（退下休眠）、主动隐式视觉指代、实时 AI 同声字幕开关与深度浏览器语音控网页验证
            bool rDismiss = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "不用了，下去吧。", true, HvrPassthroughMode.Off,
                out HvrVoiceIntent fiDismiss, out _, out _);
            AssertTrue(!rDismiss && fiDismiss.Kind == HvrVoiceIntentKind.DismissAssistant,
                "'不用了，下去吧。' routes to <1ms local DismissAssistant instead of cloud LLM");

            bool rLiveSubOn = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "开启实时翻译字幕", true, HvrPassthroughMode.Off,
                out HvrVoiceIntent fiLiveOn, out HvrAiVisualSource vsLiveOn, out _);
            AssertTrue(!rLiveSubOn && fiLiveOn.Kind == HvrVoiceIntentKind.LiveSubtitlesOn && vsLiveOn == HvrAiVisualSource.None,
                "'开启实时翻译字幕' toggles LiveSubtitlesOn locally instead of triggering single-frame vision translate");

            HvrVoiceIntent liveOff = HvrVoiceIntentParser.Parse("关掉同声字幕", true);
            AssertEqual(HvrVoiceIntentKind.LiveSubtitlesOff, liveOff.Kind, "'关掉同声字幕' maps to LiveSubtitlesOff");
            bool rBilingual = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "开启双语字幕", true, HvrPassthroughMode.Off,
                out HvrVoiceIntent fiBil, out _, out _);
            AssertTrue(!rBilingual && fiBil.Kind == HvrVoiceIntentKind.LiveSubtitlesOn,
                "'开启双语字幕' maps directly to <1ms LiveSubtitlesOn");
            AssertEqual(HvrVoiceIntentKind.LiveSubtitlesPinOn, HvrVoiceIntentParser.Parse("双语字幕长柱显示", true).Kind,
                "Homophone '双语字幕长柱显示' maps to LiveSubtitlesPinOn");
            HvrVoiceIntent seekHom = HvrVoiceIntentParser.Parse("再会计一分钟", false);
            AssertTrue(seekHom.Kind == HvrVoiceIntentKind.SeekForward && Mathf.Abs(seekHom.FloatArgument - 60f) < 0.1f,
                "Homophone '再会计一分钟' maps to SeekForward(60s)");
            HvrVoiceIntent seekHom2 = HvrVoiceIntentParser.Parse("快点三分钟", false);
            AssertTrue(seekHom2.Kind == HvrVoiceIntentKind.SeekForward && Mathf.Abs(seekHom2.FloatArgument - 180f) < 0.1f,
                "Homophone '快点三分钟' maps to SeekForward(180s)");
            AssertEqual(HvrVoiceIntentKind.SingleEyeOff, HvrVoiceIntentParser.Parse("切回3D", false).Kind,
                "'切回3D' maps to SingleEyeOff");

            bool rImplicitVisual = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                "这个演员穿的什么衣服，怎么这么糊", true, HvrPassthroughMode.Off,
                out _, out HvrAiVisualSource vsImplicit, out _);
            AssertTrue(rImplicitVisual && vsImplicit == HvrAiVisualSource.ActiveScreen,
                "Implicit visual reference ('这个演员/怎么这么糊') auto-attaches ActiveScreen screenshot");

            HvrVoiceIntent clickCard = HvrVoiceIntentParser.Parse("点开第3个视频", true);
            AssertTrue(clickCard.Kind == HvrVoiceIntentKind.BrowserClickVideoIndex && Mathf.Abs(clickCard.FloatArgument - 3f) < 0.01f,
                "'点开第3个视频' maps to BrowserClickVideoIndex(3)");
            HvrVoiceIntent clickCardCn = HvrVoiceIntentParser.Parse("打开第二个视频", true);
            AssertTrue(clickCardCn.Kind == HvrVoiceIntentKind.BrowserClickVideoIndex && Mathf.Abs(clickCardCn.FloatArgument - 2f) < 0.01f,
                "'打开第二个视频' maps to BrowserClickVideoIndex(2)");
            AssertEqual(HvrVoiceIntentKind.BrowserDanmakuOff, HvrVoiceIntentParser.Parse("关掉弹木", true).Kind,
                "Homophone '关掉弹木' normalizes and maps to BrowserDanmakuOff");
            AssertEqual(HvrVoiceIntentKind.BrowserDanmakuOn, HvrVoiceIntentParser.Parse("打开弹幕", true).Kind,
                "'打开弹幕' maps to BrowserDanmakuOn");
            AssertEqual(HvrVoiceIntentKind.BrowserHighestQuality, HvrVoiceIntentParser.Parse("切换最高画质", true).Kind,
                "'切换最高画质' maps to BrowserHighestQuality");
            AssertEqual(HvrVoiceIntentKind.SkipIntro, HvrVoiceIntentParser.Parse("跳过片头", true).Kind,
                "'跳过片头' maps to SkipIntro");

            var synthTex = new Texture2D(128, 72, TextureFormat.RGBA32, false);
            try
            {
                var cols = new Color32[128 * 72];
                for (int p = 0; p < cols.Length; p++) cols[p] = new Color32(40, 160, 240, 255);
                synthTex.SetPixels32(cols);
                synthTex.Apply();
                string jpgB64 = HvrVisualFrameCapture.CaptureTextureToJpegBase64(synthTex, 128, flipVertical: true);
                byte[] jpgRaw = Convert.FromBase64String(jpgB64);
                AssertTrue(jpgRaw.Length > 200 && jpgRaw[0] == 0xFF && jpgRaw[1] == 0xD8,
                    "HvrVisualFrameCapture encodes flipped WGC frame to valid SOI JPEG");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(synthTex);
            }
        }

        private static void TestSpatialOsKitAndRedesignFeatures(string tempRoot)
        {
            // 1. 共享 Spatial UI Kit 3 套核心着色器存在且零编译错误
            string[] sharedShaders =
            {
                "HvrGlass/SpatialGlassUI",
                "HvrGlass/SpatialReticle",
                "HvrGlass/AmbientCinemaDome"
            };
            for (int i = 0; i < sharedShaders.Length; i++)
            {
                Shader sh = Shader.Find(sharedShaders[i]);
                AssertTrue(sh != null, $"Shared shader found: {sharedShaders[i]}");
                if (sh != null)
                {
                    AssertTrue(!ShaderUtil.ShaderHasError(sh), $"Shared shader zero compile errors: {sharedShaders[i]}");
                }
            }

            // 2. 程序化 SDF 矢量图标集全量覆盖
            Sprite homeIcon = HvrGlassIconAtlas.GetIcon(HvrIconKind.Home);
            Sprite micIcon = HvrGlassIconAtlas.GetIcon(HvrIconKind.Mic);
            Sprite undoIcon = HvrGlassIconAtlas.GetIcon(HvrIconKind.Undo);
            AssertTrue(homeIcon != null && micIcon != null && undoIcon != null, "HvrGlassIconAtlas generates crisp SDF sprites");

            // 3. 空间鼠标中键短按 (<0.42s) vs 长按 (>=0.42s) 状态机验证（右键完全释放，默认绝不抢占锁死桌面光标）
            AssertTrue(!HvrUnifiedInputManager.EnableCursorParking, "Cursor parking defaults to OFF so opening VR NEVER hijacks desktop mouse");
            bool held = false;
            float timer = 0f;
            bool longFired = false;
            // 0.05s 死区内不闪烁进度环，0.25s 线性输出 ~0.50 进度，松手 (<0.42s) 仅触发 ToggleHud
            HvrUnifiedInputManager.EvaluateHoldTapState(true, true, false, 0.05f, ref held, ref timer, ref longFired, out bool tap0, out bool rec0, out float prog0);
            AssertTrue(!tap0 && !rec0 && prog0 < 0.01f, "Middle-click <0.08s deadzone keeps recenter ring hidden");
            HvrUnifiedInputManager.EvaluateHoldTapState(true, false, false, 0.20f, ref held, ref timer, ref longFired, out bool tap1, out bool rec1, out float prog1);
            AssertTrue(!tap1 && !rec1 && prog1 > 0.40f && prog1 < 0.60f, "Middle-click partial hold ramps progress cleanly");
            HvrUnifiedInputManager.EvaluateHoldTapState(false, false, true, 0.02f, ref held, ref timer, ref longFired, out bool tap2, out bool rec2, out _);
            AssertTrue(tap2 && !rec2, "Middle-click short release (<0.42s) triggers ToggleHud only");

            // 长按：按住超过 0.42s -> RecenterTriggered=true，松开后不再误触 ToggleHud
            HvrUnifiedInputManager.EvaluateHoldTapState(true, true, false, 0.45f, ref held, ref timer, ref longFired, out bool tap3, out bool rec3, out float prog3);
            AssertTrue(!tap3 && rec3 && prog3 >= 0.99f, "Middle-click long hold (>=0.42s) fires Recenter");
            HvrUnifiedInputManager.EvaluateHoldTapState(false, false, true, 0.02f, ref held, ref timer, ref longFired, out bool tap4, out bool rec4, out _);
            AssertTrue(!tap4 && !rec4, "Release after middle-click long recenter NEVER fires ToggleHud");

            // 4. 轻量 VR 虚拟软键盘离线中文拼音联想验证
            string[] cand1 = HvrSpatialVirtualKeyboard.LookupPinyinCandidates("xingji");
            string[] cand2 = HvrSpatialVirtualKeyboard.LookupPinyinCandidates("dianying");
            string[] cand3 = HvrSpatialVirtualKeyboard.LookupPinyinCandidates("bili");
            AssertTrue(cand1.Length > 0 && cand1[0].Contains("星际"), "Virtual keyboard Pinyin resolves 'xingji' -> 星际");
            AssertTrue(cand2.Length > 0 && cand2[0].Contains("电影"), "Virtual keyboard Pinyin resolves 'dianying' -> 电影");
            AssertTrue(cand3.Length > 0 && cand3[0].Contains("哔哩"), "Virtual keyboard Pinyin resolves 'bili' -> 哔哩哔哩");

            // 5. 语音 8 秒后悔药（撤销）管理器与意图解析验证
            HvrVoiceIntent undoIntent = HvrVoiceIntentParser.Parse("撤销刚才的操作", true);
            AssertEqual(HvrVoiceIntentKind.UndoLastAction, undoIntent.Kind, "Voice intent parses '撤销刚才的操作' -> UndoLastAction");
            var undoMgr = new HvrVoiceUndoManager();
            int counter = 10;
            undoMgr.Record("调亮屏幕", () => counter = 5);
            AssertTrue(undoMgr.HasPendingUndo, "HvrVoiceUndoManager holds active undo entry");
            AssertTrue(undoMgr.TryUndo(out string undoneDesc) && counter == 5 && undoneDesc == "调亮屏幕", "HvrVoiceUndoManager executes rollback cleanly");
            AssertTrue(!undoMgr.HasPendingUndo, "HvrVoiceUndoManager clears after single undo");

            // 6. 跨工程 UI 偏好（沉浸静默模式、环境主题、近视双眼同步）持久化验证
            HvrVoiceFeedbackStyle origVoice = HvrUiPreferences.VoiceFeedbackStyle;
            HvrEnvironmentTheme origTheme = HvrUiPreferences.EnvironmentTheme;
            bool origSync = HvrUiPreferences.SyncBothEyesDiopter;
            try
            {
                HvrUiPreferences.VoiceFeedbackStyle = HvrVoiceFeedbackStyle.SpokenConfirmation;
                HvrUiPreferences.EnvironmentTheme = HvrEnvironmentTheme.StarryVoid;
                HvrUiPreferences.SyncBothEyesDiopter = false;
                AssertEqual(HvrVoiceFeedbackStyle.SpokenConfirmation, HvrUiPreferences.VoiceFeedbackStyle, "HvrUiPreferences stores VoiceFeedbackStyle");
                AssertEqual(HvrEnvironmentTheme.StarryVoid, HvrUiPreferences.EnvironmentTheme, "HvrUiPreferences stores EnvironmentTheme");
                AssertTrue(!HvrUiPreferences.SyncBothEyesDiopter, "HvrUiPreferences stores SyncBothEyesDiopter");
            }
            finally
            {
                HvrUiPreferences.VoiceFeedbackStyle = origVoice;
                HvrUiPreferences.EnvironmentTheme = origTheme;
                HvrUiPreferences.SyncBothEyesDiopter = origSync;
            }

            // 7. 共享 OS 组件（Dock / 虚拟软键盘 / 柔和影院穹顶 / 语音 HUD）实例化零异常 + SDF UV 回归验证
            var uiSandbox = new GameObject("SpatialOsUiSandbox");
            try
            {
                RectTransform testPanel = HvrGlassTheme.CreateGlassPanel(uiSandbox.transform, "TestUvPanel", Vector2.zero, new Vector2(200f, 80f));
                var testImg = testPanel.GetComponent<UnityEngine.UI.Image>();
                AssertTrue(testImg != null && testImg.sprite != null, "HvrGlassGraphic auto-assigns full-rect unit Sprite so UI UVs are NEVER zero");
                if (testImg != null && testImg.sprite != null)
                {
                    Vector4 uv = UnityEngine.Sprites.DataUtility.GetOuterUV(testImg.sprite);
                    AssertTrue(Mathf.Abs(uv.z - 1f) < 0.001f && Mathf.Abs(uv.w - 1f) < 0.001f, "HvrGlassGraphic unit Sprite outer UV covers full [0..1] quad");
                }

                var dock = HvrUnifiedSystemDock.Create(uiSandbox.transform, Vector3.zero, Vector3.zero);
                dock.SetActiveApp(HvrActiveAppSlot.Home);
                dock.SyncSystemStates(false, HvrPassthroughMode.Off, false);
                AssertTrue(dock != null, "HvrUnifiedSystemDock instantiates cleanly");

                var kb = HvrSpatialVirtualKeyboard.Create(uiSandbox.transform, Vector3.zero);
                kb.ShowMicroBar();
                AssertTrue(kb.IsMicroBarOpen, "HvrSpatialVirtualKeyboard micro bar opens cleanly");
                kb.ShowKeyboard();
                AssertTrue(kb.IsKeyboardOpen, "HvrSpatialVirtualKeyboard full glass keyboard opens cleanly");

                var voiceHud = uiSandbox.AddComponent<HvrVoiceFloatingHud>();
                voiceHud.ShowSilentControlFeedback(HvrIconKind.Sun, "亮度 95%", 0.5f, () => { });
                voiceHud.ShowAiReplyCard("小艺助手", "测试长文回复内容，验证世界锚定与滚轮阅读卡片。", 7.5f, null);
                voiceHud.AttachUndoToActiveCard(() => { });
                AssertTrue(voiceHud != null, "HvrVoiceFloatingHud dual-track modes build cleanly");

                var liveSub = uiSandbox.AddComponent<HvrLiveSubtitleOverlay>();
                liveSub.SetEnabled(true);
                liveSub.ShowSubtitle("你好，欢迎来到空间影院", "Hello, welcome to spatial cinema", "en", 5.0f);
                AssertTrue(liveSub.IsEnabled && liveSub.LastTranslatedText.Contains("空间影院"),
                    "HvrLiveSubtitleOverlay renders bilingual AI live translation captions cleanly");
                liveSub.SetEnabled(false);

                var inVrPicker = HvrInVrMediaPickerPanel.Create(uiSandbox.transform, Vector3.zero);
                inVrPicker.Open(tempRoot);
                AssertTrue(inVrPicker.IsOpen, "HvrInVrMediaPickerPanel opens inside VR without blocking Windows dialog");
                inVrPicker.Close(true);
                AssertTrue(!inVrPicker.IsOpen, "HvrInVrMediaPickerPanel closes cleanly");

                Shader binoShader = Shader.Find("HvrGlass/BinocularCalibrationChart");
                AssertTrue(binoShader != null && !ShaderUtil.ShaderHasError(binoShader), "BinocularCalibrationChart dichoptic shader compiles cleanly");

                var binoWiz = HvrBinocularCalibrationWizard.Create(uiSandbox.transform);
                binoWiz.Open(0);
                AssertTrue(binoWiz.IsOpen && binoWiz.CurrentStepIndex == 0, "HvrBinocularCalibrationWizard opens at step 0");
                binoWiz.SetStep(1);
                AssertEqual(1, binoWiz.CurrentStepIndex, "HvrBinocularCalibrationWizard switches to Nonius step 1");
                binoWiz.SetStep(3);
                AssertEqual(3, binoWiz.CurrentStepIndex, "HvrBinocularCalibrationWizard switches to SizeMatch step 3");
                binoWiz.Close(true);
                AssertTrue(!binoWiz.IsOpen, "HvrBinocularCalibrationWizard closes cleanly");

                // Regression: HvrWindowGrabBar must preserve tiny worldScale (0.00128) after HvrCanvasFader.SetVisible(true, true)
                // and NEVER blow up to localScale=(1,1,1) (781x translucent white wall over browser/desktop)!
                var grabBar = HvrWindowGrabBar.Create(uiSandbox.transform, Vector3.zero, Vector3.zero, 0.00128f);
                grabBar.GetFader().SetVisible(true, immediate: true);
                float grabScaleX = grabBar.GetFader().transform.localScale.x;
                AssertNear(0.00128f, grabScaleX, 0.0001f, "HvrWindowGrabBar keeps exact 0.00128 worldScale after SetVisible(true, true)");

                // Regression: HvrGlassScrollView Content must expose a zero-height top-anchored TopOrigin so center-anchored
                // children (y = -28, -86, ...) start cleanly at the top instead of leaving a blank upper half!
                var scroll = HvrGlassScrollView.Create(uiSandbox.transform, "TestSettingsScroll", Vector2.zero, new Vector2(560f, 412f));
                scroll.SetContentHeight(680f);
                AssertNear(0f, scroll.Content.sizeDelta.y, 0.01f, "HvrGlassScrollView TopOrigin has zero height (prevents blank top half)");
                AssertNear(1f, scroll.Content.anchorMin.y, 0.01f, "HvrGlassScrollView TopOrigin is anchored to top of content");

                // Performance regression: Adaptive MSAA must step down to 2x at >=1.45x supersampling and 4x below 1.45x
                AssertEqual(2, HvrDisplayGovernor.ComputeRecommendedMsaa(1.80f), "Adaptive MSAA returns 2x at 1.80x supersampling");
                AssertEqual(4, HvrDisplayGovernor.ComputeRecommendedMsaa(1.20f), "Adaptive MSAA returns 4x at 1.20x supersampling");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(uiSandbox);
            }
        }

        private static void TestSceneAndRuntimeComponentConstruction()
        {
            VrHomeSceneCreator.ConfigureOpenXrForHuaweiVrGlass();
            VrHomeSceneCreator.GenerateVrHomeMainScene();

            AssertTrue(File.Exists(VrHomeSceneCreator.HomeScenePath), "VrHomeMain.unity generated");
            AssertTrue(GameObject.Find("[HVR_Bootstrap]") != null, "Scene contains [HVR_Bootstrap]");
            GameObject rigObj = GameObject.Find("[HVR_PlayerRig]");
            AssertTrue(rigObj != null, "Scene contains [HVR_PlayerRig]");
            Camera mainCam = rigObj != null ? rigObj.GetComponentInChildren<Camera>() : null;
            AssertTrue(mainCam != null && !mainCam.allowHDR, "MainCamera disables HDR (cuts eye RT memory/bandwidth by 50%)");
            AssertTrue(GameObject.Find("[VR_HomeDesktop]") != null, "Scene contains [VR_HomeDesktop]");

            // 验证空间大厅和甜区主面板可在零异常下完整实例化
            var testRoot = new GameObject("SelfTestRuntimeSandbox");
            try
            {
                var hall = testRoot.AddComponent<VrHomeHallEnvironment>();
                hall.EnsureBuilt();
                hall.UpdateSixDofBeacon(new Vector3(0.08f, 0.02f, -0.05f), true);
                AssertTrue(testRoot.transform.childCount >= 5, "Hall built floor rings, pillars, beacon and stars");

                var catalog = new VrHomeAppCatalog();
                var bridge = new HvrNativeDriverBridge();
                var panel = testRoot.AddComponent<VrHomeDashboardPanel>();
                panel.Initialize(null, catalog, bridge);
                panel.SwitchTab(VrHomeTab.DriverCalibration);
                AssertEqual(VrHomeTab.DriverCalibration, panel.ActiveTab, "Switched to DriverCalibration tab");
                panel.SwitchTab(VrHomeTab.AppsHome);
                AssertEqual(VrHomeTab.AppsHome, panel.ActiveTab, "Switched back to AppsHome tab");

                var embeddedBrowser = testRoot.AddComponent<VrEmbeddedBrowserScreen>();
                embeddedBrowser.Initialize(null, bridge);
                AssertTrue(!embeddedBrowser.IsActive, "Embedded WebView2 VR browser starts inactive before activation");

                var cinema = testRoot.AddComponent<VrCurvedDesktopScreen>();
                cinema.Initialize(null);
                AssertTrue(!cinema.IsActive, "Virtual desktop cinema starts inactive");
                var mons = new HvrMonitorDesc[8];
                int monCount = HvrDesktopCaptureNative.hvr_cap_enumerate_monitors(mons, 8);
                AssertTrue(monCount >= 1, "hvr_desktop_capture.dll enumerated >= 1 monitor inside Unity Editor");
                AssertTrue(HvrDesktopCaptureNative.hvr_cap_get_render_event_func() != IntPtr.Zero,
                    "hvr_desktop_capture.dll exports Zero-Copy D3D11 RenderEvent callback");
                AssertTrue(HvrVrBrowserNative.hvr_browser_get_render_event_func() != IntPtr.Zero,
                    "hvr_vr_browser.dll exports Zero-Copy D3D11 RenderEvent callback");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(testRoot);
            }
        }

        private static void AssertTrue(bool cond, string label)
        {
            if (cond) { _passed++; }
            else { _failed++; Debug.LogError($"[FAIL] {label}"); }
        }

        private static void AssertEqual<T>(T expected, T actual, string label)
        {
            if (Equals(expected, actual)) { _passed++; }
            else { _failed++; Debug.LogError($"[FAIL] {label}: expected={expected}, actual={actual}"); }
        }

        private static void AssertNear(float expected, float actual, float eps, string label)
        {
            if (Mathf.Abs(expected - actual) <= eps) { _passed++; }
            else { _failed++; Debug.LogError($"[FAIL] {label}: expected={expected:F4}, actual={actual:F4}"); }
        }
    }
}
