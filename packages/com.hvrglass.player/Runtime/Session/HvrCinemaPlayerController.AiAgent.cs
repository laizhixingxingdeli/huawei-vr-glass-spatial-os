using System;
using System.IO;
using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Player.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;


namespace HvrGlass.Player
{
    public sealed partial class HvrCinemaPlayerController
    {
        public string CaptureActiveVideoFrameJpegBase64(int maxWidth = 1152)
        {
            Texture videoTex = _projectionRig != null
                ? _projectionRig.ActiveTexture
                : (_backend != null ? _backend.FrameTexture : null);
            if (videoTex == null) return string.Empty;

            int stereoIdx = _projectionRig != null ? (int)_projectionRig.StereoMode : 0;
            bool swap = _projectionRig != null && _projectionRig.SwapEyes;
            Rect singleEyeCrop = HvrVisualFrameCapture.ComputeSingleEyeCropRect(stereoIdx, swap);
            return HvrVisualFrameCapture.CaptureTextureToJpegBase64(
                videoTex,
                maxWidth,
                flipVertical: false,
                uvCrop: singleEyeCrop,
                jpegQuality: 80);
        }

        private void DispatchAiAssistantQuery(string query, HvrAiVisualSource visualSource)
        {
            if (_voiceService == null)
            {
                _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            }

            // 在影院观看无字幕外语片并要求“翻译画面字幕”时，若视频正在播放可自动抓取当前单眼无畸变帧
            string imageB64 = visualSource == HvrAiVisualSource.ActiveScreen
                ? CaptureActiveVideoFrameJpegBase64()
                : string.Empty;

            HvrDiagnosticsHud diagHud = FindObjectOfType<HvrDiagnosticsHud>(true);
            HvrLiveOpticsSnapshot liveOpt = HvrPassthroughRuntimeBridge.ReadLiveOpticsSnapshot();
            var ctx = new HvrAiAppContext
            {
                app = "vr-player",
                active_view = "3d_cinema",
                current_url = _activeMediaPath ?? string.Empty,
                current_title = !string.IsNullOrEmpty(_activeMediaPath) ? Path.GetFileName(_activeMediaPath) : "光学测试图",
                reclined_mode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                bare_glasses_166g = HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                vio_6dof_enabled = liveOpt.StereoVio6DofEnabled,
                passthrough_mode = (int)_passthroughMode,
                left_diopter_deg = liveOpt.LeftDiopterDeg,
                right_diopter_deg = liveOpt.RightDiopterDeg,
                brightness = _projectionRig != null ? (1.0f + _projectionRig.ImageSettings.Brightness) : 1.0f,
                sharpness = _projectionRig != null ? _projectionRig.ImageSettings.Sharpness : 0.55f,
                contrast = _projectionRig != null ? _projectionRig.ImageSettings.Contrast : 1.0f,
                saturation = _projectionRig != null ? _projectionRig.ImageSettings.Saturation : 1.0f,
                gamma = _projectionRig != null ? _projectionRig.ImageSettings.Gamma : 1.0f,
                render_scale = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : 1.80f,
                eye_pixel_size = Mathf.RoundToInt(1600f * (_displayGovernor != null ? _displayGovernor.ActiveRenderScale : 1.80f)),
                ipd_mm = liveOpt.IpdMm,
                distortion_enabled = liveOpt.DistortionEnabled,
                distortion_k1 = liveOpt.DistortionK1,
                lens_center_x = liveOpt.LensCenterX,
                lens_center_y = liveOpt.LensCenterY,
                mount_pitch_deg = liveOpt.MountPitchDeg,
                mount_roll_deg = liveOpt.MountRollDeg,
                screen_distance_m = _projectionRig != null ? _projectionRig.ScreenSettings.ScreenDistanceMeters : 3.4f,
                screen_curve_deg = _projectionRig != null ? _projectionRig.ScreenSettings.ScreenCurvatureDeg : 25f,
                dome_zoom = _projectionRig != null ? _projectionRig.ScreenSettings.DomeZoom : 1.0f,
                fisheye_fov_deg = _projectionRig != null ? _projectionRig.ScreenSettings.FisheyeFovDeg : 180f,
                convergence_deg = _projectionRig != null ? _projectionRig.ScreenSettings.StereoConvergenceDeg : 0f,
                autofocus_enabled = _autofocusEngine != null && _autofocusEngine.AutofocusEnabled,
                single_eye_mode = _projectionRig != null && _projectionRig.StereoEyeOverride == VrStereoEyeOverride.ForceLeftEye,
                subtitles_enabled = AreSubtitlesEnabled,
                diagnostics_visible = diagHud != null && diagHud.IsHudVisible,
                is_playing = _backend != null && _backend.IsPlaying,
                projection_mode = _projectionRig != null ? _projectionRig.ProjectionMode.ToString() : "Flat2D",
                stereo_mode = _projectionRig != null ? _projectionRig.StereoMode.ToString() : "Mono",
                recent_video_count = _memoryStore != null ? _memoryStore.GetRecentVideos(10).Count : 0,
                recent_video_titles = BuildRecentVideosSummary(),
                compositor_fps = 1f / Mathf.Max(0.001f, Time.smoothDeltaTime),
                vio_tracking_active = liveOpt.StereoVio6DofEnabled && !HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                tracking_mode = _trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "Desktop",
                video_resolution = _backend != null && _backend.VideoWidth > 0 ? $"{_backend.VideoWidth}x{_backend.VideoHeight}" : string.Empty,
                live_subtitles_enabled = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled,
                last_system_notice = _lastSystemNotice ?? string.Empty
            };

            _voiceService.AskAiAssistant(query, visualSource, imageB64, ctx);
        }

