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

namespace HvrApps.VrPiano.Editor
{
    /// <summary>
    /// 【HVR 空间钢琴】一键 OpenXR 配置、主场景生成与无界面 (-batchmode) 打包工具。
    /// </summary>
    public static class VrPianoSceneCreator
    {
        public const string MainScenePath = "Assets/_App/Scenes/VrPianoMain.unity";

        [MenuItem("HVR Glass/VR 空间钢琴/0. 一键配置 OpenXR", false, 50)]
        public static void ConfigureOpenXrForHuaweiVrGlass()
        {
            EnsureDualInputHandlerEnabled();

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
                    XRPackageMetadataStore.AssignLoader(
                        generalSettings.AssignedSettings,
                        loaderType,
                        BuildTargetGroup.Standalone);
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
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
#endif
        }

        [MenuItem("HVR Glass/VR 空间钢琴/1. 一键生成主场景 (VrPianoMain.unity)", false, 51)]
        public static void GenerateVrPianoMainScene()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return;
            }

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.08f, 0.11f, 0.18f, 1f);

            // 1. [HVR_Bootstrap] + 默认隐藏的诊断 HUD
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

            // 2. [HVR_PlayerRig]
            BuildPlayerRig();

            // 3. [VR_SpatialPiano]
            GameObject pianoGo = new GameObject("[VR_SpatialPiano]");
            pianoGo.AddComponent<AppController>();

            // 4. 保存场景并设为首场景
            string dir = Path.GetDirectoryName(MainScenePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            EditorSceneManager.SaveScene(scene, MainScenePath);
            RegisterSceneAsPrimaryInBuildSettings(MainScenePath);
            AssetDatabase.Refresh();

            Debug.Log($"[VR钢琴] 主场景已生成并设为首场景：{MainScenePath}");
        }

        public static void BuildVrPianoBatchMode()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            {
                EditorUserBuildSettings.SwitchActiveBuildTarget(
                    BuildTargetGroup.Standalone,
                    BuildTarget.StandaloneWindows64);
            }

            PlayerSettings.productName = "HVR空间钢琴";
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
                "Standard",
                "HvrGlass/SpatialGlassUI",
                "HvrGlass/SpatialReticle",
                "Sprites/Default",
                "Unlit/Color",
                "Unlit/Texture"
            });
            ConfigureOpenXrForHuaweiVrGlass();
            GenerateVrPianoMainScene();

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
            string workspaceRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", ".."));
            string envOutDir = System.Environment.GetEnvironmentVariable("HVR_BUILD_OUTPUT_DIR");
            string outputDir = !string.IsNullOrWhiteSpace(envOutDir)
                ? Path.GetFullPath(envOutDir)
                : Path.Combine(workspaceRoot, "builds", "vr-piano");
            Directory.CreateDirectory(outputDir);
            string exePath = Path.Combine(outputDir, "vr-piano.exe");

            var options = new BuildPlayerOptions
            {
                scenes = new[] { MainScenePath },
                locationPathName = exePath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            var report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded)
            {
                Debug.Log($"[VR钢琴] 一键批处理打包成功：{exePath} (TotalSize={report.summary.totalSize} bytes)");
            }
            else
            {
                Debug.LogError($"[VR钢琴] 一键批处理打包失败：{report.summary.result} (Errors={report.summary.totalErrors})");
                EditorApplication.Exit(1);
            }
        }

        private static void BuildPlayerRig()
        {
            GameObject rigGo = new GameObject("[HVR_PlayerRig]");
            rigGo.transform.position = Vector3.zero;

            GameObject camGo = new GameObject("HvrMainCamera");
            camGo.tag = "MainCamera";
            camGo.transform.SetParent(rigGo.transform, false);
            camGo.transform.localPosition = new Vector3(0f, 1.25f, 0f);
            Camera cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.015f, 0.022f, 0.042f, 1f);
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 80f;
            cam.allowHDR = false;
            cam.allowMSAA = true;
            camGo.AddComponent<AudioListener>();

            HvrRigController rigCtrl = rigGo.AddComponent<HvrRigController>();
            SerializedObject so = new SerializedObject(rigCtrl);
            so.FindProperty("_mainCamera").objectReferenceValue = cam;
            so.FindProperty("_enableSnapTurn").boolValue = false;
            so.ApplyModifiedPropertiesWithoutUndo();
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
                    prop.intValue = 2;
                    so.ApplyModifiedPropertiesWithoutUndo();
                    AssetDatabase.SaveAssets();
                }
            }
        }

        private static void RegisterSceneAsPrimaryInBuildSettings(string sceneAssetPath)
        {
            List<EditorBuildSettingsScene> scenes = EditorBuildSettings.scenes
                .Where(s => s.path != sceneAssetPath)
                .ToList();
            scenes.Insert(0, new EditorBuildSettingsScene(sceneAssetPath, true));
            EditorBuildSettings.scenes = scenes.ToArray();
        }
    }
}
