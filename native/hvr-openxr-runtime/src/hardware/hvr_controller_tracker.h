#pragma once

#include "../../include/hvr_driver_abi.h"
#include "../core/hvr_math.h"
#include "hvr_stereo_vio.h"

#include <array>
#include <cstdint>
#include <mutex>
#include <vector>

namespace hvr {

struct RawParCg012ControllerHand {
    bool connected = false;
    bool imu_valid = false;
    uint8_t buttons_raw = 0;
    uint32_t buttons_mask = 0;
    uint8_t battery_percent = 0;
    uint8_t timestamp_multiplier = 0;
    uint32_t hw_timestamp_ticks = 0;
    double hw_timestamp_sec = 0.0;
    float accel_oxr[3]{0.0f, 0.0f, 0.0f};
    float gyro_oxr[3]{0.0f, 0.0f, 0.0f};
    float trigger = 0.0f;
    float grip = 0.0f;
    int16_t joy_raw_x = 0;
    int16_t joy_raw_y = 0;
};

struct RawParCg012ControllerPacket {
    bool valid = false;
    RawParCg012ControllerHand hand[2]{};
};

struct ControllerTelemetryStats {
    bool connected[2]{false, false};
    bool imu_active[2]{false, false};
    bool optical_6dof_active[2]{false, false};
    uint8_t battery_percent[2]{0, 0};
    uint32_t matched_ir_leds[2]{0, 0};
    uint32_t ir_blobs_left_cam = 0;
    uint32_t ir_blobs_right_cam = 0;
    uint8_t ir_max_luma_left_cam = 0;
    uint8_t ir_max_luma_right_cam = 0;
    uint64_t imu_packets[2]{0, 0};
    uint64_t ir_frames_processed = 0;
    uint64_t haptics_sent[2]{0, 0};
};

// =============================================================================
// 100% Self-Owned C++20 HUAWEI Par-CG012 Dual 6DoF Controller Tracker
// - 250Hz native HID IMU + button/trigger/grip/joystick decoder (12D1:3A09 MI_02)
// - Factory IMU-to-OpenXR extrinsics + Madgwick AHRS with swing-accel gating
// - 30Hz dual-camera 640x480 IR LED constellation stereo/monocular 6DoF solver
//   with ICP LED centroid refinement, optical yaw drift cancellation & 1-Euro filter
// - Seamless 3DoF anatomical elbow-model fallback when outside camera FOV
// - Native 64-byte HID output report hardware haptics (command 0x26)
// =============================================================================
class HvrControllerTracker {
public:
    HvrControllerTracker();

    void Configure(const StereoVioCalibration& calib);
    void Reset();

    // Decode 128-byte Par-CG012 HID input report (pure function, directly unit-testable)
    static bool DecodeParCg012Report(const uint8_t* data, size_t len, RawParCg012ControllerPacket& out);

    // Encode 64-byte Par-CG012 HID output report for hardware haptic vibration (hand: 0=L, 1=R, 2=Both)
    static bool BuildHapticOutputReport(uint8_t hand_index, float amplitude, float duration_sec, uint8_t out_64[64]);

    // Encode 64-byte Par-CG012 HID output report for controller live connection status query (Cmd 0x28)
    static void BuildStatusQueryReport(uint8_t out_64[64]);

    // Feed 1000Hz Par-CG012 HID input report (contains 250Hz Left/Right controller telemetry)
    bool ProcessHidReport(const uint8_t* data, size_t len, int64_t host_ts_ns, const HvrPose& raw_head_pose);

    // Feed 30Hz dark IR stereo frame (1280x480 Gray8: Left 640x480 | Right 640x480)
    uint32_t ProcessIrStereoFrame(
        const uint8_t* raw_frame_1280x480,
        uint32_t width,
        uint32_t height,
        uint32_t stride_bytes,
        int64_t host_ts_ns,
        const HvrPose& raw_head_pose);

    // Align controller AHRS yaw to current head heading (used on Recenter when not optically locked)
    void AlignYawToHead(const HvrQuat& raw_head_orientation, bool force_all = false);

    // Retrieve controller state in un-recentered world frame (caller applies recenter + prediction)
    bool GetControllerState(
        uint8_t hand_index,
        int64_t now_ns,
        const HvrPose& raw_head_pose,
        HvrControllerState& out_state) const;

    // Enable/disable hardware haptic motor output (default disabled unless explicitly enabled)
    void SetHapticsEnabled(bool enabled) { haptics_enabled_ = enabled; }
    bool IsHapticsEnabled() const { return haptics_enabled_; }

    // Queue a hardware haptic vibration (drained by HID worker thread)
    void QueueHaptic(uint8_t hand_index, float amplitude, float duration_sec);

    // Pop next ready 64-byte HID output report (returns true if a report should be written to HID)
    bool PopPendingHapticReport(int64_t now_ns, uint8_t out_64[64]);

