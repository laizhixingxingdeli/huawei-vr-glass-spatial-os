using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// VR 钢琴运行时兜底自引导器，确保在任何场景下都能自动挂载框架与 AppController。
    /// </summary>
    public static class VrPianoRuntimeAutoBootstrap
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void EnsureVrPianoRunning()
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

            var appGo = new GameObject("[VR_SpatialPiano]");
            appGo.AddComponent<AppController>();
            Debug.Log("[VR钢琴] 已通过 VrPianoRuntimeAutoBootstrap 自动挂载空间钢琴入口。");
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
