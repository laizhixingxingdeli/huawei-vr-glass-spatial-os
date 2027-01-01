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

namespace HvrApps.VrHome.Editor
{
    /// <summary>
    /// 【VR空间桌面】专用一键配置、建场与无界面 (-batchmode) 构建工具。
    /// </summary>
    public static class VrHomeSceneCreator
    {
        public const string HomeScenePath = "Assets/_App/Scenes/VrHomeMain.unity";

        [MenuItem("HVR Glass/VR 空间桌面/0. 一键配置 OpenXR (Single Pass + Both Input)", false, 40)]
        public static void ConfigureOpenXrForHuaweiVrGlass()
        {
            EnsureDualInputHandlerEnabled();

#if HVR_HAS_XR_MANAGEMENT && HVR_HAS_OPENXR
            bool dirtyAssets = false;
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
                dirtyAssets = true;
            }

            if (!buildTargetSettings.HasSettingsForBuildTarget(BuildTargetGroup.Standalone))
            {
                buildTargetSettings.CreateDefaultSettingsForBuildTarget(BuildTargetGroup.Standalone);
                EditorUtility.SetDirty(buildTargetSettings);
                dirtyAssets = true;
            }

            XRGeneralSettings generalSettings = buildTargetSettings.SettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (generalSettings != null)
            {
                bool generalDirty = false;
                if (!generalSettings.InitManagerOnStart)
                {
                    generalSettings.InitManagerOnStart = true;
                    generalDirty = true;
                }

                if (generalSettings.AssignedSettings == null)
                {
                    var manager = ScriptableObject.CreateInstance<XRManagerSettings>();
                    manager.name = "Standalone XRManagerSettings";
                    AssetDatabase.AddObjectToAsset(manager, buildTargetSettings);
                    generalSettings.Manager = manager;
                    generalDirty = true;
                    EditorUtility.SetDirty(buildTargetSettings);
                }

                string loaderType = typeof(OpenXRLoader).FullName;
                if (!XRPackageMetadataStore.IsLoaderAssigned(loaderType, BuildTargetGroup.Standalone))
                {
                    bool assigned = XRPackageMetadataStore.AssignLoader(
                        generalSettings.AssignedSettings,
                        loaderType,
                        BuildTargetGroup.Standalone);
                    Debug.Log($"[VR空间桌面] OpenXRLoader 自动分配结果：{assigned}");
                    generalDirty = true;
                    EditorUtility.SetDirty(buildTargetSettings);
                }

                if (generalDirty)
                {
                    EditorUtility.SetDirty(generalSettings);
                    dirtyAssets = true;
                }
            }

            FeatureHelpers.RefreshFeatures(BuildTargetGroup.Standalone);
            OpenXRSettings openXrSettings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Standalone);
            if (openXrSettings != null)
            {
                bool openXrDirty = false;
                if (openXrSettings.renderMode != OpenXRSettings.RenderMode.SinglePassInstanced)
                {
                    openXrSettings.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;
                    openXrDirty = true;
                }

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
                    if (feature != null && !feature.enabled)
                    {
                        feature.enabled = true;
                        EditorUtility.SetDirty(feature);
                        dirtyAssets = true;
                    }
                }

                if (openXrDirty)
                {
                    EditorUtility.SetDirty(openXrSettings);
                    dirtyAssets = true;
                }
                Debug.Log("[VR空间桌面] OpenXR 已配置完成：Single Pass Instanced + 3DoF/6DoF Profile。");
            }

            if (dirtyAssets)
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
            }
#else
            Debug.LogWarning("[VR空间桌面] 当前工程未安装 com.unity.xr.openxr / com.unity.xr.management，跳过 OpenXR 自动配置。");
