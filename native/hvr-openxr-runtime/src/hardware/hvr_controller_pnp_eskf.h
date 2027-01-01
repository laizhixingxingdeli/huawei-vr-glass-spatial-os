#pragma once

#include "../../include/hvr_driver_abi.h"
#include "../core/hvr_math.h"
#include "hvr_factory_calibration.h"

#include <cstdint>
#include <vector>

namespace hvr {

struct IrBlobObs2D {
    float u = 0.0f;
    float v = 0.0f;
    float mass = 0.0f;
    uint8_t peak = 0;
    int pixel_count = 0;
};

struct ControllerPnpResult {
    bool valid = false;
    bool orientation_valid = false; // True when >=5 LEDs achieve tight 2D KB4 reprojection RMS
    bool is_stereo = false;
    HvrVec3 pos_head{0.0f, 0.0f, 0.0f};
    HvrQuat rot_head = QuatIdentity();
    uint32_t matched_unique_leds = 0;
    uint32_t total_obs_2d = 0;
    float reproj_rms_px = 99.0f;
};

// Direct Dual-Camera + Monocular 16-LED Rigid-Body 6DoF SE(3) PnP Solver
// Minimizes exact 2D KB4 fisheye reprojection error across Left & Right cameras simultaneously
// via Huber-IRLS Levenberg-Marquardt with soft gravity-tilt prior and multi-yaw bootstrap.
ControllerPnpResult SolveController6DoFPnP(
    uint8_t hand_index,
    const StereoRigCalibration& rig,
    const HvrVec3& init_pos_head,
    const HvrQuat& prior_rot_head,
    const HvrQuat& raw_head_rot_world,
    const std::vector<IrBlobObs2D>& blobs_l,
    const std::vector<IrBlobObs2D>& blobs_r,
    bool allow_yaw_bootstrap,
    std::vector<uint8_t>* mark_used_l = nullptr,
    std::vector<uint8_t>* mark_used_r = nullptr);

// =============================================================================
// 12-State Error-State Kalman Filter (ESKF) for Par-CG012 6DoF Controllers
// - 100Hz/250Hz IMU propagation: orientation + gyro bias + world-frame accel/vel/pos
// - 30Hz time-aligned optical PnP update: locks 3D position + absolute yaw + online bg/ba
// - Fast 0.12s variance-based stationary bias lock for zero drift even when occluded
// =============================================================================
class ControllerEskf {
public:
    void Reset();

    // Propagate state at 100Hz/250Hz controller IMU rate
    void PredictImu(
        const HvrVec3& gyro_oxr,
        const HvrVec3& accel_oxr,
        float dt,
        int64_t host_ts_ns,
        float head_yaw_rad);

    // Fuse 30Hz time-aligned 6DoF optical PnP measurement (world frame)
    void UpdateOptical6DoF(
        const HvrVec3& meas_pos_world,
        const HvrQuat& meas_rot_world,
        bool orientation_valid,
        bool is_stereo,
        uint32_t matched_leds,
        float reproj_rms_px,
        int64_t frame_ts_ns);

    // Re-align controller heading on Recenter (when not optically yaw-locked or forced)
    void AlignYawToHead(float head_yaw_rad, bool force_all);

    void SetFallbackSeedPosition(const HvrVec3& pos_world);

    bool HasOpticalLock(int64_t now_ns) const;
    bool IsOpticalYawLocked() const { return optical_yaw_locked_; }
    float ComputeOpticalBlend(int64_t now_ns) const;

    HvrQuat Orientation() const { return q_world_; }
    HvrVec3 Position() const { return pos_world_; }
    HvrVec3 Velocity() const { return vel_world_; }
    HvrVec3 AngularVelocityLocal() const { return omega_local_; }
    HvrVec3 GyroBias() const { return gyro_bias_; }
    uint32_t LastMatchedLeds() const { return last_matched_leds_; }
    float LastReprojRmsPx() const { return last_reproj_rms_px_; }
    int64_t LastOpticalNs() const { return last_optical_ns_; }
    int64_t LastImuNs() const { return last_imu_ns_; }
    uint64_t ImuPackets() const { return imu_packets_; }

private:
    struct AxisKf3 {
        // State [pos, vel, accel_bias] with symmetric 3x3 covariance
        float x[3]{0.0f, 0.0f, 0.0f};
        float P[3][3]{};

        void Reset(float init_pos);
        void Predict(float accel_world, float dt, bool integrate_accel);
        void UpdatePos(float z_pos, float r_var);
    };

    struct OriAxisKf2 {
        // Error state [dtheta, dbg] with 2x2 covariance
        float P00 = 0.25f;
        float P01 = 0.0f;
        float P11 = 0.0025f;

        void Reset();
        void Predict(float dt, float q_gyro, float q_bg);
        void UpdateAngle(float innov_rad, float r_var, float& out_dtheta, float& out_dbg);
    };

    MadgwickAhrs tilt_ahrs_{0.055f};
    HvrQuat q_world_ = QuatIdentity();
    HvrVec3 pos_world_{0.0f, 0.0f, 0.0f};
    HvrVec3 vel_world_{0.0f, 0.0f, 0.0f};
    HvrVec3 omega_local_{0.0f, 0.0f, 0.0f};
    HvrVec3 gyro_bias_{0.0f, 0.0f, 0.0f};

    // Fast variance-based stationary bias lock
    bool has_prev_imu_ = false;
    HvrVec3 prev_raw_gyro_{0.0f, 0.0f, 0.0f};
    HvrVec3 prev_raw_accel_{0.0f, 0.0f, 0.0f};
    int still_streak_ = 0;
    int stationary_bias_samples_ = 0;
    HvrVec3 stationary_bias_accum_{0.0f, 0.0f, 0.0f};

    bool yaw_initialized_ = false;
    bool optical_initialized_ = false;
    bool optical_yaw_locked_ = false;
    float optical_blend_ = 0.0f;
    uint32_t last_matched_leds_ = 0;
    float last_reproj_rms_px_ = 0.0f;
    int64_t last_optical_ns_ = 0;
    int64_t last_imu_ns_ = 0;
    uint64_t imu_packets_ = 0;

    AxisKf3 pos_kf_[3]{};
    OriAxisKf2 ori_kf_[3]{};
};

} // namespace hvr