    bool HasAnyConnected() const;
    ControllerTelemetryStats GetStats(int64_t now_ns = 0) const;

    // Expose factory LED constellation in OpenXR controller grip frame (for tests/diagnostics)
    static void GetLedModelOxr(uint8_t hand_index, int led_idx, HvrVec3& out_pos, HvrVec3& out_normal);

private:
    struct IrBlob2D {
        float u = 0.0f;
        float v = 0.0f;
        float mass = 0.0f;
        uint8_t peak = 0;
        int pixel_count = 0;
    };

    struct HandState {
        bool connected = false;
        bool confirmed_asleep = false;
        int64_t last_packet_ns = 0;
        int64_t last_rf_change_ns = 0;
        int64_t last_imu_ns = 0;
        uint8_t last_raw_slice[36]{};
        bool has_raw_slice = false;
        uint32_t rf_change_count = 0;
        double last_hw_ts_sec = 0.0;
        uint32_t last_hw_ticks = 0;
        bool has_hw_ticks = false;

        uint8_t battery_percent = 0;
        uint32_t buttons_mask = 0;
        float trigger = 0.0f;
        float grip = 0.0f;
        float thumbstick_x = 0.0f;
        float thumbstick_y = 0.0f;

        // Adaptive joystick calibration
        bool joy_center_ready = false;
        int joy_center_samples = 0;
        double joy_center_accum_x = 0.0;
        double joy_center_accum_y = 0.0;
        float joy_center_x = 0.0f;
        float joy_center_y = 0.0f;
        float joy_max_x = 10000.0f;
        float joy_min_x = -10000.0f;
        float joy_max_y = 10000.0f;
        float joy_min_y = -10000.0f;

        // 100Hz/250Hz IMU AHRS orientation + fast variance-based gyro bias calibration + yaw offset
        MadgwickAhrs ahrs{0.055f};
        bool has_prev_imu_sample = false;
        HvrVec3 prev_raw_gyro_oxr{0.0f, 0.0f, 0.0f};
        HvrVec3 prev_raw_accel_oxr{0.0f, 0.0f, 0.0f};
        int still_streak = 0;
        int gyro_bias_samples = 0;
        HvrVec3 gyro_bias_accum{0.0f, 0.0f, 0.0f};
        HvrVec3 gyro_bias_oxr{0.0f, 0.0f, 0.0f};
        bool yaw_initialized = false;
        float yaw_offset_rad = 0.0f;
        HvrQuat world_orientation = QuatIdentity();
        HvrVec3 angular_velocity_local{0.0f, 0.0f, 0.0f};

        // 30Hz optical 6DoF state + 1-Euro smoothing
        bool has_optical_pos = false;
        int64_t last_optical_ns = 0;
        uint32_t last_matched_leds = 0;
        HvrVec3 optical_pos_world{0.0f, 0.0f, 0.0f};
        HvrVec3 smooth_pos_world{0.0f, 0.0f, 0.0f};
        HvrVec3 smooth_vel_world{0.0f, 0.0f, 0.0f};
        HvrVec3 filtered_dpos{0.0f, 0.0f, 0.0f};
        float optical_blend = 0.0f; // 1 = pure optical 6DoF, 0 = 3DoF elbow model

        uint64_t imu_packets = 0;
    };

    struct PendingHaptic {
        bool pending = false;
        float amplitude = 0.0f;
        float duration_sec = 0.0f;
        int64_t last_sent_ns = 0;
    };

    void UpdateJoystick(HandState& hs, int16_t raw_x, int16_t raw_y);
    static HvrVec3 ComputeElbowFallbackWorldPos(
        uint8_t hand_index, const HvrPose& head_pose, const HvrQuat& ctrl_world_rot);

    void ExtractIrBlobs640x480(
        const uint8_t* img_row0, uint32_t stride_bytes, uint32_t height,
        std::vector<IrBlob2D>& out_blobs, uint8_t& out_max_luma) const;

    HvrVec3 UnprojectCam640(float u, float v) const;
    bool ProjectCam640(const HvrVec3& pt_cam_xr, float& out_u, float& out_v) const;

    mutable std::mutex mutex_;
    StereoVioCalibration calib_{};
    bool haptics_enabled_ = false;
    HandState hands_[2]{};
    PendingHaptic haptics_[2]{};

    uint32_t last_ir_blobs_l_ = 0;
    uint32_t last_ir_blobs_r_ = 0;
    uint8_t last_ir_max_l_ = 0;
    uint8_t last_ir_max_r_ = 0;
    uint64_t ir_frames_processed_ = 0;
    uint64_t haptics_sent_[2]{0, 0};

    // Preallocated scratch buffers for zero-churn 30Hz IR blob extraction
    mutable std::vector<uint8_t> visited_mask_;
    mutable std::vector<int> bfs_queue_;
    mutable std::vector<IrBlob2D> blobs_l_;
    mutable std::vector<IrBlob2D> blobs_r_;
};

} // namespace hvr
