using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using HvrApps.VrHome.Launcher;
using HvrGlass.Core;
using UnityEngine;

namespace HvrApps.VrHome.Driver
{
    [Serializable]
    public sealed class HvrRuntimeTelemetrySnapshot
    {
        public string tracking_source = "Offline";
        public bool hid_connected;
        public long hid_packets;
        public bool uvc_running;
        public bool vio_enabled;
        public bool vio_tracking_active;
        public long vio_slam_frames;
        public long vio_ir_frames;
        public int vio_features;
        public int vio_inliers;
        public int vio_ir_blobs;
        public float vio_process_ms;
        public float head_x;
        public float head_y = 1.25f;
        public float head_z;
        public long presented_frames;
        public float compositor_fps;
        public int compositor_output;
        public int passthrough_mode;
        public int active_hid_pid;
        public bool bare_glasses_mode;
        public bool reclined_mode;
        public float left_diopter_deg;
        public float right_diopter_deg;
        public bool auto_diopter_balance = true;
        public float left_optical_zoom = 1.0f;
        public float right_optical_zoom = 1.0f;
        public bool ctrl_left_connected;
        public bool ctrl_right_connected;
        public bool ctrl_left_imu;
        public bool ctrl_right_imu;
        public bool ctrl_left_6dof;
        public bool ctrl_right_6dof;
        public int ctrl_left_battery;
        public int ctrl_right_battery;
        public int ctrl_left_ir_leds;
        public int ctrl_right_ir_leds;
        public bool ctrl_left_low_battery;
        public bool ctrl_right_low_battery;
        public float ctrl_left_pnp_rms_px;
        public float ctrl_right_pnp_rms_px;
        public bool ctrl_haptics_enabled;
        public long ctrl_haptics_sent;
        public bool mag_yaw_locked;
        public int mag_accuracy;
        public string calib_source = "default";
        public string calib_hash = string.Empty;
        public bool cv10_btn_connected;
        public string cv10_last_button = string.Empty;
        public long cv10_button_events;
    }

    [Serializable]
    public sealed class HvrHidProtocolConfig
    {
        public string comment = "Live-verified PURE BIG-ENDIAN USB HID protocol + Par-CG012 Built-In Stereo-VIO 6DoF + CV10 166g Bare 107E IMU.";
        public int usb_vid = 4817;
        public int cv10_pid = 4222;
        public int cg012_pid = 14857;
        public string preferred_device = "cg012";
        public string packet_mode = "par_cg012";
        public int report_id_filter = 1;
        public int min_report_bytes = 34;
        public float imu_sample_rate_hz = 1000.0f;
        public int gyro_offset_bytes = 28;
        public int accel_offset_bytes = 21;
        public int quat_offset_bytes = 4;
        public bool quat_is_float32 = true;
        public double gyro_scale_rad_per_lsb = 0.0010652644;
        public double accel_scale_m_s2_per_lsb = 0.0023942017;
        public int axis_map_x = 1;
        public int axis_map_y = 2;
        public int axis_map_z = 3;
        public float mount_pitch_offset_deg = 11.0f;
        public float mount_roll_offset_deg = 0.0f;
        public bool enable_stereo_vio_6dof = true;
        public bool enable_controller_haptics = false;
        public float haptics_intensity_scale = 0.65f;
        public bool enable_cv10_mag_yaw_lock = true;
        public bool enable_controller_pnp_eskf = true;
        public bool reclined_mode = false;
        public int recenter_nonce = 0;
        public float madgwick_beta = 0.018f;
        public bool auto_gyro_bias_calibration = true;
        public bool enable_opentrack_udp = true;
        public int opentrack_udp_port = 4242;
        public bool enable_keyboard_sim_fallback = true;
        public string wake_feature_report_hex = string.Empty;
        public string wake_output_report_hex = string.Empty;
        public string slam_plugin_dll = string.Empty;
    }

