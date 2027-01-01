#pragma once

#include "../../include/hvr_driver_abi.h"

#include <algorithm>
#include <cmath>
#include <cstdint>

namespace hvr {

constexpr float kPi = 3.14159265358979323846f;
constexpr float kDegToRad = kPi / 180.0f;
constexpr float kRadToDeg = 180.0f / kPi;

inline HvrVec3 Vec3Add(const HvrVec3& a, const HvrVec3& b) {
    return {a.x + b.x, a.y + b.y, a.z + b.z};
}

inline HvrVec3 Vec3Sub(const HvrVec3& a, const HvrVec3& b) {
    return {a.x - b.x, a.y - b.y, a.z - b.z};
}

inline HvrVec3 Vec3Scale(const HvrVec3& a, float s) {
    return {a.x * s, a.y * s, a.z * s};
}

inline float Vec3Length(const HvrVec3& v) {
    return std::sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
}

inline HvrQuat QuatIdentity() {
    return {0.0f, 0.0f, 0.0f, 1.0f};
}

inline HvrQuat QuatNormalize(const HvrQuat& q) {
    float n = std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
    if (n < 1e-8f) {
        return QuatIdentity();
    }
    float inv = 1.0f / n;
    return {q.x * inv, q.y * inv, q.z * inv, q.w * inv};
}

inline HvrQuat QuatConjugate(const HvrQuat& q) {
    return {-q.x, -q.y, -q.z, q.w};
}

inline HvrQuat QuatMultiply(const HvrQuat& a, const HvrQuat& b) {
    return {
        a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z
    };
}

inline HvrVec3 QuatRotateVec3(const HvrQuat& q, const HvrVec3& v) {
    HvrVec3 u{q.x, q.y, q.z};
    float s = q.w;
    float dot_uv = u.x * v.x + u.y * v.y + u.z * v.z;
    float dot_uu = u.x * u.x + u.y * u.y + u.z * u.z;
    HvrVec3 cross_uv{
        u.y * v.z - u.z * v.y,
        u.z * v.x - u.x * v.z,
        u.x * v.y - u.y * v.x
    };
    return {
        2.0f * dot_uv * u.x + (s * s - dot_uu) * v.x + 2.0f * s * cross_uv.x,
        2.0f * dot_uv * u.y + (s * s - dot_uu) * v.y + 2.0f * s * cross_uv.y,
        2.0f * dot_uv * u.z + (s * s - dot_uu) * v.z + 2.0f * s * cross_uv.z
    };
}

// OpenXR right-handed YXZ Euler (yaw around +Y, pitch around +X, roll around +Z)
inline HvrQuat QuatFromEulerRad(float yaw_y, float pitch_x, float roll_z) {
    float cy = std::cos(yaw_y * 0.5f), sy = std::sin(yaw_y * 0.5f);
    float cp = std::cos(pitch_x * 0.5f), sp = std::sin(pitch_x * 0.5f);
    float cr = std::cos(roll_z * 0.5f), sr = std::sin(roll_z * 0.5f);

    HvrQuat qy{0.0f, sy, 0.0f, cy};
    HvrQuat qx{sp, 0.0f, 0.0f, cp};
    HvrQuat qz{0.0f, 0.0f, sr, cr};
    return QuatNormalize(QuatMultiply(QuatMultiply(qy, qx), qz));
}

inline HvrQuat QuatFromAxisAngle(const HvrVec3& axis, float angle_rad) {
    float len = Vec3Length(axis);
    if (len < 1e-8f || std::fabs(angle_rad) < 1e-8f) {
        return QuatIdentity();
    }
    float half = angle_rad * 0.5f;
    float s = std::sin(half) / len;
    return QuatNormalize({axis.x * s, axis.y * s, axis.z * s, std::cos(half)});
}

inline float QuatExtractYawRad(const HvrQuat& q) {
    // Forward vector is (0, 0, -1) in OpenXR
    HvrVec3 fwd = QuatRotateVec3(q, {0.0f, 0.0f, -1.0f});
    return std::atan2(-fwd.x, -fwd.z);
}

inline HvrPose PoseIdentity() {
    HvrPose p{};
    p.orientation = QuatIdentity();
    p.position = {0.0f, 0.0f, 0.0f};
    p.angular_velocity = {0.0f, 0.0f, 0.0f};
    p.linear_velocity = {0.0f, 0.0f, 0.0f};
    p.timestamp_ns = 0;
    p.valid_flags = HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID;
    return p;
}

// Compose two poses: A * B (apply B in A's frame)
inline HvrPose PoseMultiply(const HvrPose& a, const HvrPose& b) {
    HvrPose out = a;
    out.orientation = QuatNormalize(QuatMultiply(a.orientation, b.orientation));
    out.position = Vec3Add(a.position, QuatRotateVec3(a.orientation, b.position));
    return out;
}

inline HvrPose PoseInverse(const HvrPose& p) {
    HvrPose inv = p;
    inv.orientation = QuatConjugate(QuatNormalize(p.orientation));
    HvrVec3 neg{-p.position.x, -p.position.y, -p.position.z};
    inv.position = QuatRotateVec3(inv.orientation, neg);
    return inv;
}

// Photon-time pose extrapolation (clamped to +/- 50ms for safety)
inline HvrPose PredictPose(const HvrPose& base_pose, int64_t target_time_ns) {
    HvrPose out = base_pose;
    if (base_pose.timestamp_ns <= 0 || target_time_ns <= 0) {
        return out;
    }
    double dt_sec = static_cast<double>(target_time_ns - base_pose.timestamp_ns) * 1e-9;
    dt_sec = std::clamp(dt_sec, -0.05, 0.05);
    float dt = static_cast<float>(dt_sec);

    if ((base_pose.valid_flags & HVR_POSE_ANG_VEL_VALID) != 0) {
        float omega = Vec3Length(base_pose.angular_velocity);
        if (omega > 1e-5f) {
            HvrQuat dq = QuatFromAxisAngle(base_pose.angular_velocity, omega * dt);
            out.orientation = QuatNormalize(QuatMultiply(base_pose.orientation, dq));
        }
    }
    if ((base_pose.valid_flags & HVR_POSE_LIN_VEL_VALID) != 0) {
        out.position = Vec3Add(base_pose.position, Vec3Scale(base_pose.linear_velocity, dt));
    }
    out.timestamp_ns = target_time_ns;
    return out;
}

// =============================================================================
// Madgwick 6-Axis IMU AHRS Sensor Fusion (OpenXR Right-Handed: +Y Up, -Z Forward)
// - Gravity reference in stationary level frame is (0, +g, 0) in sensor frame
//   (when level, accelerometer measures +9.81 m/s^2 reaction force along +Y).
// - Includes automatic stationary gyro bias online estimation to eliminate yaw drift.
// =============================================================================
class MadgwickAhrs {
public:
    explicit MadgwickAhrs(float beta = 0.045f)
        : beta_(beta), q_(QuatIdentity()) {}

