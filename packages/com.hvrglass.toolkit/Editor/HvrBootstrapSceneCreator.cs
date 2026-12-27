using System.Collections.Generic;
using System.IO;
using System.Linq;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace HvrGlass.Toolkit.Editor
{
    /// <summary>
    /// 一键构建华为 VR Glass 标准启动场景（包含引导器、玩家 3DoF/6DoF 自适应 Rig、双手可视化模型、90Hz 诊断悬浮窗以及 3 个空间交互测试台）。
    /// 新开案项目生成此场景后，无需连接头显直接按 Play 即可用键鼠交互测试，接上 SteamVR + 华为 VR Glass 即可真机漫游。
    /// </summary>
    public static class HvrBootstrapSceneCreator
    {
        private const string StarterScenePath = "Assets/_App/Scenes/MainVrBootstrap.unity";

        [MenuItem("HVR Glass/3. 一键生成标准开案启动场景 (Starter VR Scene)", false, 30)]
        public static void GenerateStarterVrScene()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return;
            }

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // 1. 舒适护眼光照与深色空间环境（避免大片纯白在 3K 近眼屏幕造成炫光疲劳）
            SetupErgonomicEnvironmentLighting();

            // 2. 框架核心常驻引导节点 [HVR_Bootstrap]
            HvrDeviceProfile profile = HvrProjectSetupWizard.EnsureDefaultDeviceProfileAsset();
            GameObject bootstrapGo = new GameObject("[HVR_Bootstrap]");
            HvrAppBootstrap bootstrap = bootstrapGo.AddComponent<HvrAppBootstrap>();
            SerializedObject serializedBootstrap = new SerializedObject(bootstrap);
            SerializedProperty profileProp = serializedBootstrap.FindProperty("_deviceProfile");
            if (profileProp != null)
            {
                profileProp.objectReferenceValue = profile;
                serializedBootstrap.ApplyModifiedPropertiesWithoutUndo();
            }
            bootstrapGo.AddComponent<HvrDiagnosticsHud>();

            // 3. 玩家 3DoF/6DoF 统一空间节点 [HVR_PlayerRig]
            BuildPlayerRigHierarchy();

            // 4. 空间地面与 3DoF/6DoF 射线交互验证展台 [Demo_InteractiveStage]
            BuildDemoInteractiveStage();

            // 5. 保存场景并自动加入 Build Settings
            string dir = Path.GetDirectoryName(StarterScenePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            EditorSceneManager.SaveScene(scene, StarterScenePath);
            RegisterSceneInBuildSettings(StarterScenePath);
            AssetDatabase.Refresh();

            Debug.Log($"[HVR Glass] 标准 VR 启动场景已生成并加入构建列表：{StarterScenePath}。现在直接点击顶部 Play 按钮即可开始测试！");
        }

        private static void SetupErgonomicEnvironmentLighting()
        {
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.24f, 0.30f, 0.42f);
            RenderSettings.ambientEquatorColor = new Color(0.16f, 0.19f, 0.25f);
            RenderSettings.ambientGroundColor = new Color(0.08f, 0.09f, 0.12f);

            GameObject lightGo = new GameObject("Directional Light");
            Light light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = new Color(0.96f, 0.97f, 1.0f);
            light.intensity = 1.1f;
            light.shadows = LightShadows.Soft;
            lightGo.transform.rotation = Quaternion.Euler(48f, -32f, 0f);
        }

        private static void BuildPlayerRigHierarchy()
        {
            GameObject rigGo = new GameObject("[HVR_PlayerRig]");
            rigGo.transform.position = Vector3.zero;

            GameObject camGo = new GameObject("HvrMainCamera");
            camGo.tag = "MainCamera";
            camGo.transform.SetParent(rigGo.transform, false);
            camGo.transform.localPosition = new Vector3(0f, 1.25f, 0f);
            Camera cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.05f, 0.07f, 0.11f, 1f);
            cam.nearClipPlane = 0.05f;
            camGo.AddComponent<AudioListener>();

            Transform rightAnchor = CreateHandVisualAnchor(rigGo.transform, "RightHandAnchor", new Color(0.22f, 0.65f, 0.95f));
            Transform leftAnchor = CreateHandVisualAnchor(rigGo.transform, "LeftHandAnchor", new Color(0.25f, 0.85f, 0.68f));

            HvrRigController rigCtrl = rigGo.AddComponent<HvrRigController>();
            SerializedObject so = new SerializedObject(rigCtrl);
            so.FindProperty("_mainCamera").objectReferenceValue = cam;
            so.FindProperty("_rightHandAnchor").objectReferenceValue = rightAnchor;
            so.FindProperty("_leftHandAnchor").objectReferenceValue = leftAnchor;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static Transform CreateHandVisualAnchor(Transform parent, string name, Color accentColor)
        {
            GameObject anchorGo = new GameObject(name);
            anchorGo.transform.SetParent(parent, false);

            GameObject gripModel = GameObject.CreatePrimitive(PrimitiveType.Cube);
            gripModel.name = "ControllerVisual";
            gripModel.transform.SetParent(anchorGo.transform, false);
            gripModel.transform.localPosition = new Vector3(0f, -0.015f, -0.04f);
            gripModel.transform.localScale = new Vector3(0.036f, 0.028f, 0.12f);

            Collider col = gripModel.GetComponent<Collider>();
            if (col != null)
            {
                Object.DestroyImmediate(col);
            }

            Renderer rend = gripModel.GetComponent<Renderer>();
            if (rend != null)
            {
                rend.sharedMaterial = CreatePersistentOrSceneMaterial($"{name}_Mat", accentColor);
            }

            return anchorGo.transform;
        }

        private static void BuildDemoInteractiveStage()
        {
            GameObject stageRoot = new GameObject("[Demo_InteractiveStage]");

            // 护眼深灰参考地坪
            GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "ErgonomicFloor";
            floor.transform.SetParent(stageRoot.transform, false);
            floor.transform.localScale = new Vector3(2.5f, 1f, 2.5f);
            floor.GetComponent<Renderer>().sharedMaterial =
                CreatePersistentOrSceneMaterial("FloorMat", new Color(0.11f, 0.13f, 0.17f));

            // 放置在距离玩家 2.4m 光学舒适区的 3 个可交互空间模块
            CreateInteractiveTestNode(stageRoot.transform, "InteractCube_Left", new Vector3(-0.75f, 1.15f, 2.4f), PrimitiveType.Cube);
            CreateInteractiveTestNode(stageRoot.transform, "InteractSphere_Center", new Vector3(0f, 1.20f, 2.5f), PrimitiveType.Sphere);
            CreateInteractiveTestNode(stageRoot.transform, "InteractCylinder_Right", new Vector3(0.75f, 1.15f, 2.4f), PrimitiveType.Cylinder);
        }

        private static void CreateInteractiveTestNode(Transform parent, string name, Vector3 pos, PrimitiveType shape)
        {
            GameObject node = GameObject.CreatePrimitive(shape);
            node.name = name;
            node.transform.SetParent(parent, false);
            node.transform.position = pos;
            node.transform.localScale = shape == PrimitiveType.Cylinder
                ? new Vector3(0.32f, 0.22f, 0.32f)
                : Vector3.one * 0.36f;

            node.GetComponent<Renderer>().sharedMaterial =
                CreatePersistentOrSceneMaterial($"{name}_Mat", new Color(0.22f, 0.36f, 0.58f));
            node.AddComponent<HvrInteractableBase>();
        }

        private static Material CreatePersistentOrSceneMaterial(string matName, Color color)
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

            Material mat = HvrShaderUtils.CreateLitMaterial(matName, color);
            AssetDatabase.CreateAsset(mat, assetPath);
            return mat;
        }

        private static void RegisterSceneInBuildSettings(string sceneAssetPath)
        {
            List<EditorBuildSettingsScene> scenes = EditorBuildSettings.scenes.ToList();
            if (!scenes.Any(s => s.path == sceneAssetPath))
            {
                scenes.Insert(0, new EditorBuildSettingsScene(sceneAssetPath, true));
                EditorBuildSettings.scenes = scenes.ToArray();
            }
        }
    }
}