    [Serializable]
    public sealed class HvrOpticsProfileConfig
    {
        public string device_name = "HUAWEI VR Glass (CV10)";
        public string edid_manufacturer = "HWV";
        public int edid_product_code = 3;
        public string edid_friendly_name = "HUAWEIAV03";
        public int panel_width = 3200;
        public int panel_height = 1600;
        public float refresh_rate_hz = 90.0f;
        public int recommended_eye_width = 1600;
        public int recommended_eye_height = 1600;
        public int max_eye_width = 3840;
        public int max_eye_height = 3840;
        public float ipd_meters = 0.064f;
        public float eye_relief_meters = 0.015f;
        public float seconds_from_vsync_to_photons = 0.011111f;
        public float fov_left_deg = 37.5f;
        public float fov_right_deg = 37.5f;
        public float fov_up_deg = 37.5f;
        public float fov_down_deg = 37.5f;
        public bool distortion_enabled = true;
        public bool swap_eyes = false;
        public int left_eye_rotation_deg = 270;
        public int right_eye_rotation_deg = 90;
        public bool flip_x = false;
        public bool flip_y = false;
        public float lens_center_offset_x = 0.0f;
        public float lens_center_offset_y = 0.0f;
        public float lens_center_offset_y_diff = 0.0f;
        public float distortion_scale = 1.0f;
        public float k1_red = 0.022f;
        public float k2_red = 0.002f;
        public float k3_red = 0.000f;
        public float k1_green = 0.021f;
        public float k2_green = 0.002f;
        public float k3_green = 0.000f;
        public float k1_blue = 0.020f;
        public float k2_blue = 0.002f;
        public float k3_blue = 0.000f;
        public float vignette_start_radius = 0.98f;
        public float vignette_end_radius = 1.08f;
        public float sharpness = 0.45f;
        public float brightness = 1.10f;
        public float contrast = 1.03f;
        public float gamma = 0.96f;
        public int passthrough_mode = 0;
        public int passthrough_camera_mode = 1;
        public float passthrough_opacity = 0.92f;
        public int passthrough_tint = 0;
        public float left_diopter_deg = 0.0f;
        public float right_diopter_deg = 0.0f;
        public bool auto_diopter_balance = true;
        public float left_eye_scale_trim = 0.0f;
        public float right_eye_scale_trim = 0.0f;
        public bool reclined_mode = false;
        public string compositor_mode = "auto";
        public int preview_width = 1600;
        public int preview_height = 800;
        public float standing_eye_height_meters = 1.25f;
    }

    /// <summary>
    /// VR 空间桌面 ↔ 自研 C++20 OpenXR 驱动实时桥接层：
    /// - 以非阻塞共享只读模式轮询 hvr_runtime_telemetry.json，实时展示 1000Hz IMU、Stereo-VIO 6DoF、
    ///   15fps SLAM 特征点/内点、30fps IR 手柄帧与 90Hz 合成帧率；
    /// - 在 VR 内直接热编辑 hvr_hid_protocol.json 与 hvr_optics_profile.json（0.3s~0.5s 实时生效，无需重启）：
    ///   支持开关 Stereo-VIO 6DoF、触发硬件 6DoF 归零重居中（递增 recenter_nonce）、调节安装俯仰/横滚角、
    ///   调节光学畸变 k1 与镜片光学中心 X/Y。
    /// </summary>
    public sealed class HvrNativeDriverBridge
    {
        public string HidTemplatePath { get; }
        public string HidConfigPath { get; }
        public string OpticsTemplatePath { get; }
        public string OpticsConfigPath { get; }
        public string TelemetryPath { get; }

        public HvrHidProtocolConfig HidConfig { get; private set; } = new HvrHidProtocolConfig();
        public HvrOpticsProfileConfig OpticsConfig { get; private set; } = new HvrOpticsProfileConfig();
        public HvrRuntimeTelemetrySnapshot Telemetry { get; private set; } = new HvrRuntimeTelemetrySnapshot();

        public bool HasFreshTelemetry { get; private set; }
        public DateTime LastTelemetryUtc { get; private set; }
        private ulong _lastHidStamp;
        private ulong _lastOpticsStamp;

