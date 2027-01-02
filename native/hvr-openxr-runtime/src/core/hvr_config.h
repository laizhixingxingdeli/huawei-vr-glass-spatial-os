#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace hvr {

struct HvrOpticsProfile {
    std::string device_name = "HUAWEI VR Glass (CV10)";
    std::string edid_manufacturer = "HWV";
    uint16_t edid_product_code = 3;
    std::string edid_friendly_name = "HUAWEIAV03";

    uint32_t panel_width = 3200;
    uint32_t panel_height = 1600;
    float refresh_rate_hz = 90.0f;

    uint32_t recommended_eye_width = 1600;
    uint32_t recommended_eye_height = 1600;
    uint32_t max_eye_width = 3840;
    uint32_t max_eye_height = 3840;

    float ipd_meters = 0.064f;
    float eye_relief_meters = 0.015f;
    float seconds_from_vsync_to_photons = 0.011111f;

    // CV10 2.1" 1600x1600 Pancake optics physical FOV is ~90 deg DIAGONAL (~75x75 deg H/V = +/-37.5 deg):
    // matching physical lens FOV eliminates wide-angle world swim/distortion AND yields +28% angular PPD clarity!
    float fov_left_deg = 37.5f;
    float fov_right_deg = 37.5f;
    float fov_up_deg = 37.5f;
    float fov_down_deg = 37.5f;

    bool distortion_enabled = true;
    bool swap_eyes = false;
    int left_eye_rotation_deg = 270;   // HWV0003 physical left LCD is mounted +90 CW -> pre-rotate 270 (-90 CCW)
    int right_eye_rotation_deg = 90;   // HWV0003 physical right LCD is mounted -90 CCW -> pre-rotate +90 CW
    bool flip_x = false;
    bool flip_y = false;
    float lens_center_offset_x = 0.0f;
    float lens_center_offset_y = 0.0f;
    float lens_center_offset_y_diff = 0.0f; // Differential per-eye vertical alignment (+Left / -Right NDC)
    float distortion_scale = 1.0f;

    // Gentle true CV10 3-element pancake curve (low barrel k1 + minimal R/B split to prevent artificial color-fringe ghosting)
    float k1_red = 0.022f, k2_red = 0.002f, k3_red = 0.0f;
    float k1_green = 0.021f, k2_green = 0.002f, k3_green = 0.0f;
    float k1_blue = 0.020f, k2_blue = 0.002f, k3_blue = 0.0f;

    float vignette_start_radius = 0.98f;
    float vignette_end_radius = 1.08f;

    // Perceptual visual tuning for CV10 pancake optics (hot-reloaded live)
    float sharpness = 0.45f;
    float brightness = 1.10f;
    float contrast = 1.03f;
    float gamma = 0.96f;

    // Par-CG012 Passthrough & Desk Portal (0=Off, 1=Full, 2=Desk Keyboard/Mouse Portal)
    // passthrough_camera_mode: 1=Single Cam0 Monocular to both eyes (default, zero double vision since cameras sit above brow),
    //                          2=Single Cam1 Monocular to both eyes, 0=Dual Stereo L/R
    int passthrough_mode = 0;
    int passthrough_camera_mode = 1;
    float passthrough_opacity = 0.92f;
    int passthrough_tint = 0; // 0=Crisp Monochrome, 1=Cyan AR Edge Night-Vision

    // Electronic Myopia Diopter Auto-Balancing (0~700 deg = 0.00D ~ -7.00D per eye) & Reclined Pillow Mode
    float left_diopter_deg = 0.0f;
    float right_diopter_deg = 0.0f;
    bool auto_diopter_balance = true;
    float left_eye_scale_trim = 0.0f;
    float right_eye_scale_trim = 0.0f;
    bool reclined_mode = false;

    // "auto" (DisplayCore -> DXGI HWV0003 -> Preview), "direct", "dxgi", "preview", "headless"
    std::string compositor_mode = "auto";
    uint32_t preview_width = 1600;
    uint32_t preview_height = 800;
    float standing_eye_height_meters = 1.25f;
};

