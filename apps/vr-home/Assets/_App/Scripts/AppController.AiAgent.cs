using System;
using HvrApps.VrHome.Browser;
using HvrApps.VrHome.Desktop;
using HvrApps.VrHome.Driver;
using HvrApps.VrHome.Launcher;
using HvrApps.VrHome.Spatial;
using HvrApps.VrHome.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;


namespace HvrApps.VrHome
{
    public sealed partial class AppController
    {
        private void DispatchAiAssistantQuery(string query, HvrAiVisualSource visualSource)
        {
            if (_voiceService == null) _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);

            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;
            bool desktopOpen = _virtualCinema != null && _virtualCinema.IsActive;
            string imageB64 = string.Empty;

            if (visualSource == HvrAiVisualSource.ActiveScreen)
            {
                if (browserOpen) imageB64 = _embeddedBrowser.CaptureBrowserFrameJpegBase64();
                else if (desktopOpen) imageB64 = _virtualCinema.CaptureDesktopFrameJpegBase64();
            }

            var ctx = new HvrAiAppContext
            {
                app = "vr-home",
                active_view = browserOpen ? "browser" : (desktopOpen ? "desktop_cinema" : "dashboard"),
                current_url = browserOpen ? (_embeddedBrowser.CurrentUrl ?? string.Empty) : string.Empty,
                current_title = browserOpen ? (_embeddedBrowser.CurrentTitle ?? string.Empty) : "HVR 空间主页",
                reclined_mode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                bare_glasses_166g = _driverBridge != null && _driverBridge.HasFreshTelemetry
                    ? _driverBridge.Telemetry.bare_glasses_mode
                    : HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                passthrough_mode = (int)_activePassthroughMode,
                left_diopter_deg = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : HvrPassthroughRuntimeBridge.LeftDiopterDeg,
                right_diopter_deg = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : HvrPassthroughRuntimeBridge.RightDiopterDeg,
                brightness = _driverBridge != null ? _driverBridge.OpticsConfig.brightness : 1.12f,
                sharpness = _driverBridge != null ? _driverBridge.OpticsConfig.sharpness : 0.55f,
                render_scale = ActiveEyeRenderScale,
                eye_pixel_size = Mathf.RoundToInt(1600f * ActiveEyeRenderScale),
                ipd_mm = _driverBridge != null ? (_driverBridge.OpticsConfig.ipd_meters * 1000f) : 64.0f,
                distortion_enabled = _driverBridge == null || _driverBridge.OpticsConfig.distortion_enabled,
                screen_distance_m = browserOpen ? _embeddedBrowser.ScreenDistanceMeters : 2.65f,
                web_zoom_pct = browserOpen ? _embeddedBrowser.CurrentWebZoomPercent : 155,
                comfort_panel_open = IsControlCenterOpen,
                is_playing = browserOpen,
                recent_video_count = _catalog != null ? _catalog.RecentVideos.Count : 0,
                recent_video_titles = BuildRecentVideosSummary(),
                compositor_fps = _driverBridge != null && _driverBridge.HasFreshTelemetry && _driverBridge.Telemetry.compositor_fps > 1f
                    ? _driverBridge.Telemetry.compositor_fps
                    : (1f / Mathf.Max(0.001f, Time.smoothDeltaTime)),
                vio_tracking_active = _driverBridge != null && _driverBridge.HasFreshTelemetry && _driverBridge.Telemetry.vio_tracking_active,
                tracking_mode = _driverBridge != null && _driverBridge.HasFreshTelemetry
                    ? _driverBridge.GetFriendlyTrackingModeLabel()
                    : (_trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "Desktop"),
                video_resolution = browserOpen ? "2560x1440 (WebView2)" : (desktopOpen ? "Desktop Mirror" : string.Empty),
                live_subtitles_enabled = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled,
                last_system_notice = _lastSystemNotice ?? string.Empty
            };

            _voiceService.AskAiAssistant(query, visualSource, imageB64, ctx);
        }