        public HvrNativeDriverBridge(
            string customWorkspaceRoot = null,
            string customHidPath = null,
            string customOpticsPath = null,
            string customTelemetryPath = null)
        {
            string root = !string.IsNullOrWhiteSpace(customWorkspaceRoot)
                ? Path.GetFullPath(customWorkspaceRoot)
                : VrHomeAppCatalog.ResolveWorkspaceRoot();

            string driverRoot = Path.Combine(root, "native", "hvr-openxr-runtime");
            if (!string.IsNullOrWhiteSpace(customHidPath))
            {
                HidTemplatePath = customHidPath;
                HidConfigPath = customHidPath;
            }
            else
            {
                HidTemplatePath = Path.Combine(driverRoot, "config", "hvr_hid_protocol.json");
                HidConfigPath = HvrRuntimeConfigStore.DeriveLocalOverridePath(HidTemplatePath);
            }

            if (!string.IsNullOrWhiteSpace(customOpticsPath))
            {
                OpticsTemplatePath = customOpticsPath;
                OpticsConfigPath = customOpticsPath;
            }
            else
            {
                OpticsTemplatePath = Path.Combine(driverRoot, "config", "hvr_optics_profile.json");
                OpticsConfigPath = HvrRuntimeConfigStore.DeriveLocalOverridePath(OpticsTemplatePath);
            }

            string envTel = Environment.GetEnvironmentVariable("HVR_TELEMETRY_FILE");
            TelemetryPath = !string.IsNullOrWhiteSpace(customTelemetryPath)
                ? customTelemetryPath
                : (!string.IsNullOrWhiteSpace(envTel)
                    ? envTel
                    : Path.Combine(driverRoot, "build", "hvr_runtime_telemetry.json"));

            LoadConfigs();
            PollTelemetry();
        }

