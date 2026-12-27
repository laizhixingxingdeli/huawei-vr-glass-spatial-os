using System.IO;
using System.Linq;
using HvrGlass.Core;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace HvrGlass.Toolkit.Editor
{
    /// <summary>
    /// Unity 顶部菜单【HVR Glass】：为新开案的 VR 软件提供一键工程参数调优、OpenXR 安装与 Windows x64 独立打包。
    /// </summary>
    public static class HvrProjectSetupWizard
    {
        private const string DefaultProfileAssetPath = "Assets/_App/Config/DefaultHvrDeviceProfile.asset";
        private static AddRequest s_OpenXrAddRequest;

        [MenuItem("HVR Glass/1. 一键应用华为 VR Glass PCVR 推荐配置", false, 10)]
        public static void ApplyRecommendedPcvrSettings()
        {
            // 1. 切换目标平台至 Windows x86_64
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            {
                EditorUserBuildSettings.SwitchActiveBuildTarget(
                    BuildTargetGroup.Standalone,
                    BuildTarget.StandaloneWindows64);
            }

            // 2. 线性色彩空间与后台持续运行（防止华为 PCVR 助手或 SteamVR 切窗口时画面冻结）
            PlayerSettings.colorSpace = ColorSpace.Linear;
            PlayerSettings.runInBackground = true;

            // 3. 优先使用 Direct3D11，保障与 SteamVR / 华为 PCVR 助手合成器最佳兼容性
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(
                BuildTarget.StandaloneWindows64,
                new[] { GraphicsDeviceType.Direct3D11 });

            // 4. 物理步长对齐华为 VR Glass 90Hz (0.0111111s)
            Time.fixedDeltaTime = 1f / 90f;

            // 5. 生成默认硬件光学配置资产
            EnsureDefaultDeviceProfileAsset();

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Debug.Log("[HVR Glass] 已成功应用华为 VR Glass PCVR 推荐工程配置 (Windows x64, Linear, D3D11, RunInBackground, 90Hz FixedTimestep)！");
            EditorUtility.DisplayDialog(
                "HVR Glass 配置完成",
                "已应用华为 VR Glass (PCVR 模式) 推荐设置：\n" +
                "• 目标平台：Windows x86_64 (Direct3D 11)\n" +
                "• 色彩空间：Linear（提升 3K 屏幕明暗层次）\n" +
                "• 后台运行：开启（避免切换 SteamVR 窗口卡死）\n" +
                "• 物理步长：1/90s (0.0111s 对齐 90Hz 刷新率)\n" +
                "• 配置文件：" + DefaultProfileAssetPath,
                "确定");
        }

        [MenuItem("HVR Glass/2. 安装或更新 Unity OpenXR 官方插件", false, 20)]
        public static void InstallUnityOpenXrPackage()
        {
            if (s_OpenXrAddRequest != null && !s_OpenXrAddRequest.IsCompleted)
            {
                Debug.Log("[HVR Glass] OpenXR 插件正在安装中，请稍候...");
                return;
            }

            Debug.Log("[HVR Glass] 正在通过 Unity Package Manager 请求安装 com.unity.xr.openxr ...");
            s_OpenXrAddRequest = Client.Add("com.unity.xr.openxr");
            EditorApplication.update += MonitorOpenXrInstallProgress;
        }

        [MenuItem("HVR Glass/4. 一键打包 Windows PCVR 可执行程序 (.exe)", false, 60)]
        public static void BuildWindowsPcvrExecutable()
        {
            var enabledScenes = EditorBuildSettings.scenes
                .Where(s => s.enabled && !string.IsNullOrEmpty(s.path))
                .Select(s => s.path)
                .ToArray();

            if (enabledScenes.Length == 0)
            {
                bool createNow = EditorUtility.DisplayDialog(
                    "未检测到构建场景",
                    "当前 Build Settings 中还没有启用任何场景。是否先自动生成并注册标准 VR 启动场景？",
                    "一键生成场景并继续",
                    "取消");

                if (!createNow)
                {
                    return;
                }

                HvrBootstrapSceneCreator.GenerateStarterVrScene();
                enabledScenes = EditorBuildSettings.scenes
                    .Where(s => s.enabled && !string.IsNullOrEmpty(s.path))
                    .Select(s => s.path)
                    .ToArray();
            }

            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
            string appName = new DirectoryInfo(projectRoot).Name;
            string workspaceRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", ".."));
            string outputDir = Path.Combine(workspaceRoot, "builds", appName);
            Directory.CreateDirectory(outputDir);

            string exePath = Path.Combine(outputDir, $"{appName}.exe");

            var buildOptions = new BuildPlayerOptions
            {
                scenes = enabledScenes,
                locationPathName = exePath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            var report = BuildPipeline.BuildPlayer(buildOptions);
            if (report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded)
            {
                Debug.Log($"[HVR Glass] PCVR 构建成功：{exePath}");
                EditorUtility.RevealInFinder(exePath);
            }
            else
            {
                Debug.LogError($"[HVR Glass] PCVR 构建失败：{report.summary.result}");
            }
        }

        public static HvrDeviceProfile EnsureDefaultDeviceProfileAsset()
        {
            var existing = AssetDatabase.LoadAssetAtPath<HvrDeviceProfile>(DefaultProfileAssetPath);
            if (existing != null)
            {
                return existing;
            }

            string dir = Path.GetDirectoryName(DefaultProfileAssetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var profile = ScriptableObject.CreateInstance<HvrDeviceProfile>();
            AssetDatabase.CreateAsset(profile, DefaultProfileAssetPath);
            AssetDatabase.SaveAssets();
            return profile;
        }

        private static void MonitorOpenXrInstallProgress()
        {
            if (s_OpenXrAddRequest == null || !s_OpenXrAddRequest.IsCompleted)
            {
                return;
            }

            EditorApplication.update -= MonitorOpenXrInstallProgress;

            if (s_OpenXrAddRequest.Status == StatusCode.Success)
            {
                Debug.Log($"[HVR Glass] 成功安装 {s_OpenXrAddRequest.Result.packageId}！" +
                          "请前往 Edit -> Project Settings -> XR Plug-in Management 勾选 OpenXR，并在 Interaction Profiles 中添加 Oculus Touch / HTC Vive / Khronos Simple Controller。");
                EditorUtility.DisplayDialog(
                    "OpenXR 安装成功",
                    $"已安装 {s_OpenXrAddRequest.Result.packageId}。\n\n" +
                    "下一步：\n" +
                    "1. 打开 Project Settings -> XR Plug-in Management，勾选【OpenXR】；\n" +
                    "2. 在 OpenXR -> Interaction Profiles 中添加【Oculus Touch Controller Profile】与【Khronos Simple Controller Profile】（同时兼容华为 6DoF 游戏套件与标配 3DoF 手柄）。",
                    "打开 Project Settings");
                SettingsService.OpenProjectSettings("Project/XR Plug-in Management");
            }
            else
            {
                Debug.LogError($"[HVR Glass] 安装 OpenXR 失败：{s_OpenXrAddRequest.Error?.message}");
            }

            s_OpenXrAddRequest = null;
        }
    }
}
