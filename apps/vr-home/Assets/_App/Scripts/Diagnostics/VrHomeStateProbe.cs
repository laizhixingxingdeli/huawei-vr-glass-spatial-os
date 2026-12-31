using HvrApps.VrHome.Browser;
using HvrApps.VrHome.Desktop;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrHome.Diagnostics
{
    /// <summary>
    /// vr-home 专用状态探针：独立组件自动挂载，零侵入补充空间主页 / 内置浏览器 / 曲面电脑屏状态。
    /// </summary>
    public sealed class VrHomeStateProbe : MonoBehaviour, IHvrAppRuntimeStateProbe
    {
        private AppController _controller;
        private VrEmbeddedBrowserScreen _browser;
        private VrCurvedDesktopScreen _desktop;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoAttach()
        {
            if (!Application.isPlaying || Application.isBatchMode)
            {
                return;
            }

            if (FindObjectOfType<VrHomeStateProbe>() != null)
            {
                return;
            }

            var go = new GameObject("[VrHomeStateProbe]");
            DontDestroyOnLoad(go);
            go.AddComponent<VrHomeStateProbe>();
        }

        public void PopulateAppState(HvrAppStateSnapshot state)
        {
            state.app = "vr-home";

            if (_controller == null) _controller = FindObjectOfType<AppController>(true);
            if (_browser == null) _browser = FindObjectOfType<VrEmbeddedBrowserScreen>(true);
            if (_desktop == null) _desktop = FindObjectOfType<VrCurvedDesktopScreen>(true);

            bool browserActive = _browser != null && _browser.IsActive;
            bool desktopActive = _desktop != null && _desktop.IsActive;

            if (browserActive)
            {
                state.active_surface = "Browser";
                state.hud_visible = _browser.IsHudVisible;
                state.virtual_keyboard_open = _browser.IsVirtualKeyboardOpen;
                state.zero_copy_active = _browser.IsZeroCopyActive;
            }
            else if (desktopActive)
            {
                state.active_surface = "DesktopMirror";
                state.zero_copy_active = _desktop.IsZeroCopyActive;
            }
            else
            {
                state.active_surface = "Home";
                state.zero_copy_active = false;
            }

            if (_controller != null && _controller.IsControlCenterOpen)
            {
                state.control_center_open = true;
                state.has_open_drawer = true;
            }
        }
    }
}
