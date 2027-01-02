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
        private void PollKeyboardShortcuts()
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            bool isDesktop = _trackingDetector == null || _trackingDetector.CurrentMode == HvrTrackingMode.DesktopSimulator;
            bool isGaze = _trackingDetector != null && _trackingDetector.CurrentMode == HvrTrackingMode.ThreeDofGaze;
            bool ctrlHeld = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);

            if (UnityEngine.Input.GetKeyDown(KeyCode.F5) && _trackingDetector != null)
            {
                _trackingDetector.ActiveOverride = HvrTrackingModeOverride.ForceThreeDofGaze;
                _controlBar?.ShowStatusToast("已切换：头瞄准星 + 鼠标点击模式 (按 F1 恢复自动)", false, 3.0f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F6))
            {
                ToggleAutofocus();
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F7))
            {
                AdjustBrightness(-0.05f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F8))
            {
                AdjustBrightness(0.05f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F9))
            {
                AdjustSharpness(-0.10f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F10))
            {
                AdjustSharpness(0.10f);
            }

            // 优先从统一 VR 空间鼠标（hvr_raw_mouse）读取全局滚轮（中键显隐/重居中与右键返回由 VrPlayerControlBar 统一处理，零重复冲突）
            float scrollY = 0f;
            if (!isDesktop && _input != null && _input.PrimaryPointer.IsSpatialMouse)
            {
                scrollY = _input.PrimaryPointer.ScrollDelta;
            }
            else
            {
                scrollY = UnityEngine.Input.mouseScrollDelta.y;
            }

            if (Mathf.Abs(scrollY) > 0.05f)
            {
                bool overUi = HvrServiceRegistry.TryResolve(out HvrPointerRaycaster rc) && rc != null && rc.IsExternalUiHovered;
                if (!overUi)
                {
                    if (ctrlHeld && _projectionRig != null)
                    {
                        if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                        {
                            var s = _projectionRig.ScreenSettings;
                            s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters - scrollY * 0.25f, 1.5f, 8.0f);
                            _projectionRig.SetScreenSettings(s);
                            PersistCurrentSettings();
                            _controlBar?.RefreshAllControls();
                            _controlBar?.ShowStatusToast($"巨幕距离：{s.ScreenDistanceMeters:F2}m（Ctrl+滚轮调远近）", false, 1.8f);
                        }
                        else
                        {
                            AdjustDomeZoom(scrollY > 0f ? 0.05f : -0.05f);
                        }
                    }
                    else
                    {
                        AdjustVolume(scrollY > 0f ? 0.05f : -0.05f);
                    }
                }
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.Space) && !isGaze)
            {
                TogglePlayPause();
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.U))
            {
                _projectionRig?.RecenterDisplay(true);
                PersistCurrentSettings();
                _controlBar?.SnapToSweetSpot();
                _subtitleOverlay?.SnapToSweetSpot();
                _controlBar?.RefreshAllControls();
                _controlBar?.ShowStatusToast("已按当前视线（含上下倾角）设为新基准，按 R 恢复水平", false, 2.5f);
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.LeftArrow))
            {
                if (ctrlHeld) AdjustDomeYaw(-5f);
                else SeekRelative(-10.0);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.RightArrow))
            {
                if (ctrlHeld) AdjustDomeYaw(5f);
                else SeekRelative(10.0);
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.UpArrow))
            {
                if (ctrlHeld) AdjustDomePitch(5f);
                else AdjustVolume(0.1f);
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.DownArrow))
            {
                if (ctrlHeld) AdjustDomePitch(-5f);
                else AdjustVolume(-0.1f);
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.I)) AdjustDomePitch(5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.K)) AdjustDomePitch(-5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.J)) AdjustDomeYaw(-5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.L)) AdjustDomeYaw(5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.H)) _controlBar?.ToggleHud();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.B)) _controlBar?.ToggleBrowserDrawer();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.O)) OpenSystemFileDialog();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.V)) OpenOnlineUrlFromClipboard();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.T)) ActivateTestPattern();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.C)) ToggleSubtitles();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.N)) PlayNextVideo();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.P)) PlayPreviousVideo();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha1)) SetProjectionModeManual(VrProjectionMode.Flat2D);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha2)) SetProjectionModeManual(VrProjectionMode.Hemisphere180);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha3)) SetProjectionModeManual(VrProjectionMode.Sphere360);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha4)) SetProjectionModeManual(VrProjectionMode.Fisheye180);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha9)) SetProjectionModeManual(VrProjectionMode.Eac360);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha5)) SetStereoModeManual(VrStereoMode.Mono);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha6)) SetStereoModeManual(VrStereoMode.SideBySide);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha7)) SetStereoModeManual(VrStereoMode.TopBottom);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha8)) ToggleSingleEyeAntiStrain();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha0)) ToggleSwapEyes();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.LeftBracket)) StepPlaybackSpeed(-1);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.RightBracket)) StepPlaybackSpeed(1);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Equals) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadPlus)) AdjustStereoConvergence(0.5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Minus) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadMinus)) AdjustStereoConvergence(-0.5f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.PageUp)) AdjustDomeZoom(0.05f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.PageDown)) AdjustDomeZoom(-0.05f);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Backspace)) ResetStereoComfort();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Home)) ReturnToVrHome();
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Escape))
            {
                if (_voiceService != null && _voiceService.IsSpeaking)
                {
                    _voiceService.StopSpeaking();
                }
                else if (_controlBar != null && _controlBar.HasOpenDrawer)
                {
                    _controlBar.CloseDrawers();
                }
                else
                {
                    ReturnToVrHome();
                }
            }