#endif
        }

        /// <summary>
        /// 在内存中构建标准 VR 空间桌面场景（不写入磁盘，供一键生成落盘或冒烟自测复用，避免无意义改写 VrHomeMain.unity 的随机 fileID）。
        /// </summary>
        public static Scene CreateVrHomeSceneInMemory()
        {
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // 1. 低眩光暗夜空间环境光
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.06f, 0.08f, 0.12f, 1f);

            // 2. 框架引导节点 [HVR_Bootstrap] + 默认隐藏的 F12 诊断 HUD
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

            // 3. 玩家 6DoF/3DoF/桌面三模 Rig
            BuildSpatialHomePlayerRig();

            // 4. VR 空间桌面总控节点 [VR_HomeDesktop]
            GameObject homeGo = new GameObject("[VR_HomeDesktop]");
            homeGo.AddComponent<AppController>();

            return scene;
        }

        [MenuItem("HVR Glass/VR 空间桌面/1. 一键生成 VR 空间桌面主场景 (VrHomeMain.unity)", false, 41)]
        public static void GenerateVrHomeMainScene()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return;
            }

            Scene scene = CreateVrHomeSceneInMemory();

            // 5. 保存场景并设为首场景
            string dir = Path.GetDirectoryName(HomeScenePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            EditorSceneManager.SaveScene(scene, HomeScenePath);
            RegisterSceneAsPrimaryInBuildSettings(HomeScenePath);
            AssetDatabase.Refresh();

            Debug.Log($"[VR空间桌面] 主场景已生成并设为首场景：{HomeScenePath}");
        }

        /// <summary>
        /// 幂等确保主场景存在并已注册为首场景：若磁盘已存在 VrHomeMain.unity 则直接复用，避免每次构建重写随机 fileID 并破坏增量构建缓存。
        /// </summary>
        public static void EnsureVrHomeMainScene()
        {
            if (!File.Exists(HomeScenePath))
            {
                GenerateVrHomeMainScene();
            }
            else
            {
                RegisterSceneAsPrimaryInBuildSettings(HomeScenePath);
            }
        }

        /// <summary>
        /// 供 tools\build-vr-home.ps1 无界面 (-batchmode) 一键构建调用：
        /// 输出 builds\vr-home\vr-home.exe。
        /// </summary>
        public static void BuildVrHomeBatchMode()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            {
                EditorUserBuildSettings.SwitchActiveBuildTarget(
                    BuildTargetGroup.Standalone,
                    BuildTarget.StandaloneWindows64);
            }

            PlayerSettings.productName = "VR空间桌面";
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
            EnsureAlwaysIncludedShaders(new[]
            {
                "HvrGlass/DesktopScreenCas",
                "HvrGlass/SpatialGlassUI",
                "HvrGlass/SpatialReticle",
                "HvrGlass/AmbientCinemaDome",
                "HvrGlass/BinocularCalibrationChart",
                "Sprites/Default",
                "Unlit/Color",
                "Unlit/Texture"
            });
            ConfigureOpenXrForHuaweiVrGlass();
            EnsureVrHomeMainScene();

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
            string workspaceRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", ".."));
            string envOutDir = System.Environment.GetEnvironmentVariable("HVR_BUILD_OUTPUT_DIR");
            string outputDir = !string.IsNullOrWhiteSpace(envOutDir)
                ? Path.GetFullPath(envOutDir)
                : Path.Combine(workspaceRoot, "builds", "vr-home");
            Directory.CreateDirectory(outputDir);
            string exePath = Path.Combine(outputDir, "vr-home.exe");

            var options = new BuildPlayerOptions
            {
                scenes = new[] { HomeScenePath },
                locationPathName = exePath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            var report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded)
            {
                Debug.Log($"[VR空间桌面] 一键批处理打包成功：{exePath} (TotalSize={report.summary.totalSize} bytes)");
            }
            else
            {
                Debug.LogError($"[VR空间桌面] 一键批处理打包失败：{report.summary.result} (Errors={report.summary.totalErrors})");
                EditorApplication.Exit(1);
            }
        }

        private static void EnsureAlwaysIncludedShaders(string[] shaderNames)
        {
            Object[] assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/GraphicsSettings.asset");
            if (assets == null || assets.Length == 0) return;

            var so = new SerializedObject(assets[0]);
            SerializedProperty arr = so.FindProperty("m_AlwaysIncludedShaders");
            if (arr == null || !arr.isArray) return;

            bool changed = false;
            for (int i = 0; i < shaderNames.Length; i++)
            {
                Shader sh = Shader.Find(shaderNames[i]);
                if (sh == null) continue;

                bool exists = false;
                for (int j = 0; j < arr.arraySize; j++)
                {
                    if (arr.GetArrayElementAtIndex(j).objectReferenceValue == sh)
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                {
                    int idx = arr.arraySize;
                    arr.InsertArrayElementAtIndex(idx);
                    arr.GetArrayElementAtIndex(idx).objectReferenceValue = sh;
                    changed = true;
                }
            }

            if (changed)
            {
                so.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.SaveAssets();
            }
        }

        private static void EnsureDualInputHandlerEnabled()
        {
            Object[] assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset");
            if (assets != null && assets.Length > 0)
            {
                var so = new SerializedObject(assets[0]);
                SerializedProperty prop = so.FindProperty("activeInputHandler");
                if (prop != null && prop.intValue != 2)
                {
                    prop.intValue = 2; // Both (Legacy Input Manager + New Input System for OpenXR)
                    so.ApplyModifiedPropertiesWithoutUndo();
                    AssetDatabase.SaveAssets();
                    Debug.Log("[VR空间桌面] 已将 ProjectSettings.activeInputHandler 设为 2 (Both)。");
                }
            }
        }

        private static void BuildSpatialHomePlayerRig()
        {
            GameObject rigGo = new GameObject("[HVR_PlayerRig]");
            rigGo.transform.position = Vector3.zero;

            GameObject camGo = new GameObject("HvrMainCamera");
            camGo.tag = "MainCamera";
            camGo.transform.SetParent(rigGo.transform, false);
            camGo.transform.localPosition = new Vector3(0f, 1.25f, 0f);
            Camera cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.016f, 0.024f, 0.042f, 1f);
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 120f;
            cam.allowHDR = false;
            cam.allowMSAA = true;
            camGo.AddComponent<AudioListener>();

            Transform rightAnchor = CreateControllerAnchor(rigGo.transform, "RightHandAnchor", new Color(0.20f, 0.68f, 0.96f));
            Transform leftAnchor = CreateControllerAnchor(rigGo.transform, "LeftHandAnchor", new Color(0.24f, 0.88f, 0.66f));

            HvrRigController rigCtrl = rigGo.AddComponent<HvrRigController>();
            SerializedObject so = new SerializedObject(rigCtrl);
            so.FindProperty("_mainCamera").objectReferenceValue = cam;
            so.FindProperty("_rightHandAnchor").objectReferenceValue = rightAnchor;
            so.FindProperty("_leftHandAnchor").objectReferenceValue = leftAnchor;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static Transform CreateControllerAnchor(Transform parent, string name, Color accentColor)
        {
            GameObject anchorGo = new GameObject(name);
            anchorGo.transform.SetParent(parent, false);

            GameObject gripModel = GameObject.CreatePrimitive(PrimitiveType.Cube);
            gripModel.name = "ControllerVisual";
            gripModel.transform.SetParent(anchorGo.transform, false);
            gripModel.transform.localPosition = new Vector3(0f, -0.015f, -0.04f);
            gripModel.transform.localScale = new Vector3(0.032f, 0.024f, 0.11f);

            Collider col = gripModel.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.DestroyImmediate(col);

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
            if (!Directory.Exists(matDir)) Directory.CreateDirectory(matDir);

            string assetPath = $"{matDir}/{matName}.mat";
            Material existing = AssetDatabase.LoadAssetAtPath<Material>(assetPath);
            if (existing != null) return existing;

            Material mat = HvrShaderUtils.CreateUnlitTransparentMaterial(matName, color);
            AssetDatabase.CreateAsset(mat, assetPath);
            return mat;
        }

        private static void RegisterSceneAsPrimaryInBuildSettings(string sceneAssetPath)
        {
            EditorBuildSettingsScene[] current = EditorBuildSettings.scenes;
            if (current != null &&
                current.Length > 0 &&
                current[0].enabled &&
                string.Equals(current[0].path, sceneAssetPath, System.StringComparison.Ordinal))
            {
                return;
            }

            List<EditorBuildSettingsScene> scenes = (current ?? System.Array.Empty<EditorBuildSettingsScene>())
                .Where(s => s.path != sceneAssetPath)
                .ToList();
            scenes.Insert(0, new EditorBuildSettingsScene(sceneAssetPath, true));
            EditorBuildSettings.scenes = scenes.ToArray();
        }
    }
}