        private string BuildRecentVideosSummary()
        {
            if (_catalog == null || _catalog.RecentVideos.Count == 0) return string.Empty;
            var sb = new System.Text.StringBuilder(256);
            int max = Mathf.Min(6, _catalog.RecentVideos.Count);
            for (int i = 0; i < max; i++)
            {
                VrRecentVideoEntry v = _catalog.RecentVideos[i];
                if (i > 0) sb.Append("; ");
                sb.Append(i + 1).Append('.').Append(v.DisplayTitle);
                if (v.DurationSeconds > 1.0)
                {
                    int pct = Mathf.RoundToInt(Mathf.Clamp01((float)(v.LastPositionSeconds / v.DurationSeconds)) * 100f);
                    sb.Append('(').Append(pct).Append("%)");
                }
            }
            return sb.ToString();
        }

        private void HandleAiResponseReady(HvrAiAssistantResponse resp)
        {
            SyncVoiceAndPassthroughUi();
            if (IsEmbeddedCinemaActive)
            {
                _embeddedCinema.ForwardAiResponse(resp);
                return;
            }
            if (resp != null && resp.actions != null && resp.actions.Length > 0)
            {
                ExecuteAiAgentActions(resp.actions);
            }
        }

        public int ExecuteAiAgentActions(HvrAiAgentAction[] actions)
        {
            if (actions == null || actions.Length == 0) return 0;

            // 快照可逆硬件/场景状态，使多步场景宏（如“睡觉看片了”）支持一键完整撤销！
            float snapBr = _driverBridge != null ? _driverBridge.OpticsConfig.brightness : 1.12f;
            float snapSh = _driverBridge != null ? _driverBridge.OpticsConfig.sharpness : 0.55f;
            float snapIpd = _driverBridge != null ? (_driverBridge.OpticsConfig.ipd_meters * 1000f) : 64.0f;
            bool snapDist = _driverBridge == null || _driverBridge.OpticsConfig.distortion_enabled;
            float snapK1 = _driverBridge != null ? _driverBridge.OpticsConfig.k1_green : 0.048f;
            bool snapVio = _driverBridge == null || _driverBridge.HidConfig.enable_stereo_vio_6dof;
            float snapRs = ActiveEyeRenderScale;
            bool snapRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
            HvrPassthroughMode snapPt = _activePassthroughMode;
            bool snapLights = _hallEnvironment != null && _hallEnvironment.IsLightsOut;
            float snapDistM = _embeddedBrowser != null ? _embeddedBrowser.ScreenDistanceMeters : 2.65f;
            float snapCurve = _embeddedBrowser != null ? _embeddedBrowser.ScreenCurvatureDeg : 22f;
            int snapZoom = _embeddedBrowser != null ? _embeddedBrowser.CurrentWebZoomPercent : 175;
            float snapDiopL = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : HvrPassthroughRuntimeBridge.LeftDiopterDeg;
            float snapDiopR = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : HvrPassthroughRuntimeBridge.RightDiopterDeg;
            bool snapLiveSub = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled;
            bool anyReversibleChanged = false;

            int executed = 0;
            for (int i = 0; i < actions.Length; i++)
            {
                HvrAiAgentAction act = actions[i];
                if (act == null || string.IsNullOrWhiteSpace(act.tool)) continue;

                string tool = act.tool.Trim().ToLowerInvariant();
                bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;

                switch (tool)
                {
                    case "search_bilibili":
                        if (!string.IsNullOrWhiteSpace(act.query))
                        {
                            if (!browserOpen) EnterEmbeddedBrowser(null);
                            _embeddedBrowser?.SearchOnBilibili(act.query);
                            executed++;
                        }
                        break;
                    case "search_youtube":
                        if (!string.IsNullOrWhiteSpace(act.query))
                        {
                            if (!browserOpen) EnterEmbeddedBrowser(null);
                            _embeddedBrowser?.SearchOnYouTube(act.query);
                            executed++;
                        }
                        break;
                    case "navigate_url":
                        if (string.Equals(act.url, "desktop_mirror", StringComparison.OrdinalIgnoreCase)) { EnterVirtualDesktopCinema(); executed++; }
                        else if (string.Equals(act.url, "browser", StringComparison.OrdinalIgnoreCase)) { EnterEmbeddedBrowser(null); executed++; }
                        else if (IsSupportedOnlineUrl(act.url)) { EnterEmbeddedBrowser(act.url.Trim()); executed++; }
                        break;
                    case "browser_action":
                    {
                        string bcmd = (act.command ?? string.Empty).Trim().ToLowerInvariant();
                        if (bcmd == "open") { EnterEmbeddedBrowser(null); executed++; }
                        else if (browserOpen)
                        {
                            if (bcmd == "back") _embeddedBrowser.GoBackInBrowser();
                            else if (bcmd == "forward") _embeddedBrowser.GoForwardInBrowser();
                            else if (bcmd == "reload") _embeddedBrowser.ReloadBrowser();
                            else if (bcmd == "scroll_down") _embeddedBrowser.ScrollWebPage(-420 * Mathf.Max(1, act.scroll_steps));
                            else if (bcmd == "scroll_up") _embeddedBrowser.ScrollWebPage(+420 * Mathf.Max(1, act.scroll_steps));
                            else if (bcmd == "scroll_top") _embeddedBrowser.ScrollWebPageToTop();
                            else if (bcmd == "click_video") _embeddedBrowser.ClickVideoCardByIndex(Mathf.Max(1, act.index));
                            else if (bcmd == "danmaku_on") _embeddedBrowser.SetWebDanmakuEnabled(true);
                            else if (bcmd == "danmaku_off") _embeddedBrowser.SetWebDanmakuEnabled(false);
                            else if (bcmd == "highest_quality") _embeddedBrowser.SetWebHighestQuality();
                            else if (bcmd == "skip_intro") _embeddedBrowser.SkipWebIntroSeconds(act.seek_delta_sec > 5f ? act.seek_delta_sec : 90f);
                            executed++;
                        }
                        break;
                    }
                    case "set_live_subtitles":
                        _voiceService?.SetLiveSubtitlesEnabled(act.enabled, act.target_lang);
                        if (act.enabled)
                        {
                            if (act.pinned) _liveSubtitleOverlay?.SetPinned(true);
                            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
                        }
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_diagnostics_hud":
                        FindObjectOfType<HvrDiagnosticsHud>(true)?.SetHudVisible(act.enabled);
                        executed++;
                        break;
                    case "open_settings_panel":
                        if (act.enabled) OpenControlCenterCategory(HvrSettingsCategory.DisplayComfort);
                        else CloseControlCenter();
                        executed++;
                        break;
                    case "open_calibration_panel":
                        if (act.enabled) OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
                        else CloseControlCenter();
                        executed++;
                        break;
                    case "reset_optics":
                        ResetToRecommendedDefaults();
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "open_in_3d_cinema":
                        if (browserOpen) _embeddedBrowser.OpenCurrentVideoInVr3DPlayer();
                        else LaunchPlayerFromClipboardOrPicker();
                        executed++;
                        break;
                    case "return_home":
                        ShowMainDesktop();
                        executed++;
                        break;
                    case "set_passthrough":
                    {
                        string m = (act.mode ?? string.Empty).Trim().ToLowerInvariant();
                        HvrPassthroughMode pt = m == "full" ? HvrPassthroughMode.FullStereo
                            : (m == "desk" ? HvrPassthroughMode.DeskPortal : HvrPassthroughMode.Off);
                        SetPassthroughMode(pt, suppressHudBanner: true);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    }
                    case "set_reclined_mode":
                        SetReclinedMode(act.enabled, suppressHudBanner: true);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_diopter":
                        SetDiopterPrescription(act.left_deg, act.right_deg, true, showOsd: false);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_lights_out":
                        SetLightsOut(act.enabled);
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "set_optics_tuning":
                        if (_driverBridge != null)
                        {
                            _driverBridge.LoadConfigs();
                            float br = act.brightness > 0.1f ? act.brightness : _driverBridge.OpticsConfig.brightness;
                            float sh = act.sharpness >= 0f ? act.sharpness : _driverBridge.OpticsConfig.sharpness;
                            _driverBridge.SetVisualTuning(br, sh);
                            if (act.ipd_mm >= 54f && act.ipd_mm <= 74f) _driverBridge.SetIpdMillimeters(act.ipd_mm);
                            if (act.distortion_mode == 0 || act.distortion_mode == 1) _driverBridge.SetDistortion(act.distortion_mode == 1, _driverBridge.OpticsConfig.k1_green);
                            if (act.vio_6dof_mode == 0 || act.vio_6dof_mode == 1) _driverBridge.SetStereoVioEnabled(act.vio_6dof_mode == 1);
                            if (act.render_scale >= 0.80f && act.render_scale <= 2.25f) SetEyeRenderScale(act.render_scale);
                            RefreshControlCenterUi();
                            anyReversibleChanged = true;
                            executed++;
                        }
                        break;
                    case "adjust_screen":
                        if (act.distance_m >= 1.40f && act.distance_m <= 4.80f) SetScreenDistance(act.distance_m);
                        else if (Mathf.Abs(act.distance_delta_m) > 0.01f && _embeddedBrowser != null) _embeddedBrowser.StepScreenDistance(act.distance_delta_m);
                        if (!string.IsNullOrWhiteSpace(act.size_preset)) _embeddedBrowser?.SetSizePresetByName(act.size_preset);
                        else if (act.cycle_size) CycleSizePreset();
                        if (act.curve_deg >= 0f) SetScreenCurvature(act.curve_deg);
                        if (act.web_zoom_pct >= 80 && act.web_zoom_pct <= 220) SetWebZoomPercent(act.web_zoom_pct);
                        if (act.recenter) TriggerRecenter();
                        anyReversibleChanged = true;
                        executed++;
                        break;
                    case "launch_media":
                    {
                        string src = (act.source ?? string.Empty).Trim().ToLowerInvariant();
                        if (src == "recent")
                        {
                            if (_catalog != null && _catalog.RecentVideos.Count > 0)
                            {
                                int idx = Mathf.Clamp(act.recent_index, 0, _catalog.RecentVideos.Count - 1);
                                LaunchPlayerWithVideo(_catalog.RecentVideos[idx].FilePath);
                                executed++;
                            }
                        }
                        else if (src == "clipboard")
                        {
                            LaunchPlayerFromClipboardUrl();
                            executed++;
                        }
                        else if (src == "file_picker")
                        {
                            PickVideoAndLaunchPlayer();
                            executed++;
                        }
                        else if (src == "local_player")
                        {
                            VrHomeAppEntry player = _catalog?.FindAppById("vr-player");
                            if (player != null) { LaunchApp(player, null); executed++; }
                        }
                        break;
                    }
                    case "playback_control":
                    {
                        string cmd = (act.command ?? string.Empty).Trim().ToLowerInvariant();
                        if (browserOpen)
                        {
                            if (cmd == "pause") _embeddedBrowser.ToggleWebVideoPlayPause(-1);
                            else if (cmd == "play") _embeddedBrowser.ToggleWebVideoPlayPause(1);
                            else if (cmd == "toggle") _embeddedBrowser.ToggleWebVideoPlayPause(0);
                            else if (cmd == "mute") _embeddedBrowser.SetMutedExplicit(true);
                            else if (cmd == "unmute") _embeddedBrowser.SetMutedExplicit(false);
                            else if (cmd == "web_fullscreen") _embeddedBrowser.ToggleWebFullscreen();
                            if (Mathf.Abs(act.seek_delta_sec) > 0.5f) _embeddedBrowser.SeekWebVideoRelative(act.seek_delta_sec);
                            executed++;
                        }
                        else if ((cmd == "play" || cmd == "toggle") && _catalog != null && _catalog.RecentVideos.Count > 0)
                        {
                            LaunchPlayerWithVideo(_catalog.RecentVideos[0].FilePath);
                            executed++;
                        }
                        break;
                    }
                    case "open_ai_config":
                        OpenAiConfigOnDesktop();
                        executed++;
                        break;
                    case "exit_vr_system":
                        RequestExitDesktop();
                        executed++;
                        break;
                }
            }

            if (anyReversibleChanged)
            {
                Action compositeUndo = () =>
                {
                    SetBrightness(snapBr);
                    SetSharpness(snapSh);
                    SetIpdMm(snapIpd);
                    SetDistortion(snapDist, snapK1);
                    SetStereoVio6Dof(snapVio);
                    SetEyeRenderScale(snapRs);
                    SetReclinedMode(snapRec, suppressHudBanner: true);
                    SetPassthroughMode(snapPt, suppressHudBanner: true);
                    SetLightsOut(snapLights);
                    SetScreenDistance(snapDistM);
                    SetScreenCurvature(snapCurve);
                    SetWebZoomPercent(snapZoom);
                    SetDiopterPrescription(snapDiopL, snapDiopR, true, showOsd: false);
                    _voiceService?.SetLiveSubtitlesEnabled(snapLiveSub);
                    RefreshControlCenterUi();
                };
                _voiceUndo.Record("AI 场景调整", compositeUndo);
                _voiceHud?.AttachUndoToActiveCard(compositeUndo);
            }

            return executed;
        }

    }
}
