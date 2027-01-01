#pragma once

#include "../../include/hvr_driver_abi.h"
#include "../core/hvr_math.h"

#include <array>
#include <cstdint>
#include <mutex>
#include <string>

namespace hvr {

// =============================================================================
// Kannala-Brandt (KB4) Equidistant Fisheye Camera Model (Native 640x480)
//   theta_d(theta) = theta * (1 + k1*theta^2 + k2*theta^4 + k3*theta^6 + k4*theta^8)
//   u = cx + fx * (x / r_xy) * theta_d
//   v = cy - fy * (y / r_xy) * theta_d   (OpenXR camera frame: +X right, +Y up, -Z forward)
// =============================================================================
struct Kb4CameraModel {
    float fx = 235.6933f;
    float fy = 235.7249f;
    float cx = 319.5595f;
    float cy = 246.0510f;
    float k[4] = {0.246199f, -0.198493f, 0.075743f, -0.012601f};
    bool use_kb4 = true;

    // Verify distortion curve is strictly monotonic over physical FOV [0, 1.35 rad] (~77 deg)
    bool IsMonotonic(float max_theta_rad = 1.35f) const;

    // Project 3D point in OpenXR camera frame (+X right, +Y up, -Z forward) to pixel (u, v)
    // res_scale = 1.0f for native 640x480, 0.5f for 320x240
    bool Project(const HvrVec3& pt_cam_xr, float& out_u, float& out_v, float res_scale = 1.0f) const;

    // Project AND compute analytical 2x3 Jacobian d(u,v) / d(px, py, pz) for Gauss-Newton PnP
    bool ProjectWithJacobian(
        const HvrVec3& pt_cam_xr,
        float& out_u,
        float& out_v,
        float out_du_dp[3],
        float out_dv_dp[3],
        float res_scale = 1.0f) const;

    // Unproject pixel (u, v) via exact Newton-Raphson KB4 inversion -> unit ray in OpenXR camera frame
    HvrVec3 UnprojectUnitRay(float u, float v, float res_scale = 1.0f) const;

    // Unproject pixel (u, v) to z = -1 projective plane (x/(-z), y/(-z), -1) for Stereo-VIO
    HvrVec3 UnprojectPlaneRay(float u, float v, float res_scale = 1.0f) const;
};

// Factory linear IMU compensation (bias, scale, cross-axis misalignment)
struct ImuFactoryCompensator {
    bool enabled = false;
    float gyro_bias[3]{0.0f, 0.0f, 0.0f};
    float gyro_scale[3]{1.0f, 1.0f, 1.0f};
    float gyro_misalign[3]{0.0f, 0.0f, 0.0f}; // [xy, xz, yz]
    float accel_bias[3]{0.0f, 0.0f, 0.0f};
    float accel_scale[3]{1.0f, 1.0f, 1.0f};
    float accel_misalign[3]{0.0f, 0.0f, 0.0f};

    void ApplyGyro(float g[3]) const;
    void ApplyAccel(float a[3]) const;
};

// Unified Par-CG012 Stereo Rig + IMU Hardware Calibration
struct StereoRigCalibration {
    Kb4CameraModel cam[2]{}; // 0 = Left (Cam0), 1 = Right (Cam1)
    float baseline_meters = 0.12436f;
    float stereo_toe_out_deg = 21.5f;
    float hmd_delay_cam_to_imu_sec = -0.029865f;
    float ctrl_delay_cam_to_imu_sec = -0.032000f;

    ImuFactoryCompensator hmd_imu{};
    ImuFactoryCompensator ctrl_imu[2]{};

    std::string source = "default_kb4"; // "default_kb4", "json_file", "onboard_flash"
    std::string flash_hash_hex;

    static StereoRigCalibration MakeParCg012Default();
    bool LoadFromJsonFile(const std::string& json_path);

    // Par-CG012 Onboard Calibration Flash Protocol (HID Cmd 0x2A hash query)
    // target: 0 = HMD/Camera (0x81), 1 = Left Controller (0x83), 2 = Right Controller (0x82)
    static void BuildFlashHashQueryReport(uint8_t target, uint8_t out_64[64]);
    static bool ParseFlashHashResponse(
        const uint8_t* data, size_t len, uint8_t& out_target, std::string& out_hex_hash);
};

// =============================================================================
// High-Rate Timestamped Pose Ring Buffer (256 slots @ 1000Hz = 256ms history)
// Enables exact -29.865ms / -32ms Camera-to-IMU hardware delay alignment via SLERP/LERP!
// =============================================================================
class PoseRingBuffer {
public:
    static constexpr size_t kCapacity = 256;

    void Reset();
    void Push(int64_t timestamp_ns, const HvrPose& pose);

    // Interpolate pose at exact historical timestamp (clamps gracefully to oldest/newest if outside window)
    bool SampleAt(int64_t target_ts_ns, HvrPose& out_pose) const;

private:
    struct Entry {
        int64_t ts_ns = 0;
        HvrPose pose = PoseIdentity();
    };

    mutable std::mutex mutex_;
    std::array<Entry, kCapacity> ring_{};
    size_t head_ = 0;
    size_t count_ = 0;
};

} // namespace hvr