    void Reset() {
        q_ = QuatIdentity();
        gyro_bias_ = {0.0f, 0.0f, 0.0f};
        bias_samples_ = 0;
        bias_accum_ = {0.0f, 0.0f, 0.0f};
        initialized_ = false;
        mag_ref_initialized_ = false;
        mag_ref_yaw_rad_ = 0.0f;
        mag_yaw_locked_ = false;
        mag_yaw_bias_rad_s_ = 0.0f;
    }

    void ResetMagReference() {
        mag_ref_initialized_ = false;
        mag_yaw_locked_ = false;
        mag_yaw_bias_rad_s_ = 0.0f;
    }

    bool IsMagYawLocked() const { return mag_yaw_locked_; }

    void SetBeta(float beta) {
        beta_ = std::clamp(beta, 0.005f, 0.5f);
    }

    void SetAutoBiasEnabled(bool enabled) {
        auto_bias_enabled_ = enabled;
    }

    HvrQuat GetOrientation() const { return q_; }
    HvrVec3 GetGyroBias() const { return gyro_bias_; }

    void UpdateImu(float gx, float gy, float gz, float ax, float ay, float az, float dt) {
        if (dt <= 1e-6f || dt > 0.2f) {
            dt = 0.001f;
        }

        // Online stationary gyro bias calibration (when |gyro| < 0.04 rad/s and |accel| ~ 1g)
        float a_norm = std::sqrt(ax * ax + ay * ay + az * az);
        float g_norm = std::sqrt(gx * gx + gy * gy + gz * gz);
        if (auto_bias_enabled_ && a_norm > 8.5f && a_norm < 11.2f && g_norm < 0.06f) {
            constexpr float alpha = 0.002f;
            if (bias_samples_ < 250) {
                bias_accum_.x += gx;
                bias_accum_.y += gy;
                bias_accum_.z += gz;
                bias_samples_++;
                float inv = 1.0f / static_cast<float>(bias_samples_);
                gyro_bias_ = {bias_accum_.x * inv, bias_accum_.y * inv, bias_accum_.z * inv};
            } else {
                gyro_bias_.x = (1.0f - alpha) * gyro_bias_.x + alpha * gx;
                gyro_bias_.y = (1.0f - alpha) * gyro_bias_.y + alpha * gy;
                gyro_bias_.z = (1.0f - alpha) * gyro_bias_.z + alpha * gz;
            }
        }

        gx -= gyro_bias_.x;
        gy -= gyro_bias_.y;
        gz -= gyro_bias_.z;

        // Smooth stationary deadzone suppresses sub-degree sensor noise when holding head still
        float g_corr_norm = std::sqrt(gx * gx + gy * gy + gz * gz);
        if (g_corr_norm < 0.008f) {
            gx = gy = gz = 0.0f;
        } else if (g_corr_norm < 0.016f) {
            float s = (g_corr_norm - 0.008f) / 0.008f;
            gx *= s;
            gy *= s;
            gz *= s;
        }

        // Fast initial tilt alignment from first valid gravity sample
        if (!initialized_ && a_norm > 5.0f) {
            float anx = ax / a_norm;
            float any = ay / a_norm;
            float anz = az / a_norm;
            // Level frame expects gravity reaction along +Y (0, 1, 0):
            // g_body = qz(-roll) * qx(-pitch) * (0,1,0) = (sin(roll)*cos(pitch), cos(roll)*cos(pitch), -sin(pitch))
            float pitch = std::atan2(-anz, std::sqrt(anx * anx + any * any));
            float roll = std::atan2(anx, any);
            q_ = QuatFromEulerRad(0.0f, pitch, roll);
            initialized_ = true;
        }

        // Quaternion rate of change from gyroscope (world-from-body q: qDot = 0.5 * q * [0, g])
        float qw = q_.w, qx = q_.x, qy = q_.y, qz = q_.z;
        float qDotw = 0.5f * (-qx * gx - qy * gy - qz * gz);
        float qDotx = 0.5f * ( qw * gx + qy * gz - qz * gy);
        float qDoty = 0.5f * ( qw * gy - qx * gz + qz * gx);
        float qDotz = 0.5f * ( qw * gz + qx * gy - qy * gx);

        // Gradient descent corrective step aligning rotated sensor accel with world +Y (0, 1, 0)
        if (a_norm > 1e-3f) {
            float inv_a = 1.0f / a_norm;
            float axn = ax * inv_a;
            float ayn = ay * inv_a;
            float azn = az * inv_a;

            // Predicted +Y vector in body frame = q^* * (0, 1, 0) * q
            // vx = 2*(qx*qy + qw*qz)
            // vy = qw*qw - qx*qx + qy*qy - qz*qz = 1 - 2*(qx*qx + qz*qz)
            // vz = 2*(qy*qz - qw*qx)
            float f1 = 2.0f * (qx * qy + qw * qz) - axn;
            float f2 = (1.0f - 2.0f * (qx * qx + qz * qz)) - ayn;
            float f3 = 2.0f * (qy * qz - qw * qx) - azn;

            // J^T * f
            float sw =  2.0f * qz * f1 - 2.0f * qx * f3;
            float sx =  2.0f * qy * f1 - 4.0f * qx * f2 - 2.0f * qw * f3;
            float sy =  2.0f * qx * f1 + 2.0f * qz * f3;
            float sz =  2.0f * qw * f1 - 4.0f * qz * f2 + 2.0f * qy * f3;

            float s_norm = std::sqrt(sw * sw + sx * sx + sy * sy + sz * sz);
            if (s_norm > 1e-6f) {
                float inv_s = beta_ / s_norm;
                qDotw -= sw * inv_s;
                qDotx -= sx * inv_s;
                qDoty -= sy * inv_s;
                qDotz -= sz * inv_s;
            }
        }

        q_.w += qDotw * dt;
        q_.x += qDotx * dt;
        q_.y += qDoty * dt;
        q_.z += qDotz * dt;
        q_ = QuatNormalize(q_);
    }