        private string BuildRecentVideosSummary()
        {
            if (_memoryStore == null) return string.Empty;
            var list = _memoryStore.GetRecentVideos(6);
            if (list == null || list.Count == 0) return string.Empty;
            var sb = new System.Text.StringBuilder(256);
            for (int i = 0; i < list.Count; i++)
            {
                VrVideoMemoryRecord r = list[i];
                if (i > 0) sb.Append("; ");
                sb.Append(i + 1).Append('.').Append(string.IsNullOrEmpty(r.DisplayTitle) ? Path.GetFileName(r.FilePath) : r.DisplayTitle);
                if (r.DurationSeconds > 1.0)
                {
                    int pct = Mathf.RoundToInt(Mathf.Clamp01((float)(r.LastPositionSeconds / r.DurationSeconds)) * 100f);
                    sb.Append('(').Append(pct).Append("%)");
                }
            }
            return sb.ToString();
        }

        private void HandleAiResponseReady(HvrAiAssistantResponse resp)
        {
            _controlBar?.RefreshAllControls();
            if (resp != null && resp.actions != null && resp.actions.Length > 0)
            {
                ExecuteAiAgentActions(resp.actions);
            }
        }

        public int ExecuteAiAgentActions(HvrAiAgentAction[] actions)
        {
            if (actions == null || actions.Length == 0) return 0;

            VrImageSettings snapImg = _projectionRig != null ? _projectionRig.ImageSettings : VrImageSettings.Default;
            VrScreenSettings snapScr = _projectionRig != null ? _projectionRig.ScreenSettings : VrScreenSettings.Default;
            bool snapEnv = _projectionRig == null || _projectionRig.CinemaEnvironmentEnabled;
            VrStereoEyeOverride snapEyeOvr = _projectionRig != null ? _projectionRig.StereoEyeOverride : VrStereoEyeOverride.AutoXrStereo;
            VrProjectionMode snapProj = _projectionRig != null ? _projectionRig.ProjectionMode : VrProjectionMode.Flat2D;
            VrStereoMode snapStereo = _projectionRig != null ? _projectionRig.StereoMode : VrStereoMode.Mono;
            bool snapAf = IsAutofocusEnabled;
            bool snapRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
            HvrPassthroughMode snapPt = _passthroughMode;
            float snapDiopL = HvrPassthroughRuntimeBridge.LeftDiopterDeg;
            float snapDiopR = HvrPassthroughRuntimeBridge.RightDiopterDeg;
            float snapRs = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : 1.80f;
            bool snapLiveSub = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled;
            bool anyReversibleChanged = false;

            int executed = 0;
            for (int i = 0; i < actions.Length; i++)
            {
                HvrAiAgentAction act = actions[i];
                if (act == null || string.IsNullOrWhiteSpace(act.tool)) continue;

                string tool = act.tool.Trim().ToLowerInvariant();
                switch (tool)
                {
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

                    case "set_passthrough":
                        {
                            string m = (act.mode ?? string.Empty).Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(m))
                            {
                                HvrPassthroughMode pt = m == "full"
                                    ? HvrPassthroughMode.FullStereo
                                    : (m == "desk" ? HvrPassthroughMode.DeskPortal : HvrPassthroughMode.Off);
                                SetPassthroughMode(pt, suppressHudBanner: true);
                            }
                            if (act.opacity > 0f || act.tint >= 0)
                            {
                                HvrPassthroughRuntimeBridge.SetPassthroughStyle(
                                    act.opacity > 0f ? act.opacity : (float?)null,
                                    act.tint >= 0 ? act.tint : (int?)null);
                            }
                            anyReversibleChanged = true;
                            executed++;
                        }
                        break;

                    case "set_reclined_mode":
                        SetReclinedCeilingMode(act.enabled, suppressHudBanner: true);
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_diopter":
                        SetDiopterPrescription(act.left_deg, act.right_deg, true, showOsd: false);
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_lights_out":
                        _projectionRig?.SetCinemaEnvironmentEnabled(!act.enabled);
                        PersistCurrentSettings();
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_optics_tuning":
                        if (_projectionRig != null)
                        {
                            var img = _projectionRig.ImageSettings;
                            if (act.brightness > 0.1f)
                            {
                                img.Brightness = Mathf.Clamp(act.brightness - 1.0f, -0.45f, 0.45f);
                            }
                            if (act.sharpness >= 0f)
                            {
                                img.Sharpness = Mathf.Clamp01(act.sharpness);
                            }
                            if (act.contrast >= 0.4f && act.contrast <= 2.2f)
                            {
                                img.Contrast = Mathf.Clamp(act.contrast, 0.5f, 2.0f);
                            }
                            if (act.saturation >= 0f && act.saturation <= 2.2f)
                            {
                                img.Saturation = Mathf.Clamp(act.saturation, 0.0f, 2.0f);
                            }
                            if (act.gamma >= 0.4f && act.gamma <= 2.2f)
                            {
                                img.Gamma = Mathf.Clamp(act.gamma, 0.5f, 2.0f);
                            }
                            if (act.render_scale >= 0.80f && act.render_scale <= 2.25f)
                            {
                                float rs = Mathf.Clamp(Mathf.Round(act.render_scale * 20f) / 20f, 0.80f, 2.25f);
                                _displayGovernor?.SetRenderScale(rs);
                                SaveGlobalRenderScale(rs);
                            }
                            _projectionRig.SetImageSettings(img);
                            PersistCurrentSettings();
                        }
                        if (act.ipd_mm >= 54f && act.ipd_mm <= 74f)
                        {
                            HvrPassthroughRuntimeBridge.SetIpdMillimeters(act.ipd_mm);
                        }
                        if (act.distortion_mode == 0 || act.distortion_mode == 1 || act.distortion_k1 >= 0f)
                        {
                            HvrPassthroughRuntimeBridge.SetDistortion(
                                (act.distortion_mode == 0 || act.distortion_mode == 1) ? (act.distortion_mode == 1) : (bool?)null,
                                act.distortion_k1 >= 0f ? act.distortion_k1 : (float?)null);
                        }
                        if (act.lens_center_x > -1f || act.lens_center_y > -1f)
                        {
                            HvrPassthroughRuntimeBridge.SetLensCenterOffset(
                                act.lens_center_x > -1f ? act.lens_center_x : (float?)null,
                                act.lens_center_y > -1f ? act.lens_center_y : (float?)null);
                        }
                        if (act.vio_6dof_mode == 0 || act.vio_6dof_mode == 1)
                        {
                            HvrPassthroughRuntimeBridge.SetStereoVioEnabled(act.vio_6dof_mode == 1);
                        }
                        if (act.mount_pitch_deg > -50f || act.mount_roll_deg > -50f)
                        {
                            HvrPassthroughRuntimeBridge.SetMountOffsets(
                                act.mount_pitch_deg > -50f ? act.mount_pitch_deg : (float?)null,
                                act.mount_roll_deg > -50f ? act.mount_roll_deg : (float?)null);
                        }
                        anyReversibleChanged = true;
                        executed++;
                        break;

                    case "set_stereo_comfort":
                        if (_projectionRig != null)
                        {
                            var sc = _projectionRig.ScreenSettings;
                            if (act.convergence_deg >= -12.5f && act.convergence_deg <= 12.5f)
                            {
                                sc.StereoConvergenceDeg = Mathf.Clamp(act.convergence_deg, -12f, 12f);
                            }
                            if (act.vertical_align_deg >= -4.5f && act.vertical_align_deg <= 4.5f)
                            {
                                sc.StereoVerticalDeg = Mathf.Clamp(act.vertical_align_deg, -4f, 4f);
                            }
                            _projectionRig.SetScreenSettings(sc);
                            if (act.autofocus_mode == 0 || act.autofocus_mode == 1)
                            {
                                SetAutofocusExplicit(act.autofocus_mode == 1);
                            }
                            if (act.single_eye_mode == 0 || act.single_eye_mode == 1)
                            {
                                SetSingleEyeExplicit(act.single_eye_mode == 1);
                            }
                            PersistCurrentSettings();
                            executed++;
                        }
                        break;

                    case "adjust_screen":
                        if (_projectionRig != null)
                        {
                            var s = _projectionRig.ScreenSettings;
                            bool changed = false;
                            if (act.distance_m >= 1.5f && act.distance_m <= 8.0f)
                            {
                                s.ScreenDistanceMeters = act.distance_m;
                                changed = true;
                            }
                            else if (Mathf.Abs(act.distance_delta_m) > 0.01f)
                            {
                                if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                                {
                                    s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters + act.distance_delta_m, 1.5f, 8.0f);
                                    changed = true;
                                }
                                else
                                {
                                    AdjustDomeZoom(act.distance_delta_m < 0f ? +0.08f : -0.08f);
                                }
                            }
                            if (act.width_m >= 1.6f && act.width_m <= 8.0f)
                            {
                                s.ScreenWidthMeters = act.width_m;
                                changed = true;
                            }
                            else if (!string.IsNullOrWhiteSpace(act.size_preset))
                            {
                                string sp = act.size_preset.Trim().ToLowerInvariant();
                                s.ScreenWidthMeters = (sp == "standard" || sp == "small") ? 2.6f : (sp == "imax" ? 5.2f : 3.8f);
                                changed = true;
                            }
                            else if (act.cycle_size)
                            {
                                s.ScreenWidthMeters = s.ScreenWidthMeters < 3.2f ? 3.8f : (s.ScreenWidthMeters < 4.6f ? 5.2f : 2.6f);
                                changed = true;
                            }
                            if (act.curve_deg >= 0f && act.curve_deg <= 110f)
                            {
                                s.ScreenCurvatureDeg = act.curve_deg;
                                changed = true;
                            }
                            if (act.dome_zoom >= 0.55f && act.dome_zoom <= 1.40f)
                            {
                                s.DomeZoom = act.dome_zoom;
                                changed = true;
                            }
                            if (act.fisheye_fov_deg >= 140f && act.fisheye_fov_deg <= 230f)
                            {
                                s.FisheyeFovDeg = act.fisheye_fov_deg;
                                changed = true;
                            }
                            if (act.pitch_offset_deg >= -60f && act.pitch_offset_deg <= 89f)
                            {
                                s.DomePitchOffsetDeg = act.pitch_offset_deg;
                                changed = true;
                            }
                            if (act.roll_offset_deg >= -15f && act.roll_offset_deg <= 15f)
                            {
                                s.DomeRollOffsetDeg = act.roll_offset_deg;
                                changed = true;
                            }
                            if (changed)
                            {
                                _projectionRig.SetScreenSettings(s);
                                PersistCurrentSettings();
                            }
                            if (act.recenter)
                            {
                                TriggerRecenter();
                            }
                            executed++;
                        }
                        break;

                    case "playback_control":
                        string cmd = (act.command ?? string.Empty).Trim().ToLowerInvariant();
                        if (cmd == "pause" && _backend != null && _backend.IsPlaying) TogglePlayPause();
                        else if (cmd == "play" && _backend != null && !_backend.IsPlaying) TogglePlayPause();
                        else if (cmd == "toggle") TogglePlayPause();
                        else if (cmd == "next") PlayNextVideo();
                        else if (cmd == "prev") PlayPreviousVideo();
                        else if (cmd == "mute" && _backend != null && !_backend.IsMuted) ToggleMute();
                        else if (cmd == "unmute" && _backend != null && _backend.IsMuted) ToggleMute();
                        else if (cmd == "subtitles_on" && !AreSubtitlesEnabled) ToggleSubtitles();
                        else if (cmd == "subtitles_off" && AreSubtitlesEnabled) ToggleSubtitles();
                        else if (cmd == "autofocus_toggle") ToggleAutofocus();
                        else if (cmd == "autofocus_on") SetAutofocusExplicit(true);
                        else if (cmd == "autofocus_off") SetAutofocusExplicit(false);
                        else if (cmd == "single_eye_toggle") ToggleSingleEyeAntiStrain();
                        else if (cmd == "single_eye_on") SetSingleEyeExplicit(true);
                        else if (cmd == "single_eye_off") SetSingleEyeExplicit(false);
                        else if (cmd == "ab_loop_cycle") CycleAbLoop();
                        else if (cmd == "ab_loop_off") _playlist?.ClearAbLoop();
                        else if (cmd == "test_pattern") ActivateTestPattern();

                        if (Mathf.Abs(act.seek_delta_sec) > 0.5f)
                        {
                            SeekRelative(act.seek_delta_sec);
                        }
                        if (act.speed >= 0.25f && act.speed <= 3.0f)
                        {
                            SetPlaybackSpeedClosest(act.speed);
                        }
                        if (act.volume_pct >= 0 && act.volume_pct <= 100)
                        {
                            SetVolume(act.volume_pct / 100f);
                        }
                        executed++;
                        break;

                    case "set_projection_format":
                        string proj = (act.projection ?? string.Empty).Trim().ToLowerInvariant();
                        if (proj == "2d") SetProjectionModeManual(VrProjectionMode.Flat2D);
                        else if (proj == "180") SetProjectionModeManual(VrProjectionMode.Hemisphere180);
                        else if (proj == "360") SetProjectionModeManual(VrProjectionMode.Sphere360);
                        else if (proj == "fisheye") SetProjectionModeManual(VrProjectionMode.Fisheye180);
                        else if (proj == "eac") SetProjectionModeManual(VrProjectionMode.Eac360);

                        string st = (act.stereo ?? string.Empty).Trim().ToLowerInvariant();
                        if (st == "mono" || st == "sbs" || st == "tb")
                        {
                            ApplyOptionalVoiceStereoHint(st);
                        }
                        if (act.swap_eyes)
                        {
                            ToggleSwapEyes();
                        }
                        if (act.fisheye_fov_deg >= 140f && act.fisheye_fov_deg <= 230f && _projectionRig != null)
                        {
                            var fs = _projectionRig.ScreenSettings;
                            fs.FisheyeFovDeg = act.fisheye_fov_deg;
                            _projectionRig.SetScreenSettings(fs);
                            PersistCurrentSettings();
                        }
                        executed++;
                        break;

                    case "open_media_library":
                        if (act.enabled) _controlBar?.OpenBrowserDrawerExplicit();
                        else _controlBar?.CloseDrawers();
                        executed++;
                        break;

                    case "launch_media":
                        {
                            string src = (act.source ?? string.Empty).Trim().ToLowerInvariant();
                            if (src == "file_picker") OpenSystemFileDialog();
                            else if (src == "test_pattern") ActivateTestPattern();
                            else _controlBar?.OpenBrowserDrawerExplicit();
                            executed++;
                        }
                        break;

                    case "set_diagnostics_hud":
                        {
                            HvrDiagnosticsHud diag = FindObjectOfType<HvrDiagnosticsHud>(true);
                            diag?.SetHudVisible(act.enabled);
                            executed++;
                        }
                        break;

                    case "return_home":
                        ReturnToVrHome();
                        executed++;
                        break;

                    case "search_bilibili":
                        RequestOpenBrowser("https://www.bilibili.com");
                        executed++;
                        break;

                    case "search_youtube":
                        RequestOpenBrowser("https://www.youtube.com");
                        executed++;
                        break;

                    case "navigate_url":
                        RequestOpenBrowser(!string.IsNullOrWhiteSpace(act.url) ? act.url : null);
                        executed++;
                        break;

                    case "open_settings_panel":
                    case "open_calibration_panel":
                        if (act.enabled) _controlBar?.OpenSettingsDrawerExplicit();
                        else _controlBar?.CloseDrawers();
                        executed++;
                        break;

                    case "reset_optics":
                        _projectionRig?.ResetImageSettings();
                        _projectionRig?.ResetScreenSettings();
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        executed++;
                        break;

                    case "open_ai_config":
                        HvrVoiceAssistantService.OpenAiConfigFileOnDesktop(out string _);
                        executed++;
                        break;
                }
            }

