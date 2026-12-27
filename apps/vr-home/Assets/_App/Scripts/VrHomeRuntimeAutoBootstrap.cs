using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrHome
{
    /// <summary>
    /// VR 空间桌面运行时兜底自引导器，确保在任何场景下都能自动补齐框架与 AppController。
    /// </summary>
    public static class VrHomeRuntimeAutoBootstrap
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void EnsureVrHomeRunning()
        {
            if (FindSceneComponent<AppController>() != null)
            {
                return;
            }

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

            HvrDiagnosticsHud diagHud = FindSceneComponent<HvrDiagnosticsHud>();
            if (diagHud != null)
            {
                diagHud.SetHudVisible(false);
            }

            var homeGo = new GameObject("[VR_HomeDesktop]");
            homeGo.AddComponent<AppController>();
            Debug.Log("[VR空间桌面] 已通过 VrHomeRuntimeAutoBootstrap 自动挂载空间桌面入口。");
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
