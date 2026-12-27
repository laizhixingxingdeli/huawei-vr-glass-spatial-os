using System.Collections.Generic;
using System.IO;
using System.Linq;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.Toolkit.Editor;
using HvrGlass.UI;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
#if HVR_HAS_XR_MANAGEMENT
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEngine.XR.Management;
#endif
#if HVR_HAS_OPENXR
using UnityEditor.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.Features.Interactions;
#endif

namespace HvrApps.VrPlayer.Editor
{
    /// <summary>
    /// VR 视频播放器专用一键配置与建场打包工具（集成至顶部菜单 HVR Glass -> VR 视频播放器）。
    /// 支持编辑器点击与 tools\build-vr-player.ps1 无界面 (-batchmode) 全自动构建。
    /// </summary>
    public static class VrPlayerSceneCreator
    {
        private const string PlayerScenePath = "Assets/_App/Scenes/VrPlayerMain.unity";

        [MenuItem("HVR Glass/VR 视频播放器/0. 一键配置 OpenXR (Single Pass + 3DoF/6DoF)", false, 44)]
        public static void ConfigureOpenXrForHuaweiVrGlass()
        {
#if HVR_HAS_XR_MANAGEMENT && HVR_HAS_OPENXR
            if (!Directory.Exists("Assets/XR"))
            {
                Directory.CreateDirectory("Assets/XR");
                AssetDatabase.Refresh();
            }

            if (!EditorBuildSettings.TryGetConfigObject(
                    XRGeneralSettings.k_SettingsKey,
                    out XRGeneralSettingsPerBuildTarget buildTargetSettings) || buildTargetSettings == null)
            {
                const string settingsPath = "Assets/XR/XRGeneralSettingsPerBuildTarget.asset";
                buildTargetSettings = AssetDatabase.LoadAssetAtPath<XRGeneralSettingsPerBuildTarget>(settingsPath);
                if (buildTargetSettings == null)
                {
                    buildTargetSettings = ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
                    AssetDatabase.CreateAsset(buildTargetSettings, settingsPath);
                }

                EditorBuildSettings.AddConfigObject(XRGeneralSettings.k_SettingsKey, buildTargetSettings, true);
            }

            if (!buildTargetSettings.HasSettingsForBuildTarget(BuildTargetGroup.Standalone))
            {
                buildTargetSettings.CreateDefaultSettingsForBuildTarget(BuildTargetGroup.Standalone);
            }

            XRGeneralSettings generalSettings = buildTargetSettings.SettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (generalSettings != null)
            {
                generalSettings.InitManagerOnStart = true;

                if (generalSettings.AssignedSettings == null)
                {
                    var manager = ScriptableObject.CreateInstance<XRManagerSettings>();
                    manager.name = "Standalone XRManagerSettings";
                    AssetDatabase.AddObjectToAsset(manager, buildTargetSettings);
                    generalSettings.Manager = manager;
                }

                string loaderType = typeof(OpenXRLoader).FullName;
                if (!XRPackageMetadataStore.IsLoaderAssigned(loaderType, BuildTargetGroup.Standalone))
                {
                    bool assigned = XRPackageMetadataStore.AssignLoader(
                        generalSettings.AssignedSettings,
                        loaderType,
                        BuildTargetGroup.Standalone);
                    Debug.Log($"[VR视频播放器] OpenXRLoader 自动分配结果：{assigned}");
                }

                EditorUtility.SetDirty(generalSettings);
                EditorUtility.SetDirty(buildTargetSettings);
            }

            FeatureHelpers.RefreshFeatures(BuildTargetGroup.Standalone);
            OpenXRSettings openXrSettings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Standalone);
            if (openXrSettings != null)
            {
                openXrSettings.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;

                string[] profileIds =
                {
                    OculusTouchControllerProfile.featureId,
                    HTCViveControllerProfile.featureId,
                    KHRSimpleControllerProfile.featureId
                };

                for (int i = 0; i < profileIds.Length; i++)
                {
                    OpenXRFeature feature = FeatureHelpers.GetFeatureWithIdForBuildTarget(
                        BuildTargetGroup.Standalone,
                        profileIds[i]);
                    if (feature != null)
                    {
                        feature.enabled = true;
                        EditorUtility.SetDirty(feature);
                    }
                }

                EditorUtility.SetDirty(openXrSettings);
                Debug.Log("[VR视频播放器] OpenXR 已配置完成：Single Pass Instanced + Oculus Touch / HTC Vive / Khronos Simple 交互配置。");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
#else
            Debug.LogWarning("[VR视频播放器] 当前工程未安装 com.unity.xr.openxr / com.unity.xr.management，跳过 OpenXR 自动配置。");
#endif
        }