struct HvrHidProtocolConfig {
    uint16_t usb_vid = 0x12D1;
    uint16_t cv10_pid = 0x107E; // Real CV10 166g bare-glasses mainboard 1000Hz IMU HID (UsagePage=0x00FF, In=60B, Feat=128B)
    uint16_t cg012_pid = 0x3A09;
    std::string preferred_device = "cg012"; // "auto", "cv10", "cg012"
    std::string packet_mode = "par_cg012";  // "par_cg012", "cv10_107e", "imu_int16", "imu_float32", "quat_float32"
    int report_id_filter = -1;
    int min_report_bytes = 16;
    float imu_sample_rate_hz = 1000.0f;

    int gyro_offset_bytes = 28;
    int accel_offset_bytes = 21;
    int quat_offset_bytes = 4;
    bool quat_is_float32 = true;

    float gyro_scale_rad_per_lsb = 0.0010652644f;
    float accel_scale_m_s2_per_lsb = 0.0023942017f;

    // Signed 1-based axis mapping: +/-1=X, +/-2=Y, +/-3=Z
    int axis_map_x = 1;
    int axis_map_y = 2;
    int axis_map_z = 3;

    // Physical mounting angle compensation of Par-CG012 clip on CV10 brow (degrees)
    float mount_pitch_offset_deg = 11.0f;
    float mount_roll_offset_deg = 0.0f;

    // Built-in self-owned Par-CG012 Stereo-VIO 6DoF head tracking & 166g bare-glasses reclined mode
    bool enable_stereo_vio_6dof = true;
    bool reclined_mode = false;
    int recenter_nonce = 0;

    // Full-hardware utilization controls (hot-reloaded via *.local.json)
    bool enable_controller_haptics = false; // Default muted per user preference; toggleable in VR Settings
    float haptics_intensity_scale = 0.65f;  // [0.10 .. 1.00]
    bool enable_cv10_mag_yaw_lock = true;   // 9-axis magnetometer yaw lock on CV10 bare-glasses (12D1:107E)
    bool enable_controller_pnp_eskf = true; // 16-LED rigid-body 6DoF PnP + ESKF orientation/yaw fusion

    float madgwick_beta = 0.018f;
    bool auto_gyro_bias_calibration = true;
    bool enable_opentrack_udp = true;
    uint16_t opentrack_udp_port = 4242;
    bool enable_keyboard_sim_fallback = true;

    std::vector<uint8_t> wake_feature_report;
    std::vector<uint8_t> wake_output_report;
    std::string slam_plugin_dll;
};

struct EyeDiopterCompensation {
    float optical_magnification = 1.0f; // Physical pancake angular magnification M(|D|) = (1 + f0*|D|) / (1 + de*|D|)
    float uv_zoom = 1.0f;               // Per-eye UV zoom (>=1.0 shrinks over-magnified high-myopia eye to match fellow eye)
    float lca_red_mul = 1.0f;           // Per-eye lateral chromatic dispersion Red radial multiplier
    float lca_blue_mul = 1.0f;          // Per-eye lateral chromatic dispersion Blue radial multiplier
    float prism_center_dx = 0.0f;       // Prentice's rule differential horizontal phoria offset (NDC)
    float effective_sharpness = 0.55f;  // Off-nominal conjugate MTF micro-sharpening
};

void ComputePerEyeDiopterCompensation(
    const HvrOpticsProfile& profile,
    EyeDiopterCompensation& out_left,
    EyeDiopterCompensation& out_right);

bool LoadOpticsProfile(const std::string& path, HvrOpticsProfile& out_profile);
bool LoadHidProtocolConfig(const std::string& path, HvrHidProtocolConfig& out_config);
bool LoadEffectiveOpticsProfile(const std::string& base_path, HvrOpticsProfile& out_profile);
bool LoadEffectiveHidProtocolConfig(const std::string& base_path, HvrHidProtocolConfig& out_config);
std::string DeriveLocalOverridePath(const std::string& base_path);
uint64_t GetEffectiveConfigStamp(const std::string& base_path);
std::string ResolveConfigFile(const char* env_override_var, const std::string& filename);
std::vector<uint8_t> ParseHexBytes(const std::string& hex_str);

} // namespace hvr
