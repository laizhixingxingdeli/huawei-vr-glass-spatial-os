using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrPlayer
{
    /// <summary>
    /// 运行时兜底自引导器：
    /// 即使开发者直接按工作区通用 SOP（HVR Glass -> 1, 2, 3 生成 MainVrBootstrap.unity）运行，
    /// 本引导器也会在场景加载后自动隐藏通用沙盒演示台、默认折叠 F12 诊断窗并挂载 [VR_VideoPlayer] + AppController，
    /// 确保无论使用专用播放器场景还是通用启动场景均可开箱即用。
    /// </summary>
    public static class VrPlayerRuntimeAutoBootstrap
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void EnsureVrPlayerRunning()
        {
            if (FindSceneComponent<AppController>() != null)
            {
                return;
            }

            // 如果当前是通用沙盒启动场景，自动隐藏演示立方体展台以免遮挡电影巨幕
            GameObject demoStage = GameObject.Find("[Demo_InteractiveStage]");
            if (demoStage != null)
            {
                demoStage.SetActive(false);
            }

            // 如果场景里尚未挂载框架引导或 Rig，自动补齐最小可用节点
            if (FindSceneComponent<HvrAppBootstrap>() == null)
            {
                var bootstrapGo = new GameObject("[HVR_Bootstrap]");
                bootstrapGo.AddComponent<HvrAppBootstrap>();
                bootstrapGo.AddComponent<HvrDiagnosticsHud>();
            }

            if (FindSceneComponent<HvrRigController>() == null)
            {
                var rigGo = new GameObject("[HVR_PlayerRig]");
                rigGo.AddComponent<HvrRigController>();
            }

            // 观影模式下默认收起 F12 诊断 HUD（仍可随时按 F12 / 手柄菜单键唤出）
            HvrDiagnosticsHud diagHud = FindSceneComponent<HvrDiagnosticsHud>();
            if (diagHud != null)
            {
                diagHud.SetHudVisible(false);
            }

            var playerGo = new GameObject("[VR_VideoPlayer]");
            playerGo.AddComponent<AppController>();

            Debug.Log("[VR视频播放器] 已通过 VrPlayerRuntimeAutoBootstrap 自动挂载播放器业务入口。");
        }

        private static T FindSceneComponent<T>() where T : Object
        {
#if UNITY_2023_1_OR_NEWER
            return Object.FindFirstObjectByType<T>();
#else
            return Object.FindObjectOfType<T>();
#endif
        }
    }
}
