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
        // ==================== IHvrControlCenterHost Implementation ====================

        public HvrControlCenterSnapshot CaptureControlCenterSnapshot()
        {
            _driverBridge?.ReloadOpticsIfChangedOnDisk();
            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;
            bool deskOpen = _virtualCinema != null && _virtualCinema.IsActive;
            var opt = _driverBridge != null ? _driverBridge.OpticsConfig : new HvrOpticsProfileConfig();
            var hid = _driverBridge != null ? _driverBridge.HidConfig : new HvrHidProtocolConfig();
            var tel = _driverBridge != null ? _driverBridge.Telemetry : new HvrRuntimeTelemetrySnapshot();
            bool fresh = _driverBridge != null && _driverBridge.HasFreshTelemetry;

            string hwExtra = _driverBridge != null ? _driverBridge.GetFriendlyHardwareExtraLabel() : string.Empty;
            string extraPart = string.IsNullOrEmpty(hwExtra) ? string.Empty : $" · {hwExtra}";
            string telStr = fresh
                ? $"{_driverBridge.GetFriendlyTrackingModeLabel()}{extraPart} · {tel.compositor_fps:F0}Hz · 手柄 {_driverBridge.GetFriendlyControllerStatusLabel()}"
                : "自研驱动待机（当前桌面预览）";

            return new HvrControlCenterSnapshot
            {
                IsPlayerContext = false,
                IsBrowserContext = browserOpen,
                LightsOut = _hallEnvironment != null && _hallEnvironment.IsLightsOut,
                PassthroughMode = _activePassthroughMode,
                ReclinedMode = HvrPassthroughRuntimeBridge.IsReclinedMode,
                BareGlasses166g = fresh && tel.bare_glasses_mode,
                WakeWordEnabled = _voiceService != null && _voiceService.AlwaysOnWakeEnabled,
                Brightness = opt.brightness,
                Volume01 = AudioListener.volume,
                ScreenDistanceM = browserOpen ? _embeddedBrowser.ScreenDistanceMeters : (deskOpen ? _virtualCinema.ScreenDistanceMeters : 2.65f),
                Sharpness01 = opt.sharpness,
                LeftDiopterDeg = opt.left_diopter_deg,
                RightDiopterDeg = opt.right_diopter_deg,
                Contrast = opt.contrast,
                Saturation = 1.0f,
                Gamma = opt.gamma,
                ScreenWidthM = browserOpen ? _embeddedBrowser.ScreenWidthMeters : 2.75f,
                ScreenCurvatureDeg = browserOpen ? _embeddedBrowser.ScreenCurvatureDeg : (deskOpen ? _virtualCinema.ScreenCurvatureDeg : 22f),
                WebZoomPercent = browserOpen ? _embeddedBrowser.CurrentWebZoomPercent : 155,
                DomeZoom = 1.0f,
                FisheyeFovDeg = 180f,
                AiConfigured = _voiceService != null && _voiceService.IsAiConfigured,
                AiStatusSummary = _voiceService != null && _voiceService.IsAiConfigured
                    ? $"已连接 {_voiceService.AiProviderLabel} ({_voiceService.AiModelLabel})"
                    : "尚未填入云端 API Key（点击下方配置）",
                EyeRenderScale = ActiveEyeRenderScale,
                IpdMm = opt.ipd_meters * 1000f,
                DistortionEnabled = opt.distortion_enabled,
                DistortionK1 = opt.k1_green,
                LensCenterX = opt.lens_center_offset_x,
                LensCenterY = opt.lens_center_offset_y,
                StereoVio6DofEnabled = hid.enable_stereo_vio_6dof,
                ControllerHapticsEnabled = hid.enable_controller_haptics,
                MountPitchDeg = hid.mount_pitch_offset_deg,
                MountRollDeg = hid.mount_roll_offset_deg,
                TelemetrySummary = telStr
            };
        }

        public void SetLightsOut(bool dimmed)
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.SetLightsOut(dimmed);
            else if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.SetLightsOut(dimmed);
            else SetHallLightsDimmed(dimmed);
        }

        public void SetWakeWordEnabled(bool enabled)
        {
            _voiceService?.SetAlwaysOnWakeEnabled(enabled);
            RefreshControlCenterUi();
        }

        public void TriggerRecenter()
        {
            HvrUiAudioFeedback.PlayRecenter();
            TriggerFullRecenter();
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.RecenterScreenToGaze();
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.RecenterScreenToGaze();
            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
        }

        public void ToggleVirtualKeyboard()
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive)
            {
                _embeddedBrowser.ToggleVirtualKeyboard();
            }
            else
            {
                EnterEmbeddedBrowser(null);
                _embeddedBrowser?.ToggleVirtualKeyboard();
            }
        }

        public void RequestExitOrHome()
        {
            bool inHome = (_embeddedBrowser == null || !_embeddedBrowser.IsActive) &&
                          (_virtualCinema == null || !_virtualCinema.IsActive);
            if (inHome) RequestExitDesktop();
            else ShowMainDesktop();
        }

        public void SetBrightness(float value)
        {
            if (_driverBridge == null) return;
            _driverBridge.SetVisualTuning(value, _driverBridge.OpticsConfig.sharpness);
        }

        public void SetVolume(float volume01)
        {
            AudioListener.volume = Mathf.Clamp01(volume01);
        }

        public void SetSharpness(float sharpness01)
        {
            if (_driverBridge == null) return;
            _driverBridge.SetVisualTuning(_driverBridge.OpticsConfig.brightness, sharpness01);
        }

        public void SetColorTuning(float contrast, float saturation, float gamma)
        {
            if (_driverBridge == null) return;
            _driverBridge.SetVisualTuning(_driverBridge.OpticsConfig.brightness, _driverBridge.OpticsConfig.sharpness, contrast, gamma);
        }

        public void SetDiopter(float leftDeg, float rightDeg) => SetDiopterPrescription(leftDeg, rightDeg, true, false);

        public void ApplyVisualPreset(int presetIndex)
        {
            if (_driverBridge == null) return;
            if (presetIndex == 0) _driverBridge.SetVisualTuning(1.10f, 0.50f, 1.02f, 0.96f);
            else if (presetIndex == 1) _driverBridge.SetVisualTuning(1.14f, 0.78f, 1.06f, 0.95f);
            else _driverBridge.SetVisualTuning(0.86f, 0.42f, 1.00f, 0.98f);
            RefreshControlCenterUi();
            ShowQuietStatusChip(HvrIconKind.Sun, presetIndex == 0 ? "已切为标准画质" : (presetIndex == 1 ? "已切为高清锐化" : "已切为夜间护眼"), 2.0f);
        }

        public void SetScreenDistance(float meters)
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.SetScreenDistance(meters);
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.SetScreenDistance(meters);
        }

        public void CycleSizePreset()
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.TriggerCycleSizePreset();
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.CycleSizePreset();
        }

        public void SetScreenCurvature(float deg)
        {
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive) _embeddedBrowser.SetCurveDegreesExplicit(deg);
            if (_virtualCinema != null && _virtualCinema.IsActive) _virtualCinema.SetCurvature(deg);
            RefreshControlCenterUi();
        }

        public void SetEnvironmentTheme(HvrEnvironmentTheme theme)
        {
            _hallEnvironment?.SetTheme(theme);
            RefreshControlCenterUi();
        }

        public void SetWebZoomPercent(int pct) => _embeddedBrowser?.SetWebZoomPercent(pct);

        public void SetAdvancedSpaceOffsets(float pitchDeg, float rollDeg, float domeZoom, float fisheyeFov) { }
        public void SetProjectionMode(int modeIndex) { }
        public void SetStereoMode(int stereoIndex) { }
        public void SetAutofocusEnabled(bool enabled) { }
        public void SetSingleEyeMode(bool enabled) { }
        public void ToggleSwapEyes() { }
        public void SetStereoFineTuning(float convergenceDeg, float verticalAlignDeg) { }
        public void TriggerOpticalTestPattern() { }

        public void OpenAiConfigOnDesktop()
        {
            if (HvrVoiceAssistantService.OpenAiConfigFileOnDesktop(out string cfgPath))
            {
                ShowQuietStatusChip(HvrIconKind.Settings, "已在电脑桌面打开 hvr_ai_assistant.json", 3.2f);
            }
            else
            {
                ShowQuietStatusChip(HvrIconKind.Settings, $"未找到配置文件：{cfgPath}", 3.0f);
            }
        }

        public void ClearAiMemory()
        {
            _voiceService?.ClearAiConversationMemoryAsync();
            ShowQuietStatusChip(HvrIconKind.Undo, "已清空 AI 多轮对话记忆", 2.2f);
        }

        void IHvrControlCenterHost.SetEyeRenderScale(float scale) => SetEyeRenderScale(scale);
        public void SetIpdMm(float ipdMm) => _driverBridge?.SetIpdMillimeters(ipdMm);
        public void SetDistortion(bool enabled, float k1) { _driverBridge?.SetDistortion(enabled, k1); RefreshControlCenterUi(); }
        public void SetLensCenter(float cx, float cy) => _driverBridge?.SetLensCenterOffset(cx, cy);
        public void SetStereoVio6Dof(bool enabled) { _driverBridge?.SetStereoVioEnabled(enabled); RefreshControlCenterUi(); }
        public void SetControllerHapticsEnabled(bool enabled)
        {
            _driverBridge?.SetControllerHapticsEnabled(enabled);
            RefreshControlCenterUi();
            ShowQuietStatusChip(HvrIconKind.Settings, enabled ? "已开启手柄硬件震动" : "已关闭手柄硬件震动（静音）", 2.0f);
        }
        public void SetMountAngles(float pitchDeg, float rollDeg) => _driverBridge?.SetMountOffsets(pitchDeg, rollDeg);

        public void ResetToRecommendedDefaults()
        {
            _driverBridge?.ResetToCv10RecommendedPreset();
            SetEyeRenderScale(1.80f);
            _embeddedBrowser?.SetScreenDistance(2.65f);
            RefreshControlCenterUi();
            ShowQuietStatusChip(HvrIconKind.Undo, "已恢复 CV10 默认推荐画质与度数归零", 2.4f);
        }

        public void SetCalibrationBeaconVisible(bool visible)
        {
            _hallEnvironment?.SetBeaconVisible(visible);
        }


        private void PollVoicePassthroughAndRemoteActions()
        {
            if (_input == null) return;

            if (_input.VoiceTriggerDown) { ToggleVoiceListening(); return; }
            if (_input.PassthroughToggleDown) { CyclePassthroughMode(); return; }

            HvrRemoteActionFlags acts = _input.RemoteActionsDown;
            if (acts == HvrRemoteActionFlags.None) return;

            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;
            if ((acts & HvrRemoteActionFlags.HomeMenu) != 0)
            {
                if (browserOpen || (_virtualCinema != null && _virtualCinema.IsActive)) ShowMainDesktop();
                else ToggleControlCenter();
            }
            if ((acts & HvrRemoteActionFlags.Back) != 0)
            {
                if (_voiceService != null && _voiceService.IsSpeaking) _voiceService.StopSpeaking();
                else if (_vrMediaPicker != null && _vrMediaPicker.IsOpen) _vrMediaPicker.Close();
                else if (IsControlCenterOpen) CloseControlCenter();
                else if (browserOpen && _embeddedBrowser.IsVirtualKeyboardOpen) _embeddedBrowser.ToggleVirtualKeyboard();
                else if (browserOpen) _embeddedBrowser.ToggleHudVisible();
            }
            if ((acts & HvrRemoteActionFlags.PlayPause) != 0 && browserOpen) _embeddedBrowser.ToggleWebVideoPlayPause(0);
        }

        private void UpdateSixDofVisualFeedback()
        {
            if (_hallEnvironment == null) return;
            if (_driverBridge != null && _driverBridge.HasFreshTelemetry)
            {
                var t = _driverBridge.Telemetry;
                Vector3 delta = new Vector3(t.head_x, t.head_y - _driverBridge.OpticsConfig.standing_eye_height_meters, t.head_z);
                _hallEnvironment.UpdateSixDofBeacon(delta, t.vio_tracking_active);
            }
            else if (_input != null)
            {
                _hallEnvironment.UpdateSixDofBeacon(_input.HeadWorldPosition - new Vector3(0f, 1.25f, 0f), false);
            }
        }

        private bool IsSelfOrEmbeddedBrowserForeground()
        {
            if (Application.isFocused) return true;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                GetWindowThreadProcessId(fg, out uint pid);
                return pid != 0 && pid == _selfProcessId;
            }
            catch { return false; }
        }

        private void PollShortcuts()
        {
            bool canReadWin32Keys = IsSelfOrEmbeddedBrowserForeground();
            bool rawEsc = canReadWin32Keys && (HvrDesktopCaptureNative.GetAsyncKeyState(0x1B) & 0x8000) != 0;
            bool rawHome = canReadWin32Keys && (HvrDesktopCaptureNative.GetAsyncKeyState(0x24) & 0x8000) != 0;
            bool escTriggered = Input.GetKeyDown(KeyCode.Escape) || (rawEsc && !_prevGlobalEscDown);
            bool homeTriggered = Input.GetKeyDown(KeyCode.Home) || (rawHome && !_prevGlobalHomeDown);
            _prevGlobalEscDown = rawEsc;
            _prevGlobalHomeDown = rawHome;

            if (homeTriggered) { ShowMainDesktop(); return; }

            if (escTriggered)
            {
                if (_voiceService != null && _voiceService.IsSpeaking) _voiceService.StopSpeaking();
                else if (_vrMediaPicker != null && _vrMediaPicker.IsOpen) _vrMediaPicker.Close();
                else if (IsControlCenterOpen) CloseControlCenter();
                else if (_embeddedBrowser != null && _embeddedBrowser.IsActive) ShowMainDesktop();
                else if (_virtualCinema != null && _virtualCinema.IsActive) ShowMainDesktop();
                else RequestExitDesktop();
                return;
            }

            if (HvrUnifiedInputManager.SuppressKeyboardSelect) return;

            if (Input.GetKeyDown(KeyCode.R)) TriggerRecenter();
            else if (Input.GetKeyDown(KeyCode.U)) ToggleReclinedMode();
            else if (Input.GetKeyDown(KeyCode.Alpha1))
            {
                EnterEmbeddedCinema(null, fromBrowser: false, openBrowserDrawerIfEmpty: true);
            }
            else if (Input.GetKeyDown(KeyCode.Alpha2)) EnterEmbeddedBrowser(null);
            else if (Input.GetKeyDown(KeyCode.Alpha3))
            {
                VrHomeAppEntry piano = _catalog?.FindAppById("vr-piano");
                if (piano != null) LaunchApp(piano, null);
            }
            else if (Input.GetKeyDown(KeyCode.O)) PickVideoAndLaunchPlayer();
            else if (Input.GetKeyDown(KeyCode.V)) LaunchPlayerFromClipboardUrl();
            else if (Input.GetKeyDown(KeyCode.C)) OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
            else if (Input.GetKeyDown(KeyCode.F5)) _dashboard?.RefreshCatalogLists();
        }

        private void PollGlobalCinemaHotkeys()
        {
            if (_virtualCinema == null || !_virtualCinema.IsActive)
            {
                _prevF4Down = _prevF6Down = _prevF7Down = _prevF8Down = false;
                return;
            }

            bool altHeld = (HvrDesktopCaptureNative.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool f4 = !altHeld && (HvrDesktopCaptureNative.GetAsyncKeyState(0x73) & 0x8000) != 0;
            bool f6 = (HvrDesktopCaptureNative.GetAsyncKeyState(0x75) & 0x8000) != 0;
            bool f7 = (HvrDesktopCaptureNative.GetAsyncKeyState(0x76) & 0x8000) != 0;
            bool f8 = (HvrDesktopCaptureNative.GetAsyncKeyState(0x77) & 0x8000) != 0;

            if (f4 && !_prevF4Down) TriggerRecenter();
            if (f6 && !_prevF6Down) ShowMainDesktop();
            if (f7 && !_prevF7Down) _virtualCinema.ToggleLightsOut();
            if (f8 && !_prevF8Down) LaunchPlayerFromClipboardUrl();

            _prevF4Down = f4; _prevF6Down = f6; _prevF7Down = f7; _prevF8Down = f8;
        }

        private void ScheduleQuitForHandoff()
        {
            if (Application.isEditor) return;
            if (_transitionFader != null)
            {
                _transitionFader.FadeToBlackAndInvoke(0.06f, PerformSafeQuit);
            }
            else
            {
                PerformSafeQuit();
            }
        }

        private static void PerformSafeQuit()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        private void HandleTrackingModeChanged(HvrTrackingMode previous, HvrTrackingMode current)
        {
            Debug.Log($"[HVR Spatial OS] 追踪模式切换：{previous} -> {current}");
        }
    }
}