#endif
        }

        private void PollControllerThumbstickControls(float dt)
        {
            if (_input == null || _input.ActiveTrackingMode == HvrTrackingMode.DesktopSimulator)
            {
                return;
            }

            if (_thumbstickSeekCooldown > 0f)
            {
                _thumbstickSeekCooldown -= dt;
            }

            Vector2 axis = _input.PrimaryPointer.PrimaryAxis2D;
            if (Mathf.Abs(axis.x) > 0.72f && _thumbstickSeekCooldown <= 0f && _backend != null && _backend.IsPrepared)
            {
                SeekRelative(axis.x > 0f ? 10.0 : -10.0);
                _thumbstickSeekCooldown = 0.45f;
            }

            if (Mathf.Abs(axis.y) > 0.45f && _backend != null)
            {
                _backend.IsMuted = false;
                _backend.Volume = Mathf.Clamp01(_backend.Volume + axis.y * 0.65f * dt);
            }
        }

        private string ResolveStartupMediaPath()
        {
            if (!string.IsNullOrWhiteSpace(_initialVideoPath))
            {
                return _initialVideoPath;
            }

            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 1; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith("-"))
                    {
                        continue;
                    }

                    if (VrOnlineStreamResolver.IsHttpUrl(arg))
                    {
                        return arg;
                    }

                    if (File.Exists(arg))
                    {
                        string ext = Path.GetExtension(arg).ToLowerInvariant();
                        if (ext == ".mp4" || ext == ".m4v" || ext == ".mov" || ext == ".webm" ||
                            ext == ".wmv" || ext == ".asf" || ext == ".avi" || ext == ".mkv")
                        {
                            return arg;
                        }
                    }
                }
            }
            catch
            {
                // Ignore CLI parsing error
            }

            return string.Empty;
        }

        // ---- IHvrControlCenterHost (共享全局控制中心桥接) ----

        public HvrControlCenterSnapshot CaptureControlCenterSnapshot()
        {
            VrScreenSettings scr = _projectionRig != null ? _projectionRig.ScreenSettings : VrScreenSettings.Default;
            VrImageSettings img = _projectionRig != null ? _projectionRig.ImageSettings : VrImageSettings.Default;
            float rs = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : (_memoryStore != null ? _memoryStore.Global.EyeRenderScale : 1.80f);
            string aiSummary = _voiceService != null && _voiceService.IsAiConfigured
                ? $"已连接 {_voiceService.AiProviderLabel} · {_voiceService.AiModelLabel}"
                : "未配置云端 API Key（本地离线控机与字幕随时可用）";
            string modeLabel = _trackingDetector != null ? _trackingDetector.CurrentMode.ToString() : "Desktop";
            string telSummary = $"3D 影院 · 90Hz · 追踪 {modeLabel} · 超采样 {rs:F2}x ({Mathf.RoundToInt(1600f * rs)}px)";
            HvrLiveOpticsSnapshot opt = HvrPassthroughRuntimeBridge.ReadLiveOpticsSnapshot();

            return new HvrControlCenterSnapshot
            {
                IsPlayerContext = true,
                IsBrowserContext = false,
                LightsOut = _projectionRig != null && !_projectionRig.CinemaEnvironmentEnabled,
                PassthroughMode = _passthroughMode,
                ReclinedMode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                BareGlasses166g = HvrPassthroughRuntimeBridge.IsBareGlasses166gMode,
                WakeWordEnabled = _voiceService != null && _voiceService.AlwaysOnWakeEnabled,
                Brightness = Mathf.Clamp(1.0f + img.Brightness, 0.70f, 1.50f),
                Volume01 = _backend != null ? (_backend.IsMuted ? 0f : _backend.Volume) : 0.85f,
                ScreenDistanceM = scr.ScreenDistanceMeters,
                Sharpness01 = img.Sharpness,
                LeftDiopterDeg = opt.LeftDiopterDeg,
                RightDiopterDeg = opt.RightDiopterDeg,
                Contrast = img.Contrast,
                Saturation = img.Saturation,
                Gamma = img.Gamma,
                ScreenWidthM = scr.ScreenWidthMeters,
                ScreenCurvatureDeg = scr.ScreenCurvatureDeg,
                WebZoomPercent = 100,
                PitchOffsetDeg = scr.DomePitchOffsetDeg,
                RollOffsetDeg = scr.DomeRollOffsetDeg,
                DomeZoom = scr.DomeZoom <= 0.01f ? 1.0f : scr.DomeZoom,
                FisheyeFovDeg = scr.FisheyeFovDeg,
                ProjectionModeIndex = _projectionRig != null ? (int)_projectionRig.ProjectionMode : 0,
                StereoModeIndex = _projectionRig != null ? (int)_projectionRig.StereoMode : 0,
                AutofocusEnabled = IsAutofocusEnabled,
                SingleEyeMode = _projectionRig != null && _projectionRig.StereoEyeOverride != VrStereoEyeOverride.AutoXrStereo,
                SwapEyes = _projectionRig != null && _projectionRig.SwapEyes,
                ConvergenceDeg = scr.StereoConvergenceDeg,
                VerticalAlignDeg = scr.StereoVerticalDeg,
                AiConfigured = _voiceService != null && _voiceService.IsAiConfigured,
                AiStatusSummary = aiSummary,
                EyeRenderScale = rs,
                IpdMm = opt.IpdMm,
                DistortionEnabled = opt.DistortionEnabled,
                DistortionK1 = opt.DistortionK1,
                LensCenterX = opt.LensCenterX,
                LensCenterY = opt.LensCenterY,
                StereoVio6DofEnabled = opt.StereoVio6DofEnabled,
                ControllerHapticsEnabled = opt.ControllerHapticsEnabled,
                MountPitchDeg = opt.MountPitchDeg,
                MountRollDeg = opt.MountRollDeg,
                TelemetrySummary = telSummary
            };
        }

        public void SetLightsOut(bool dimmed)
        {
            _projectionRig?.SetCinemaEnvironmentEnabled(!dimmed);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void ToggleReclinedMode() => ToggleReclinedCeilingMode();

        public void SetWakeWordEnabled(bool enabled)
        {
            _voiceService?.SetAlwaysOnWakeEnabled(enabled);
        }

        public void ToggleVirtualKeyboard()
        {
            _controlBar?.OpenBrowserDrawerExplicit();
        }

        public void RequestExitOrHome() => ReturnToVrHome();

        public void SetBrightness(float value)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Brightness = Mathf.Clamp(value - 1.0f, -0.45f, 0.45f);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
        }

        public void SetSharpness(float sharpness01)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Sharpness = Mathf.Clamp01(sharpness01);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
        }

        public void SetColorTuning(float contrast, float saturation, float gamma)
        {
            if (_projectionRig == null) return;
            var img = _projectionRig.ImageSettings;
            img.Contrast = Mathf.Clamp(contrast, 0.5f, 2.0f);
            img.Saturation = Mathf.Clamp(saturation, 0.0f, 2.0f);
            img.Gamma = Mathf.Clamp(gamma, 0.5f, 2.0f);
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
        }

        public void SetDiopter(float leftDeg, float rightDeg)
        {
            SetDiopterPrescription(leftDeg, rightDeg, true, showOsd: false);
        }

        public void ApplyVisualPreset(int presetIndex)
        {
            if (_projectionRig == null) return;
            var img = VrImageSettings.Default;
            if (presetIndex == 1)
            {
                img.Sharpness = 0.65f;
                img.Contrast = 1.06f;
            }
            else if (presetIndex == 2)
            {
                img.Brightness = -0.14f;
                img.Contrast = 0.96f;
                img.Gamma = 1.08f;
            }
            _projectionRig.SetImageSettings(img);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetScreenDistance(float meters)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.ScreenDistanceMeters = Mathf.Clamp(meters, 1.5f, 8.0f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void CycleSizePreset()
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.ScreenWidthMeters = s.ScreenWidthMeters < 3.2f ? 3.8f : (s.ScreenWidthMeters < 4.6f ? 5.2f : 2.6f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetScreenCurvature(float deg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.ScreenCurvatureDeg = Mathf.Clamp(deg, 0f, 110f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void SetEnvironmentTheme(HvrEnvironmentTheme theme)
        {
            _projectionRig?.SetEnvironmentTheme(theme);
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetWebZoomPercent(int pct) { }

        public void SetAdvancedSpaceOffsets(float pitchDeg, float rollDeg, float domeZoom, float fisheyeFov)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.DomePitchOffsetDeg = Mathf.Clamp(pitchDeg, -60f, 89f);
            s.DomeRollOffsetDeg = Mathf.Clamp(rollDeg, -15f, 15f);
            s.DomeZoom = Mathf.Clamp(domeZoom, 0.55f, 1.40f);
            s.FisheyeFovDeg = Mathf.Clamp(fisheyeFov, 140f, 230f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void SetProjectionMode(int modeIndex)
        {
            if (modeIndex >= 0 && modeIndex <= 4)
            {
                SetProjectionModeManual((VrProjectionMode)modeIndex);
            }
        }

        public void SetStereoMode(int stereoIndex)
        {
            if (stereoIndex >= 0 && stereoIndex <= 2)
            {
                SetStereoModeManual((VrStereoMode)stereoIndex);
            }
        }

        public void SetAutofocusEnabled(bool enabled) => SetAutofocusExplicit(enabled);

        public void SetSingleEyeMode(bool enabled) => SetSingleEyeExplicit(enabled);

        public void SetStereoFineTuning(float convergenceDeg, float verticalAlignDeg)
        {
            if (_projectionRig == null) return;
            var s = _projectionRig.ScreenSettings;
            s.StereoConvergenceDeg = Mathf.Clamp(convergenceDeg, -12f, 12f);
            s.StereoVerticalDeg = Mathf.Clamp(verticalAlignDeg, -4f, 4f);
            _projectionRig.SetScreenSettings(s);
            PersistCurrentSettings();
        }

        public void TriggerOpticalTestPattern() => ActivateTestPattern();

        public void OpenAiConfigOnDesktop()
        {
            HvrVoiceAssistantService.OpenAiConfigFileOnDesktop(out string _);
        }

        public void ClearAiMemory()
        {
            _voiceService?.ClearAiConversationMemoryAsync();
            _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Check, "已清空 AI 多轮对话记忆", null, null, 2.2f);
        }

        public void SetEyeRenderScale(float scale)
        {
            float clamped = Mathf.Clamp(Mathf.Round(scale * 20f) / 20f, 0.80f, 2.25f);
            _displayGovernor?.SetRenderScale(clamped);
            SaveGlobalRenderScale(clamped);
        }

        public void SetIpdMm(float ipdMm)
        {
            HvrPassthroughRuntimeBridge.SetIpdMillimeters(ipdMm);
        }

        public void SetDistortion(bool enabled, float k1)
        {
            HvrPassthroughRuntimeBridge.SetDistortion(enabled, k1);
            _controlBar?.RefreshAllControls();
        }

        public void SetLensCenter(float cx, float cy)
        {
            HvrPassthroughRuntimeBridge.SetLensCenterOffset(cx, cy);
        }

        public void SetStereoVio6Dof(bool enabled)
        {
            HvrPassthroughRuntimeBridge.SetStereoVioEnabled(enabled);
            _controlBar?.RefreshAllControls();
        }

        public void SetControllerHapticsEnabled(bool enabled)
        {
            HvrPassthroughRuntimeBridge.SetControllerHapticsEnabled(enabled);
            _controlBar?.RefreshAllControls();
        }

        public void SetMountAngles(float pitchDeg, float rollDeg)
        {
            HvrPassthroughRuntimeBridge.SetMountOffsets(pitchDeg, rollDeg);
        }

        public void ResetToRecommendedDefaults()
        {
            HvrPassthroughRuntimeBridge.SetReclinedMode(false);
            HvrPassthroughRuntimeBridge.ResetOpticsToCv10Defaults();
            _projectionRig?.ResetScreenSettings();
            _projectionRig?.ResetImageSettings();
            PersistCurrentSettings();
            _controlBar?.RefreshAllControls();
        }

        public void SetCalibrationBeaconVisible(bool visible)
        {
            _projectionRig?.SetCalibrationBeaconVisible(visible);
        }
    }
}