            if (anyReversibleChanged)
            {
                Action compositeUndo = () =>
                {
                    if (_projectionRig != null)
                    {
                        _projectionRig.SetImageSettings(snapImg);
                        _projectionRig.SetScreenSettings(snapScr);
                        _projectionRig.SetCinemaEnvironmentEnabled(snapEnv);
                        _projectionRig.SetStereoEyeOverride(snapEyeOvr);
                        _projectionRig.SetProjectionMode(snapProj);
                        _projectionRig.SetStereoMode(snapStereo);
                    }
                    SetAutofocusExplicit(snapAf);
                    SetReclinedCeilingMode(snapRec, suppressHudBanner: true);
                    SetPassthroughMode(snapPt, suppressHudBanner: true);
                    SetDiopterPrescription(snapDiopL, snapDiopR, true, showOsd: false);
                    _displayGovernor?.SetRenderScale(snapRs);
                    _voiceService?.SetLiveSubtitlesEnabled(snapLiveSub);
                    PersistCurrentSettings();
                    _controlBar?.RefreshAllControls();
                };
                _voiceUndo.Record("AI 场景调整", compositeUndo);
                _voiceHud?.AttachUndoToActiveCard(compositeUndo);
            }

            _controlBar?.RefreshAllControls();
            return executed;
        }

        private void ConfirmPlayerVoiceAction(
            string recognizedTranscript,
            string visualSummary,
            string spokenSummary,
            HvrIconKind icon = HvrIconKind.Check,
            float? barProgress01 = null,
            bool offerUndo = false,
            bool openFineTuneWindow = false)
        {
            if (!string.IsNullOrWhiteSpace(visualSummary))
            {
                _lastSystemNotice = visualSummary.Trim();
            }

            Action undoAct = offerUndo && _voiceUndo.HasPendingUndo ? ExecuteVoiceUndo : (Action)null;
            if (HvrUiPreferences.IsImmersiveSilentVoice)
            {
                HvrUiAudioFeedback.PlaySilentVoiceAck();
                _voiceHud?.ShowSilentControlFeedback(icon, visualSummary, barProgress01, undoAct, (offerUndo || openFineTuneWindow) ? 4.5f : 2.8f);
            }
            else
            {
                _voiceHud?.ShowSilentControlFeedback(icon, visualSummary, barProgress01, undoAct, (offerUndo || openFineTuneWindow) ? 4.5f : 3.2f);
                if (!string.IsNullOrWhiteSpace(spokenSummary))
                {
                    _voiceService?.SpeakQuickFeedbackAsync(spokenSummary);
                }
            }

            _voiceService?.RecordLocalActionContext(visualSummary, openFineTuneWindow);
        }

        private void ExecuteVoiceUndo()
        {
            if (_voiceUndo.TryUndo(out string desc))
            {
                HvrUiAudioFeedback.PlaySilentVoiceAck();
                _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Undo, $"已撤销：{desc}", null, null, 2.4f);
                _controlBar?.RefreshAllControls();
            }
            else
            {
                _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Undo, "暂无可撤销的语音操作", null, null, 2.0f);
            }
        }

        private void PollVoicePassthroughAndRemoteActions()
        {
            if (_input == null) return;

            if (_input.VoiceTriggerDown)
            {
                ToggleVoiceListening();
                return;
            }

            if (_input.PassthroughToggleDown)
            {
                CyclePassthroughMode();
                return;
            }

            HvrRemoteActionFlags acts = _input.RemoteActionsDown;
            if (acts == HvrRemoteActionFlags.None) return;

            if ((acts & HvrRemoteActionFlags.PlayPause) != 0)
            {
                TogglePlayPause();
            }
            if ((acts & HvrRemoteActionFlags.HomeMenu) != 0)
            {
                _controlBar?.ToggleHud();
            }
            if (!Application.isFocused)
            {
                if ((acts & HvrRemoteActionFlags.Left) != 0) SeekRelative(-10.0);
                if ((acts & HvrRemoteActionFlags.Right) != 0) SeekRelative(+10.0);
                if ((acts & HvrRemoteActionFlags.Up) != 0) AdjustVolume(+0.08f);
                if ((acts & HvrRemoteActionFlags.Down) != 0) AdjustVolume(-0.08f);
            }
        }

    }
}