        public void LoadConfigs()
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadHidIfChangedOnDisk(force: true);
                ReloadOpticsIfChangedOnDisk(force: true);
            }
        }

        public void ReloadHidIfChangedOnDisk(bool force = false)
        {
            if (string.IsNullOrEmpty(HidConfigPath)) return;
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                try
                {
                    ulong stamp = HvrRuntimeConfigStore.GetEffectiveConfigStamp(HidTemplatePath, HidConfigPath);
                    if (!force && (stamp == 0UL || stamp == _lastHidStamp))
                    {
                        return;
                    }
                    if (HvrRuntimeConfigStore.TryReadEffectiveJson(HidTemplatePath, HidConfigPath, out string hidJson) &&
                        !string.IsNullOrWhiteSpace(hidJson))
                    {
                        var parsed = JsonUtility.FromJson<HvrHidProtocolConfig>(hidJson);
                        if (parsed != null)
                        {
                            bool keepReclined = OpticsConfig != null ? OpticsConfig.reclined_mode : parsed.reclined_mode;
                            HidConfig = parsed;
                            HidConfig.reclined_mode = keepReclined;
                            _lastHidStamp = stamp;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[HvrDriverBridge] 解析 HID 配置失败：{ex.Message}");
                }
            }
        }

        public void ReloadOpticsIfChangedOnDisk(bool force = false)
        {
            if (string.IsNullOrEmpty(OpticsConfigPath)) return;
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                try
                {
                    ulong stamp = HvrRuntimeConfigStore.GetEffectiveConfigStamp(OpticsTemplatePath, OpticsConfigPath);
                    if (!force && (stamp == 0UL || stamp == _lastOpticsStamp))
                    {
                        return;
                    }
                    if (HvrRuntimeConfigStore.TryReadEffectiveJson(OpticsTemplatePath, OpticsConfigPath, out string opticsJson) &&
                        !string.IsNullOrWhiteSpace(opticsJson))
                    {
                        var parsed = JsonUtility.FromJson<HvrOpticsProfileConfig>(opticsJson);
                        if (parsed != null)
                        {
                            OpticsConfig = parsed;
                            HidConfig.reclined_mode = OpticsConfig.reclined_mode;
                            _lastOpticsStamp = stamp;
                            HvrPassthroughRuntimeBridge.SetReclinedMode(OpticsConfig.reclined_mode, false);
                            HvrPassthroughRuntimeBridge.SetDiopterPrescription(
                                OpticsConfig.left_diopter_deg,
                                OpticsConfig.right_diopter_deg,
                                OpticsConfig.auto_diopter_balance,
                                false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("reload_opt:" + OpticsConfigPath,
                        $"[HvrDriverBridge] 热同步磁盘光学配置异常：{ex.Message}");
                }
            }
        }

        public bool PollTelemetry()
        {
            if (!File.Exists(TelemetryPath))
            {
                HasFreshTelemetry = false;
                return false;
            }

            try
            {
                DateTime mtime = File.GetLastWriteTimeUtc(TelemetryPath);
                if (TryReadSharedText(TelemetryPath, out string json) && !string.IsNullOrWhiteSpace(json))
                {
                    var snap = JsonUtility.FromJson<HvrRuntimeTelemetrySnapshot>(json);
                    if (snap != null)
                    {
                        Telemetry = snap;
                        LastTelemetryUtc = mtime;
                        HasFreshTelemetry = (DateTime.UtcNow - mtime).TotalSeconds <= 4.0;
                        return true;
                    }
                }
            }
            catch
            {
                // 驱动写入瞬间跳过本帧，下个 0.3s 周期再读
            }

            return false;
        }

        public bool SaveHidConfig()
        {
            string json = JsonUtility.ToJson(HidConfig, true);
            bool ok = HvrRuntimeConfigStore.SaveTypedJsonMergedAtomic(HidTemplatePath, HidConfigPath, json);
            if (ok)
            {
                _lastHidStamp = HvrRuntimeConfigStore.GetEffectiveConfigStamp(HidTemplatePath, HidConfigPath);
            }
            return ok;
        }

        public bool SaveOpticsConfig()
        {
            string json = JsonUtility.ToJson(OpticsConfig, true);
            bool ok = HvrRuntimeConfigStore.SaveTypedJsonMergedAtomic(OpticsTemplatePath, OpticsConfigPath, json);
            if (ok)
            {
                _lastOpticsStamp = HvrRuntimeConfigStore.GetEffectiveConfigStamp(OpticsTemplatePath, OpticsConfigPath);
            }
            return ok;
        }

        public bool TriggerHardwareRecenter()
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadHidIfChangedOnDisk();
                HidConfig.recenter_nonce += 1;
                return SaveHidConfig();
            }
        }

        public bool SetStereoVioEnabled(bool enabled)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadHidIfChangedOnDisk();
                HidConfig.enable_stereo_vio_6dof = enabled;
                return SaveHidConfig();
            }
        }

        public bool SetControllerHapticsEnabled(bool enabled)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadHidIfChangedOnDisk();
                HidConfig.enable_controller_haptics = enabled;
                return SaveHidConfig();
            }
        }

        public bool SetMountOffsets(float pitchDeg, float rollDeg)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadHidIfChangedOnDisk();
                HidConfig.mount_pitch_offset_deg = Mathf.Clamp(pitchDeg, -25f, 25f);
                HidConfig.mount_roll_offset_deg = Mathf.Clamp(rollDeg, -15f, 15f);
                return SaveHidConfig();
            }
        }

        public bool SetDistortion(bool enabled, float k1Green)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                float k1 = Mathf.Clamp(k1Green, 0f, 0.18f);
                OpticsConfig.distortion_enabled = enabled;
                OpticsConfig.k1_green = k1;
                OpticsConfig.k1_red = Mathf.Clamp(k1 + 0.002f, 0f, 0.20f);
                OpticsConfig.k1_blue = Mathf.Clamp(k1 - 0.002f, 0f, 0.18f);
                return SaveOpticsConfig();
            }
        }

        public bool SetLensCenterOffset(float offsetX, float offsetY)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                OpticsConfig.lens_center_offset_x = Mathf.Clamp(offsetX, -0.15f, 0.15f);
                OpticsConfig.lens_center_offset_y = Mathf.Clamp(offsetY, -0.15f, 0.15f);
                return SaveOpticsConfig();
            }
        }

        public bool SetIpdMillimeters(float ipdMm)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                OpticsConfig.ipd_meters = Mathf.Clamp(ipdMm, 54f, 74f) * 0.001f;
                return SaveOpticsConfig();
            }
        }

        public bool SetVisualTuning(float brightness, float sharpness, float contrast = -1f, float gamma = -1f)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                OpticsConfig.brightness = Mathf.Clamp(brightness, 0.70f, 1.60f);
                OpticsConfig.sharpness = Mathf.Clamp01(sharpness);
                if (contrast > 0f) OpticsConfig.contrast = Mathf.Clamp(contrast, 0.80f, 1.35f);
                if (gamma > 0f) OpticsConfig.gamma = Mathf.Clamp(gamma, 0.75f, 1.25f);
                return SaveOpticsConfig();
            }
        }

        public bool SetPassthroughMode(HvrPassthroughMode mode, int optionalTint = -1)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                OpticsConfig.passthrough_mode = Mathf.Clamp((int)mode, 0, 2);
                if (optionalTint >= 0)
                {
                    OpticsConfig.passthrough_tint = optionalTint > 0 ? 1 : 0;
                }
                return SaveOpticsConfig();
            }
        }

        public bool SetPassthroughStyle(float opacity = -1f, int tint = -1)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                if (opacity > 0f)
                {
                    float normOp = opacity > 1.5f ? (opacity / 100f) : opacity;
                    OpticsConfig.passthrough_opacity = Mathf.Clamp(
                        normOp,
                        HvrRuntimeConfigStore.MinPassthroughOpacity,
                        HvrRuntimeConfigStore.MaxPassthroughOpacity);
                }
                if (tint >= 0)
                {
                    OpticsConfig.passthrough_tint = tint > 0 ? 1 : 0;
                }
                return SaveOpticsConfig();
            }
        }

        public HvrPassthroughMode GetActivePassthroughMode()
        {
            if (HasFreshTelemetry)
            {
                return (HvrPassthroughMode)Mathf.Clamp(Telemetry.passthrough_mode, 0, 2);
            }
            return (HvrPassthroughMode)Mathf.Clamp(OpticsConfig.passthrough_mode, 0, 2);
        }

        public bool SetReclinedMode(bool reclined)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                HidConfig.reclined_mode = reclined;
                OpticsConfig.reclined_mode = reclined;
                HvrPassthroughRuntimeBridge.SetReclinedMode(reclined, false);
                return SaveOpticsConfig();
            }
        }

        public bool SetDiopterPrescription(float leftDeg, float rightDeg, bool autoBalance = true)
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadOpticsIfChangedOnDisk();
                OpticsConfig.left_diopter_deg = Mathf.Round(Mathf.Clamp(leftDeg, 0f, 700f));
                OpticsConfig.right_diopter_deg = Mathf.Round(Mathf.Clamp(rightDeg, 0f, 700f));
                OpticsConfig.auto_diopter_balance = autoBalance;
                HvrPassthroughRuntimeBridge.SetDiopterPrescription(
                    OpticsConfig.left_diopter_deg,
                    OpticsConfig.right_diopter_deg,
                    autoBalance,
                    false);
                return SaveOpticsConfig();
            }
        }

        public bool ResetToCv10RecommendedPreset()
        {
            lock (HvrRuntimeConfigStore.SyncRoot)
            {
                ReloadHidIfChangedOnDisk();
                ReloadOpticsIfChangedOnDisk();
                HidConfig.cv10_pid = 4222;
                HidConfig.mount_pitch_offset_deg = 11.0f;
                HidConfig.mount_roll_offset_deg = 0.0f;
                HidConfig.enable_stereo_vio_6dof = true;
                HidConfig.enable_controller_haptics = false;
                HidConfig.haptics_intensity_scale = 0.65f;
                HidConfig.enable_cv10_mag_yaw_lock = true;
                HidConfig.enable_controller_pnp_eskf = true;
                HidConfig.reclined_mode = false;
                HidConfig.recenter_nonce += 1;

                OpticsConfig.ipd_meters = 0.064f;
                OpticsConfig.fov_left_deg = 37.5f;
                OpticsConfig.fov_right_deg = 37.5f;
                OpticsConfig.fov_up_deg = 37.5f;
                OpticsConfig.fov_down_deg = 37.5f;
                OpticsConfig.distortion_enabled = true;
                OpticsConfig.left_eye_rotation_deg = 270;
                OpticsConfig.right_eye_rotation_deg = 90;
                OpticsConfig.lens_center_offset_x = 0.0f;
                OpticsConfig.lens_center_offset_y = 0.0f;
                OpticsConfig.lens_center_offset_y_diff = 0.0f;
                OpticsConfig.k1_red = 0.022f;
                OpticsConfig.k1_green = 0.021f;
                OpticsConfig.k1_blue = 0.020f;
                OpticsConfig.k2_red = 0.002f;
                OpticsConfig.k2_green = 0.002f;
                OpticsConfig.k2_blue = 0.002f;
                OpticsConfig.vignette_start_radius = 0.98f;
                OpticsConfig.vignette_end_radius = 1.08f;
                OpticsConfig.sharpness = 0.45f;
                OpticsConfig.brightness = 1.10f;
                OpticsConfig.contrast = 1.03f;
                OpticsConfig.gamma = 0.96f;
                OpticsConfig.passthrough_mode = 0;
                OpticsConfig.passthrough_opacity = 0.92f;
                OpticsConfig.passthrough_tint = 0;
                OpticsConfig.left_diopter_deg = 0.0f;
                OpticsConfig.right_diopter_deg = 0.0f;
                OpticsConfig.auto_diopter_balance = true;
                OpticsConfig.left_eye_scale_trim = 0.0f;
                OpticsConfig.right_eye_scale_trim = 0.0f;
                OpticsConfig.reclined_mode = false;

                HvrPassthroughRuntimeBridge.SetReclinedMode(false, false);
                HvrPassthroughRuntimeBridge.SetDiopterPrescription(0f, 0f, true, false);

                bool ok1 = SaveHidConfig();
                bool ok2 = SaveOpticsConfig();
                return ok1 && ok2;
            }
        }

        public string GetFriendlyTrackingModeLabel()
        {
            if (!HasFreshTelemetry)
            {
                return "桌面预览模式（未接自研驱动）";
            }

            if (Telemetry.vio_tracking_active)
            {
                return "6DoF Stereo-VIO 已锁定";
            }

            if (Telemetry.bare_glasses_mode)
            {
                return Telemetry.mag_yaw_locked
                    ? "166g 裸镜 9轴磁力计锁偏航"
                    : "166g 裸镜内置 1kHz IMU 直连";
            }

            if (Telemetry.uvc_running && Telemetry.vio_enabled)
            {
                return "6DoF 初始化中 (IMU 1000Hz)";
            }

            if (Telemetry.hid_connected)
            {
                return "3DoF 1000Hz IMU 直连";
            }

            return Telemetry.tracking_source;
        }

        public string GetFriendlyControllerStatusLabel()
        {
            if (!HasFreshTelemetry)
            {
                return "未连接";
            }

            bool l = Telemetry.ctrl_left_connected;
            bool r = Telemetry.ctrl_right_connected;
            if (!l && !r)
            {
                return "待机/未唤醒";
            }

            string fmtHand(string tag, bool conn, bool opt6, int bat, bool lowBat, int leds, float rmsPx)
            {
                if (!conn) return $"{tag}:关";
                string batTag = lowBat ? $"<color=#FF7878>{bat}%低电</color>" : $"{bat}%";
                if (opt6)
                {
                    string rmsTag = rmsPx > 0.01f ? $"/{rmsPx:F1}px" : string.Empty;
                    return $"{tag}:{batTag}·6DoF({leds}LED{rmsTag})";
                }
                return $"{tag}:{batTag}·3DoF";
            }

            return $"{fmtHand("左", l, Telemetry.ctrl_left_6dof, Telemetry.ctrl_left_battery, Telemetry.ctrl_left_low_battery, Telemetry.ctrl_left_ir_leds, Telemetry.ctrl_left_pnp_rms_px)}  {fmtHand("右", r, Telemetry.ctrl_right_6dof, Telemetry.ctrl_right_battery, Telemetry.ctrl_right_low_battery, Telemetry.ctrl_right_ir_leds, Telemetry.ctrl_right_pnp_rms_px)}";
        }

        public string GetFriendlyHardwareExtraLabel()
        {
            if (!HasFreshTelemetry)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(64);
            if (!string.IsNullOrWhiteSpace(Telemetry.calib_hash))
            {
                sb.Append("KB4+Flash");
            }
            else if (!string.IsNullOrWhiteSpace(Telemetry.calib_source))
            {
                sb.Append("KB4");
            }

            if (Telemetry.bare_glasses_mode && Telemetry.mag_yaw_locked)
            {
                if (sb.Length > 0) sb.Append("·");
                sb.Append("9轴锁偏航");
            }

            if (Telemetry.cv10_btn_connected)
            {
                if (sb.Length > 0) sb.Append("·");
                sb.Append("机身键在线");
            }

            return sb.ToString();
        }

        private static bool TryReadSharedText(string path, out string content)
        {
            return HvrRuntimeConfigStore.TryReadSharedText(path, out content);
        }
    }
}