        [MenuItem("HVR Glass/VR 视频播放器/1. 一键生成 VR 播放器主场景 (VrPlayerMain.unity)", false, 45)]
        public static void GenerateVrPlayerMainScene()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return;
            }

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // 1. 纯暗影院环境光（降低华为 VR Glass 短焦镜片眩光）
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.08f, 0.09f, 0.12f, 1f);

            // 2. 框架常驻引导节点 [HVR_Bootstrap] + 默认隐藏的 F12 诊断 HUD
            HvrDeviceProfile profile = HvrProjectSetupWizard.EnsureDefaultDeviceProfileAsset();
            GameObject bootstrapGo = new GameObject("[HVR_Bootstrap]");
            HvrAppBootstrap bootstrap = bootstrapGo.AddComponent<HvrAppBootstrap>();
            SerializedObject bootstrapSo = new SerializedObject(bootstrap);
            SerializedProperty profileProp = bootstrapSo.FindProperty("_deviceProfile");
            if (profileProp != null)
            {
                profileProp.objectReferenceValue = profile;
                bootstrapSo.ApplyModifiedPropertiesWithoutUndo();
            }

            HvrDiagnosticsHud diagHud = bootstrapGo.AddComponent<HvrDiagnosticsHud>();
            SerializedObject diagSo = new SerializedObject(diagHud);
            SerializedProperty visibleProp = diagSo.FindProperty("_visibleOnStart");
            if (visibleProp != null)
            {
                visibleProp.boolValue = false;
                diagSo.ApplyModifiedPropertiesWithoutUndo();
            }

            // 3. 玩家 3DoF/6DoF/键鼠三模空间节点 [HVR_PlayerRig]
            BuildCinemaPlayerRig();

            // 4. VR 视频播放器核心业务节点 [VR_VideoPlayer]
            GameObject playerGo = new GameObject("[VR_VideoPlayer]");
            playerGo.AddComponent<AppController>();

            // 5. 保存场景并置顶加入 Build Settings
            string dir = Path.GetDirectoryName(PlayerScenePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            EditorSceneManager.SaveScene(scene, PlayerScenePath);
            RegisterSceneAsPrimaryInBuildSettings(PlayerScenePath);
            AssetDatabase.Refresh();

            Debug.Log($"[VR视频播放器] 主场景已生成并设为首场景：{PlayerScenePath}。");
        }

        /// <summary>
        /// 供 tools\build-vr-player.ps1 无界面 (-batchmode) 一键构建调用：
        /// 自动应用 PCVR 推荐配置、启用 OpenXR Single Pass + 3DoF/6DoF Profile、生成 VrPlayerMain.unity 并输出 builds\vr-player\vr-player.exe。
        /// </summary>
        public static void BuildVrPlayerBatchMode()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            {
                EditorUserBuildSettings.SwitchActiveBuildTarget(
                    BuildTargetGroup.Standalone,
                    BuildTarget.StandaloneWindows64);
            }

            PlayerSettings.productName = "VR视频播放器";
            PlayerSettings.companyName = "HvrGlassWorkspace";
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultIsNativeResolution = false;
            PlayerSettings.defaultScreenWidth = 1280;
            PlayerSettings.defaultScreenHeight = 720;
            PlayerSettings.resizableWindow = true;
            PlayerSettings.colorSpace = ColorSpace.Linear;
            PlayerSettings.runInBackground = true;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(
                BuildTarget.StandaloneWindows64,
                new[] { UnityEngine.Rendering.GraphicsDeviceType.Direct3D11 });
            Time.fixedDeltaTime = 1f / 90f;

            HvrProjectSetupWizard.EnsureDefaultDeviceProfileAsset();
            ConfigureOpenXrForHuaweiVrGlass();
            EnsureAlwaysIncludedShaders();

            if (!File.Exists(PlayerScenePath))
            {
                GenerateVrPlayerMainScene();
            }
            else
            {
                RegisterSceneAsPrimaryInBuildSettings(PlayerScenePath);
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
            string workspaceRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", ".."));
            string outputDir = Path.Combine(workspaceRoot, "builds", "vr-player");
            Directory.CreateDirectory(outputDir);
            string exePath = Path.Combine(outputDir, "vr-player.exe");

            var options = new BuildPlayerOptions
            {
                scenes = new[] { PlayerScenePath },
                locationPathName = exePath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            var report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded)
            {
                Debug.Log($"[VR视频播放器] 一键批处理打包成功：{exePath} (TotalSize={report.summary.totalSize} bytes)");
            }
            else
            {
                Debug.LogError($"[VR视频播放器] 一键批处理打包失败：{report.summary.result} (Errors={report.summary.totalErrors})");
                EditorApplication.Exit(1);
            }
        }

        [MenuItem("HVR Glass/VR 视频播放器/2. 打开示例视频目录 (StreamingAssets)", false, 46)]
        public static void OpenSampleVideosFolder()
        {
            string streamingDir = Application.streamingAssetsPath;
            if (!Directory.Exists(streamingDir))
            {
                Directory.CreateDirectory(streamingDir);
                AssetDatabase.Refresh();
            }

            EditorUtility.RevealInFinder(streamingDir);
        }

        private static void BuildCinemaPlayerRig()
        {
            GameObject rigGo = new GameObject("[HVR_PlayerRig]");
            rigGo.transform.position = Vector3.zero;

            GameObject camGo = new GameObject("HvrMainCamera");
            camGo.tag = "MainCamera";
            camGo.transform.SetParent(rigGo.transform, false);
            camGo.transform.localPosition = new Vector3(0f, 1.25f, 0f);
            Camera cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.018f, 0.022f, 0.035f, 1f);
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 150f;
            cam.allowHDR = false;
            cam.allowMSAA = true;
            camGo.AddComponent<AudioListener>();

            Transform rightAnchor = CreateMinimalControllerAnchor(rigGo.transform, "RightHandAnchor", new Color(0.20f, 0.62f, 0.92f));
            Transform leftAnchor = CreateMinimalControllerAnchor(rigGo.transform, "LeftHandAnchor", new Color(0.22f, 0.80f, 0.64f));

            HvrRigController rigCtrl = rigGo.AddComponent<HvrRigController>();
            SerializedObject so = new SerializedObject(rigCtrl);
            so.FindProperty("_mainCamera").objectReferenceValue = cam;
            so.FindProperty("_rightHandAnchor").objectReferenceValue = rightAnchor;
            so.FindProperty("_leftHandAnchor").objectReferenceValue = leftAnchor;

            // 观影场景关闭摇杆 30° 瞬转，将摇杆左右让给快进/快退 ±10s、上下让给音量调节
            SerializedProperty snapTurnProp = so.FindProperty("_enableSnapTurn");
            if (snapTurnProp != null)
            {
                snapTurnProp.boolValue = false;
            }

            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static Transform CreateMinimalControllerAnchor(Transform parent, string name, Color accentColor)
        {
            GameObject anchorGo = new GameObject(name);
            anchorGo.transform.SetParent(parent, false);

            GameObject gripModel = GameObject.CreatePrimitive(PrimitiveType.Cube);
            gripModel.name = "ControllerVisual";
            gripModel.transform.SetParent(anchorGo.transform, false);
            gripModel.transform.localPosition = new Vector3(0f, -0.015f, -0.04f);
            gripModel.transform.localScale = new Vector3(0.032f, 0.024f, 0.11f);

            Collider col = gripModel.GetComponent<Collider>();
            if (col != null)
            {
                UnityEngine.Object.DestroyImmediate(col);
            }

            Renderer rend = gripModel.GetComponent<Renderer>();
            if (rend != null)
            {
                rend.sharedMaterial = CreatePersistentMaterial($"{name}_Mat", accentColor);
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }

            return anchorGo.transform;
        }

        private static Material CreatePersistentMaterial(string matName, Color color)
        {
            const string matDir = "Assets/_App/Materials";
            if (!Directory.Exists(matDir))
            {
                Directory.CreateDirectory(matDir);
            }

            string assetPath = $"{matDir}/{matName}.mat";
            Material existing = AssetDatabase.LoadAssetAtPath<Material>(assetPath);
            if (existing != null)
            {
                return existing;
            }

            Material mat = HvrShaderUtils.CreateUnlitTransparentMaterial(matName, color);
            AssetDatabase.CreateAsset(mat, assetPath);
            return mat;
        }

        private static void RegisterSceneAsPrimaryInBuildSettings(string sceneAssetPath)
        {
            List<EditorBuildSettingsScene> scenes = EditorBuildSettings.scenes
                .Where(s => s.path != sceneAssetPath)
                .ToList();
            scenes.Insert(0, new EditorBuildSettingsScene(sceneAssetPath, true));
            EditorBuildSettings.scenes = scenes.ToArray();
        }

        private static void EnsureAlwaysIncludedShaders()
        {
            string[] requiredShaderNames =
            {
                "HvrGlass/SpatialGlassUI",
                "HvrGlass/SpatialReticle",
                "HvrGlass/AmbientCinemaDome",
                "HvrGlass/BinocularCalibrationChart",
                "HvrApps/VrPlayer/VrVideoProjection",
                "HvrApps/VrPlayer/StereoDisparityStrip",
                "Sprites/Default",
                "Unlit/Color",
                "Unlit/Texture",
                "UI/Default"
            };

            UnityEngine.Object graphicsSettings = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("ProjectSettings/GraphicsSettings.asset");
            if (graphicsSettings == null) return;

            var so = new SerializedObject(graphicsSettings);
            SerializedProperty prop = so.FindProperty("m_AlwaysIncludedShaders");
            if (prop == null || !prop.isArray) return;

            bool modified = false;
            foreach (string shaderName in requiredShaderNames)
            {
                Shader shader = Shader.Find(shaderName);
                if (shader == null) continue;

                bool exists = false;
                for (int i = 0; i < prop.arraySize; i++)
                {
                    if (prop.GetArrayElementAtIndex(i).objectReferenceValue == shader)
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                {
                    int idx = prop.arraySize;
                    prop.InsertArrayElementAtIndex(idx);
                    prop.GetArrayElementAtIndex(idx).objectReferenceValue = shader;
                    modified = true;
                }
            }

            if (modified)
            {
                so.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.SaveAssets();
            }
        }
    }
}
