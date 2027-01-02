using System;
using HvrApps.VrHome.Browser;
using HvrApps.VrHome.Cinema;
using HvrApps.VrHome.Desktop;
using HvrGlass.Player;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Player.UI;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrHome.Diagnostics
{
    /// <summary>
    /// vr-home 专用状态探针：独立组件自动挂载，零侵入补充空间主页 / 内置浏览器 / 曲面电脑屏 / 同进程 3D 影院状态。
    /// </summary>
    public sealed class VrHomeStateProbe : MonoBehaviour, IHvrAppRuntimeStateProbe
    {
        private AppController _controller;
        private VrEmbeddedBrowserScreen _browser;
        private VrCurvedDesktopScreen _desktop;
        private VrHomeEmbeddedCinemaHost _cinemaHost;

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
            if (_cinemaHost == null) _cinemaHost = FindObjectOfType<VrHomeEmbeddedCinemaHost>(true);

            if (_browser != null)
            {
                state.browser_keep_alive = _browser.IsNativeBrowserAlive;
                state.browser_muted = _browser.IsMuted;
                state.browser_url = _browser.CurrentUrl ?? string.Empty;
            }

            bool cinemaActive = _cinemaHost != null && _cinemaHost.IsCinemaActive;
            bool browserActive = _browser != null && _browser.IsActive;
            bool desktopActive = _desktop != null && _desktop.IsActive;

            if (cinemaActive)
            {
                HvrCinemaPlayerController session = _cinemaHost.CinemaController;
                state.active_surface = (session != null && session.IsTestPatternActive) ? "TestPattern" : "Cinema3D";
                state.zero_copy_active = false;

                if (session != null)
                {
                    state.subtitles_enabled = session.AreSubtitlesEnabled;
                    VrPlayerControlBar bar = session.ControlBar;
                    if (bar != null)
                    {
                        state.hud_visible = bar.IsHudVisible;
                        state.has_open_drawer = bar.HasOpenDrawer;
                        state.control_center_open = bar.IsControlCenterOpen;
                    }

                    VrVideoProjectionRig rig = session.ProjectionRig;
                    if (rig != null)
                    {
                        state.projection = MapRigProjection(rig.ProjectionMode);
                        state.stereo = MapRigStereo(rig.StereoMode);
                        state.swap_eyes = rig.SwapEyes;
                    }

                    IVrVideoBackend backend = session.VideoBackend;
                    state.cinema_decoder_active = backend != null;
                    if (backend != null)
                    {
                        state.playback_state = backend.State.ToString();
                        state.is_playing = backend.IsPlaying;
                        state.playback_time_sec = Math.Round(backend.CurrentTimeSeconds, 2);
                        state.playback_duration_sec = Math.Round(backend.DurationSeconds, 2);
                        state.playback_speed = Mathf.Round(backend.PlaybackSpeed * 100f) / 100f;
                        state.media_title = backend.DisplayTitle ?? string.Empty;
                    }
                }
                return;
            }

            state.cinema_decoder_active = _cinemaHost != null &&
                                          _cinemaHost.CinemaController != null &&
                                          _cinemaHost.CinemaController.VideoBackend != null;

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

        private static string MapRigProjection(VrProjectionMode mode)
        {
            switch (mode)
            {
                case VrProjectionMode.Flat2D: return "Flat2D";
                case VrProjectionMode.Hemisphere180: return "VR180";
                case VrProjectionMode.Sphere360: return "Sphere360";
                case VrProjectionMode.Fisheye180: return "Fisheye180";
                case VrProjectionMode.Eac360: return "EAC360";
                default: return mode.ToString();
            }
        }

        private static string MapRigStereo(VrStereoMode mode)
        {
            switch (mode)
            {
                case VrStereoMode.Mono: return "Mono";
                case VrStereoMode.SideBySide: return "SBS";
                case VrStereoMode.TopBottom: return "TB";
                default: return mode.ToString();
            }
        }
    }
}
