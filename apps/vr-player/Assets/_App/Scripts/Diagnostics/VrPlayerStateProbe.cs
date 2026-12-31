using System;
using System.Reflection;
using HvrApps.VrPlayer.Playback;
using HvrApps.VrPlayer.Projection;
using HvrApps.VrPlayer.UI;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrPlayer.Diagnostics
{
    /// <summary>
    /// vr-player 专用状态探针：独立组件自动挂载，零侵入补充播放进度、投影/立体几何、抽屉与测试图状态。
    /// </summary>
    public sealed class VrPlayerStateProbe : MonoBehaviour, IHvrAppRuntimeStateProbe
    {
        private static readonly FieldInfo TestPatternField =
            typeof(AppController).GetField("_isTestPatternActive", BindingFlags.Instance | BindingFlags.NonPublic);

        private AppController _controller;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoAttach()
        {
            if (!Application.isPlaying || Application.isBatchMode)
            {
                return;
            }

            if (FindObjectOfType<VrPlayerStateProbe>() != null)
            {
                return;
            }

            var go = new GameObject("[VrPlayerStateProbe]");
            DontDestroyOnLoad(go);
            go.AddComponent<VrPlayerStateProbe>();
        }

        public void PopulateAppState(HvrAppStateSnapshot state)
        {
            state.app = "vr-player";

            if (_controller == null)
            {
                _controller = FindObjectOfType<AppController>(true);
            }

            if (_controller == null)
            {
                return;
            }

            bool isTestPattern = TestPatternField != null && (bool)TestPatternField.GetValue(_controller);
            state.active_surface = isTestPattern ? "TestPattern" : "Player";
            state.subtitles_enabled = _controller.AreSubtitlesEnabled;

            VrPlayerControlBar bar = _controller.ControlBar;
            if (bar != null)
            {
                state.hud_visible = bar.IsHudVisible;
                state.has_open_drawer = bar.HasOpenDrawer;
                state.control_center_open = bar.IsControlCenterOpen;
            }

            VrVideoProjectionRig rig = _controller.ProjectionRig;
            if (rig != null)
            {
                state.projection = MapRigProjection(rig.ProjectionMode);
                state.stereo = MapRigStereo(rig.StereoMode);
                state.swap_eyes = rig.SwapEyes;
            }

            IVrVideoBackend backend = _controller.VideoBackend;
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