    // 9-Axis MARG Update (CV10 166g Bare-Glasses Magnetometer Yaw Lock):
    // Decoupled horizontal compass projection keeps pitch/roll 100% immune to magnetic dip errors
    // while eliminating long-term gyro yaw drift when mag_accuracy >= 2 and field norm is in [15, 95] uT.
    void UpdateMarg(
        float gx, float gy, float gz,
        float ax, float ay, float az,
        float mx, float my, float mz,
        uint8_t mag_accuracy,
        float dt) {
        UpdateImu(gx, gy, gz, ax, ay, az, dt);
        if (mag_accuracy < 2) {
            mag_yaw_locked_ = false;
            return;
        }
        float m_norm = std::sqrt(mx * mx + my * my + mz * mz);
        if (!std::isfinite(m_norm) || m_norm < 15.0f || m_norm > 95.0f) {
            mag_yaw_locked_ = false;
            return;
        }
        HvrVec3 m_world = QuatRotateVec3(q_, {mx, my, mz});
        float horiz_norm = std::sqrt(m_world.x * m_world.x + m_world.z * m_world.z);
        if (horiz_norm < 8.0f) {
            mag_yaw_locked_ = false;
            return;
        }
        float mag_yaw = std::atan2(-m_world.x, -m_world.z);
        if (!mag_ref_initialized_) {
            mag_ref_yaw_rad_ = mag_yaw;
            mag_ref_initialized_ = true;
            mag_yaw_locked_ = true;
            return;
        }
        float dyaw = mag_yaw - mag_ref_yaw_rad_;
        while (dyaw > kPi) dyaw -= 2.0f * kPi;
        while (dyaw < -kPi) dyaw += 2.0f * kPi;
        // Reject localized metallic/speaker magnetic distortions (>35 deg sudden anomaly)
        if (std::fabs(dyaw) > 35.0f * kDegToRad) {
            mag_yaw_locked_ = false;
            return;
        }
        // Critically damped Mahony-style PI compass lock eliminates steady-state yaw lag under gyro drift
        const float kp = (mag_accuracy >= 3) ? 0.90f : 0.45f;
        const float ki = (mag_accuracy >= 3) ? 0.30f : 0.12f;
        mag_yaw_bias_rad_s_ = std::clamp(mag_yaw_bias_rad_s_ + ki * dyaw * dt, -0.14f, 0.14f);
        float corr = std::clamp((kp * dyaw + mag_yaw_bias_rad_s_) * dt, -0.05f, 0.05f);
        q_ = QuatNormalize(QuatMultiply(QuatFromEulerRad(-corr, 0.0f, 0.0f), q_));
        mag_yaw_locked_ = true;
    }

private:
    float beta_ = 0.045f;
    bool auto_bias_enabled_ = true;
    bool initialized_ = false;
    bool mag_ref_initialized_ = false;
    bool mag_yaw_locked_ = false;
    float mag_ref_yaw_rad_ = 0.0f;
    float mag_yaw_bias_rad_s_ = 0.0f;
    HvrQuat q_;
    HvrVec3 gyro_bias_{0.0f, 0.0f, 0.0f};
    HvrVec3 bias_accum_{0.0f, 0.0f, 0.0f};
    int bias_samples_ = 0;
};

// Anatomical 3DoF neck-pivot ergonomic translation (matches com.hvrglass.input HvrThreeDofKinematics)
inline HvrVec3 ComputeNeckPivotOffset(const HvrQuat& head_orientation) {
    const HvrVec3 eye_from_neck{0.0f, 0.080f, -0.075f};
    HvrVec3 rotated = QuatRotateVec3(head_orientation, eye_from_neck);
    return Vec3Sub(rotated, eye_from_neck);
}

} // namespace hvr
