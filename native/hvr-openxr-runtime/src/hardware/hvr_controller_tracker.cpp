#include "hvr_controller_tracker.h"
#include "../core/hvr_logger.h"

#include <immintrin.h>

#include <algorithm>
#include <cmath>
#include <cstring>

namespace hvr {

namespace {

// Verified Par-CG012 controller IMU scales (from HUAWEI VR6DOF OVIMU calibration):
//   Accel: +/-16g  -> 9.80665 / 2048.0 = 0.004788403864949942 m/s^2 per LSB
//   Gyro : +/-4000 deg/s -> (4000 * pi / 180) / 32768 = 0.0021305279806256294 rad/s per LSB
constexpr float kCtrlAccelScale = 0.004788403864949942f;
constexpr float kCtrlGyroScale  = 0.0021305279806256294f;

// Factory IMU -> LED Ring quaternions (Handler1 = Left, Handler2 = Right)
constexpr HvrQuat kRingFromImuLeft  = {0.001290412318f, -0.9120455477f, -0.002399960269f, -0.4100798629f};
constexpr HvrQuat kRingFromImuRight = {0.9043901153f, -0.004242637503f, 0.4266808416f, -0.001994676038f};

// LED Ring frame -> OpenXR Controller Grip frame (+90 deg about +Z: x_oxr = -y_ring, y_oxr = +x_ring, z_oxr = +z_ring)
constexpr HvrQuat kOxrFromRing = {0.0f, 0.0f, 0.7071067811865475f, 0.7071067811865475f};

struct LedEntry {
    float px, py, pz;
    float nx, ny, nz;
};

// 16 IR LED 3D positions & unit normals in LED Ring frame for Left Controller (Handler1).
// Right Controller (Handler2) is exact Y-mirror in Ring frame (which becomes X-mirror in OpenXR frame).
constexpr LedEntry kHandler1LedsRing[16] = {
    {-0.034612f, -0.018245f, -0.000401f, -0.868879f, -0.480991f, -0.117033f},
    {-0.024585f, -0.028633f,  0.015125f, -0.589749f, -0.768056f,  0.249570f},
    {-0.022803f, -0.031540f, -0.000649f, -0.622840f, -0.773718f, -0.115893f},
    {-0.013207f, -0.038617f,  0.007300f, -0.548257f, -0.826873f,  0.125283f},
    { 0.021631f, -0.048737f, -0.000469f,  0.077839f, -0.961246f, -0.264476f},
    { 0.023246f, -0.047172f,  0.014704f,  0.031953f, -0.889004f,  0.456740f},
    { 0.045576f, -0.038098f, -0.000198f,  0.645706f, -0.629563f, -0.432105f},
    { 0.057827f, -0.017004f,  0.015530f,  0.780407f, -0.498713f,  0.377162f},
    { 0.057814f,  0.017368f,  0.002092f,  0.891919f,  0.211048f, -0.399925f},
    { 0.053494f,  0.029556f,  0.013788f,  0.823692f,  0.487171f,  0.290164f},
    { 0.043510f,  0.039489f, -0.000932f,  0.598884f,  0.659986f, -0.453603f},
    { 0.024113f,  0.046901f,  0.015077f,  0.042468f,  0.913692f,  0.404183f},
    { 0.013457f,  0.049143f,  0.004270f, -0.108810f,  0.994048f, -0.005336f},
    {-0.014666f,  0.037597f, -0.000056f, -0.557115f,  0.819178f, -0.136082f},
    {-0.020230f,  0.031642f,  0.015255f, -0.529643f,  0.787225f,  0.315839f},
    {-0.033293f,  0.020997f,  0.002232f, -0.829202f,  0.555525f, -0.061779f}
};

inline int16_t ReadI16LE(const uint8_t* p) {
    return static_cast<int16_t>(static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8));
}

inline uint32_t ReadU32BE(const uint8_t* p) {
    return (static_cast<uint32_t>(p[0]) << 24) |
           (static_cast<uint32_t>(p[1]) << 16) |
           (static_cast<uint32_t>(p[2]) << 8) |
           static_cast<uint32_t>(p[3]);
}

inline float Vec3Dot(const HvrVec3& a, const HvrVec3& b) {
    return a.x * b.x + a.y * b.y + a.z * b.z;
}

inline HvrVec3 Vec3Normalize(const HvrVec3& v) {
    float n = Vec3Length(v);
    if (n < 1e-7f) return {0.0f, 0.0f, -1.0f};
    return Vec3Scale(v, 1.0f / n);
}

inline float WrapAngleRad(float a) {
    while (a > kPi) a -= 2.0f * kPi;
    while (a < -kPi) a += 2.0f * kPi;
    return a;
}

inline float OneEuroAlpha(float dt, float cutoff_hz) {
    constexpr float kTwoPi = 6.28318530718f;
    float r = kTwoPi * cutoff_hz * dt;
    return r / (r + 1.0f);
}

inline HvrQuat GetOxrFromImu(uint8_t hand_index) {
    return QuatNormalize(QuatMultiply(
        kOxrFromRing,
        QuatNormalize(hand_index == 0 ? kRingFromImuLeft : kRingFromImuRight)));
}

struct StereoPairCand {
    int idx_l = -1;
    int idx_r = -1;
    float skew = 0.0f;
    HvrVec3 pt_head{0.0f, 0.0f, 0.0f};
};

struct Cluster3D {
    std::vector<HvrVec3> pts;
    HvrVec3 centroid{0.0f, 0.0f, 0.0f};
};

} // namespace

HvrControllerTracker::HvrControllerTracker() {
    visited_mask_.resize(640 * 480, 0);
    bfs_queue_.reserve(512);
    blobs_l_.reserve(64);
    blobs_r_.reserve(64);
    Reset();
}

void HvrControllerTracker::Configure(const StereoVioCalibration& calib) {
    std::lock_guard<std::mutex> lock(mutex_);
    calib_ = calib;
}

void HvrControllerTracker::Reset() {
    std::lock_guard<std::mutex> lock(mutex_);
    for (int h = 0; h < 2; ++h) {
        hands_[h] = HandState{};
        hands_[h].ahrs.Reset();
        hands_[h].ahrs.SetBeta(0.055f);
        hands_[h].ahrs.SetAutoBiasEnabled(false);
        haptics_[h] = PendingHaptic{};
        haptics_sent_[h] = 0;
    }
    last_ir_blobs_l_ = 0;
    last_ir_blobs_r_ = 0;
    ir_frames_processed_ = 0;
}

void HvrControllerTracker::GetLedModelOxr(uint8_t hand_index, int led_idx, HvrVec3& out_pos, HvrVec3& out_normal) {
    int idx = std::clamp(led_idx, 0, 15);
    const LedEntry& e = kHandler1LedsRing[idx];
    float ry = (hand_index == 0) ? e.py : -e.py;
    float rny = (hand_index == 0) ? e.ny : -e.ny;
    // Transform from Ring frame to OpenXR controller grip frame: (-y_ring, +x_ring, +z_ring)
    out_pos = {-ry, e.px, e.pz};
    out_normal = Vec3Normalize({-rny, e.nx, e.nz});
}

bool HvrControllerTracker::DecodeParCg012Report(
    const uint8_t* data, size_t len, RawParCg012ControllerPacket& out) {
    out = RawParCg012ControllerPacket{};
    if (!data || len < 126) {
        return false;
    }
    // Par-CG012 controller telemetry sub-packet header: [44..48] == 80 81 00 49 20
    if (data[48] != 0x20) {
        return false;
    }

    out.valid = true;
    static const size_t kBaseOff[2] = {49u, 85u};
    static const size_t kConnOff[2] = {124u, 125u};

    for (int h = 0; h < 2; ++h) {
        RawParCg012ControllerHand& hd = out.hand[h];
        hd.connected = (data[kConnOff[h]] != 0);
        const uint8_t* base = data + kBaseOff[h];

        uint8_t raw_btn = base[0];
        if (raw_btn == 0xFF) raw_btn = 0;
        hd.buttons_raw = raw_btn;

        uint32_t mask = 0;
        if (raw_btn & 0x20u) mask |= HVR_BTN_PRIMARY;      // Left=X, Right=A
        if (raw_btn & 0x10u) mask |= HVR_BTN_SECONDARY;    // Left=Y, Right=B
        if (raw_btn & 0x02u) mask |= HVR_BTN_MENU;         // Menu / System
        if (raw_btn & 0x08u) mask |= HVR_BTN_THUMB_CLICK;  // Thumbstick press

        hd.hw_timestamp_ticks = ReadU32BE(base + 1);
        hd.timestamp_multiplier = base[23];
        uint32_t mult = (hd.timestamp_multiplier != 0) ? static_cast<uint32_t>(hd.timestamp_multiplier) : 1u;
        hd.hw_timestamp_sec = static_cast<double>(hd.hw_timestamp_ticks) * 1e-6 * static_cast<double>(mult);

        int16_t ax_raw = ReadI16LE(base + 5);
        int16_t ay_raw = ReadI16LE(base + 7);
        int16_t az_raw = ReadI16LE(base + 9);
        int16_t gx_raw = ReadI16LE(base + 11);
        int16_t gy_raw = ReadI16LE(base + 13);
        int16_t gz_raw = ReadI16LE(base + 15);

        HvrVec3 a_imu{
            static_cast<float>(ax_raw) * kCtrlAccelScale,
            static_cast<float>(ay_raw) * kCtrlAccelScale,
            static_cast<float>(az_raw) * kCtrlAccelScale
        };
        HvrVec3 g_imu{
            static_cast<float>(gx_raw) * kCtrlGyroScale,
            static_cast<float>(gy_raw) * kCtrlGyroScale,
            static_cast<float>(gz_raw) * kCtrlGyroScale
        };

        float a_norm = Vec3Length(a_imu);
        hd.imu_valid = (hd.connected && a_norm > 1.0f && a_norm < 160.0f);

        HvrQuat q_oxr_from_imu = GetOxrFromImu(static_cast<uint8_t>(h));
        HvrVec3 a_oxr = QuatRotateVec3(q_oxr_from_imu, a_imu);
        HvrVec3 g_oxr = QuatRotateVec3(q_oxr_from_imu, g_imu);
        hd.accel_oxr[0] = a_oxr.x;
        hd.accel_oxr[1] = a_oxr.y;
        hd.accel_oxr[2] = a_oxr.z;
        hd.gyro_oxr[0] = g_oxr.x;
        hd.gyro_oxr[1] = g_oxr.y;
        hd.gyro_oxr[2] = g_oxr.z;

        hd.battery_percent = std::min<uint8_t>(base[24], 100u);

        int16_t trig_raw = ReadI16LE(base + 25);
        int16_t grip_raw = ReadI16LE(base + 27);
        hd.trigger = std::clamp(static_cast<float>(trig_raw) * 0.25f, 0.0f, 1.0f);
        hd.grip = std::clamp(static_cast<float>(grip_raw) * 0.25f, 0.0f, 1.0f);
        if (hd.trigger > 0.55f) mask |= HVR_BTN_TRIG_CLICK;
        if (hd.grip > 0.55f) mask |= HVR_BTN_GRIP_CLICK;
        hd.buttons_mask = mask;

        hd.joy_raw_x = ReadI16LE(base + 29);
        hd.joy_raw_y = ReadI16LE(base + 31);
    }

    return true;
}

bool HvrControllerTracker::BuildHapticOutputReport(
    uint8_t hand_index, float amplitude, float duration_sec, uint8_t out_64[64]) {
    if (!out_64) return false;
    std::memset(out_64, 0, 64);

    // Verified Par-CG012 64-byte HID Output Report for command 0x26 (Controller Haptic Motor)
    uint8_t target = 0x86; // Both
    if (hand_index == 0) target = 0x83;      // Left
    else if (hand_index == 1) target = 0x82; // Right

    float clamped_amp = std::clamp(amplitude, 0.0f, 1.0f);
    uint8_t intensity = 0;
    uint16_t dur_ms = 0;
    if (clamped_amp > 0.01f && duration_sec > 0.0f) {
        intensity = static_cast<uint8_t>(std::clamp(static_cast<int>(std::lround(clamped_amp * 10.0f)), 1, 10));
        dur_ms = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(duration_sec * 1000.0f)), 10, 5000));
    }

    out_64[0]  = 0x02; // Report ID
    out_64[1]  = target;
    out_64[2]  = 0x80;
    out_64[3]  = 0x00;
    out_64[4]  = 0x0E; // Payload length
    out_64[5]  = 0x26; // Haptic command
    out_64[6]  = 0x01; out_64[7]  = 0x01; out_64[8]  = (intensity > 0) ? 0x01 : 0x00;
    out_64[9]  = 0x02; out_64[10] = 0x02;
    out_64[11] = static_cast<uint8_t>((dur_ms >> 8) & 0xFFu);
    out_64[12] = static_cast<uint8_t>(dur_ms & 0xFFu);
    out_64[13] = 0x03; out_64[14] = 0x01; out_64[15] = intensity;
    out_64[16] = 0x04; out_64[17] = 0x01; out_64[18] = 0x01;
    return true;
}

void HvrControllerTracker::BuildStatusQueryReport(uint8_t out_64[64]) {
    if (!out_64) return;
    std::memset(out_64, 0, 64);
    out_64[0] = 0x02;
    out_64[1] = 0x81;
    out_64[2] = 0x80;
    out_64[3] = 0x00;
    out_64[4] = 0x01;
    out_64[5] = 0x28;
}

void HvrControllerTracker::UpdateJoystick(HandState& hs, int16_t raw_x, int16_t raw_y) {
    // Auto-calibrate small resting center bias on first ~20 idle packets
    if (!hs.joy_center_ready && std::abs(raw_x) < 1800 && std::abs(raw_y) < 1800) {
        hs.joy_center_accum_x += static_cast<double>(raw_x);
        hs.joy_center_accum_y += static_cast<double>(raw_y);
        hs.joy_center_samples++;
        hs.joy_center_x = static_cast<float>(hs.joy_center_accum_x / hs.joy_center_samples);
        hs.joy_center_y = static_cast<float>(hs.joy_center_accum_y / hs.joy_center_samples);
        if (hs.joy_center_samples >= 20) {
            hs.joy_center_ready = true;
        }
    }

    float dx = static_cast<float>(raw_x) - hs.joy_center_x;
    float dy = static_cast<float>(raw_y) - hs.joy_center_y;

    // Adaptive range expansion (initialized to +/-10000 matching VR6DOF firmware)
    if (dx > hs.joy_max_x) hs.joy_max_x = std::min(dx, 32767.0f);
    if (dx < hs.joy_min_x) hs.joy_min_x = std::max(dx, -32768.0f);
    if (dy > hs.joy_max_y) hs.joy_max_y = std::min(dy, 32767.0f);
    if (dy < hs.joy_min_y) hs.joy_min_y = std::max(dy, -32768.0f);

    float nx = (dx >= 0.0f) ? (dx / std::max(1000.0f, hs.joy_max_x))
                            : (dx / std::max(1000.0f, -hs.joy_min_x));
    float ny = (dy >= 0.0f) ? (dy / std::max(1000.0f, hs.joy_max_y))
                            : (dy / std::max(1000.0f, -hs.joy_min_y));
    nx = std::clamp(nx, -1.0f, 1.0f);
    ny = std::clamp(ny, -1.0f, 1.0f);

    // Smooth radial deadzone (8%) prevents cursor drift at rest while keeping linear ramp
    constexpr float kDeadzone = 0.08f;
    float mag = std::sqrt(nx * nx + ny * ny);
    if (mag < kDeadzone) {
        hs.thumbstick_x = 0.0f;
        hs.thumbstick_y = 0.0f;
    } else {
        float scaled = std::clamp((mag - kDeadzone) / (1.0f - kDeadzone), 0.0f, 1.0f) / mag;
        hs.thumbstick_x = std::clamp(nx * scaled, -1.0f, 1.0f);
        hs.thumbstick_y = std::clamp(ny * scaled, -1.0f, 1.0f);
    }
}

bool HvrControllerTracker::ProcessHidReport(
    const uint8_t* data, size_t len, int64_t host_ts_ns, const HvrPose& raw_head_pose) {
    if (!data || len < 55) return false;

    // Handle Par-CG012 command 0x28 live awake/sleep status response:
    //   [44..54] = 80 81 00 07 28  01 01 <right_alive>  02 01 <left_alive>
    if (data[48] == 0x28 && data[49] == 0x01 && data[50] == 0x01 && data[52] == 0x02 && data[53] == 0x01) {
        const bool alive[2] = {data[54] != 0, data[51] != 0}; // 0=Left, 1=Right
        std::lock_guard<std::mutex> lock(mutex_);
        for (int h = 0; h < 2; ++h) {
            HandState& hs = hands_[h];
            if (!alive[h]) {
                if (hs.connected) {
                    HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller asleep/disconnected (0x28 status)", h == 0 ? "Left" : "Right");
                }
                hs.connected = false;
                hs.confirmed_asleep = true;
                hs.has_optical_pos = false;
                hs.optical_blend = 0.0f;
            } else {
                hs.confirmed_asleep = false;
                if (!hs.connected) {
                    hs.connected = true;
                    hs.last_packet_ns = host_ts_ns;
                    hs.last_rf_change_ns = host_ts_ns;
                    hs.smooth_pos_world = ComputeElbowFallbackWorldPos(
                        static_cast<uint8_t>(h), raw_head_pose, raw_head_pose.orientation);
                    HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller awake (0x28 status)", h == 0 ? "Left" : "Right");
                }
            }
        }
        return true;
    }

    RawParCg012ControllerPacket pkt{};
    if (!DecodeParCg012Report(data, len, pkt)) {
        return false;
    }

    const float head_yaw = QuatExtractYawRad(raw_head_pose.orientation);
    static const size_t kBaseOff[2] = {49u, 85u};

    std::lock_guard<std::mutex> lock(mutex_);
    for (int h = 0; h < 2; ++h) {
        const auto& src = pkt.hand[h];
        HandState& hs = hands_[h];
        const uint8_t* raw_slice = data + kBaseOff[h];

        if (!src.connected) {
            if (hs.connected) {
                HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller disconnected", h == 0 ? "Left" : "Right");
                hs = HandState{};
                hs.ahrs.Reset();
                hs.ahrs.SetBeta(0.055f);
                hs.ahrs.SetAutoBiasEnabled(false);
            }
            continue;
        }

        // Detect live RF updates vs Par-CG012 MCU echoing a stale frozen buffer after controller auto-sleep
        const bool slice_changed = (!hs.has_raw_slice) || (std::memcmp(hs.last_raw_slice, raw_slice, 36) != 0);
        if (slice_changed) {
            std::memcpy(hs.last_raw_slice, raw_slice, 36);
            hs.has_raw_slice = true;
            hs.last_rf_change_ns = host_ts_ns;
            hs.rf_change_count++;
            if (hs.rf_change_count >= 2) {
                hs.confirmed_asleep = false;
            }
        }

        if (hs.confirmed_asleep) {
            continue;
        }

        // If RF slice has been bit-identical for > 3.5s, controller entered auto-sleep
        if (hs.last_rf_change_ns > 0 && host_ts_ns > hs.last_rf_change_ns &&
            (host_ts_ns - hs.last_rf_change_ns) > 3500000000LL) {
            if (hs.connected) {
                HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller entered idle sleep (RF stream frozen >3.5s)",
                             h == 0 ? "Left" : "Right");
                hs.connected = false;
                hs.confirmed_asleep = true;
                hs.has_optical_pos = false;
                hs.optical_blend = 0.0f;
            }
            continue;
        }

        if (!hs.connected) {
            HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller connected (battery=%u%%)",
                         h == 0 ? "Left" : "Right", static_cast<unsigned>(src.battery_percent));
            hs.connected = true;
            hs.yaw_initialized = false;
            hs.has_hw_ticks = false;
            hs.has_optical_pos = false;
            hs.optical_blend = 0.0f;
            hs.ahrs.Reset();
            hs.ahrs.SetBeta(0.055f);
            hs.ahrs.SetAutoBiasEnabled(false);
            hs.has_prev_imu_sample = false;
            hs.still_streak = 0;
            hs.gyro_bias_samples = 0;
            hs.gyro_bias_accum = {0.0f, 0.0f, 0.0f};
            hs.gyro_bias_oxr = {0.0f, 0.0f, 0.0f};
            hs.smooth_pos_world = ComputeElbowFallbackWorldPos(
                static_cast<uint8_t>(h), raw_head_pose, raw_head_pose.orientation);
        }

        hs.last_packet_ns = host_ts_ns;
        hs.battery_percent = src.battery_percent;
        hs.buttons_mask = src.buttons_mask;
        hs.trigger = src.trigger;
        hs.grip = src.grip;
        UpdateJoystick(hs, src.joy_raw_x, src.joy_raw_y);

        if (src.imu_valid) {
            // Par-CG012 HID packets arrive at 1000Hz while controller IMU updates at 250Hz:
            // deduplicate repeated hardware timestamps so gyro isn't over-integrated 4x!
            bool is_new_imu = true;
            float dt = 0.004f;
            if (src.hw_timestamp_ticks != 0) {
                if (hs.has_hw_ticks && src.hw_timestamp_ticks == hs.last_hw_ticks) {
                    is_new_imu = false;
                } else {
                    if (hs.has_hw_ticks && src.hw_timestamp_sec > hs.last_hw_ts_sec) {
                        double d = src.hw_timestamp_sec - hs.last_hw_ts_sec;
                        if (d >= 0.0005 && d <= 0.08) {
                            dt = static_cast<float>(d);
                        }
                    }
                    hs.last_hw_ticks = src.hw_timestamp_ticks;
                    hs.last_hw_ts_sec = src.hw_timestamp_sec;
                    hs.has_hw_ticks = true;
                }
            } else if (hs.last_imu_ns > 0 && host_ts_ns > hs.last_imu_ns) {
                double d = static_cast<double>(host_ts_ns - hs.last_imu_ns) * 1e-9;
                if (d >= 0.0005 && d <= 0.08) dt = static_cast<float>(d);
            }

            if (is_new_imu) {
                const HvrVec3 a_raw{src.accel_oxr[0], src.accel_oxr[1], src.accel_oxr[2]};
                const HvrVec3 g_raw{src.gyro_oxr[0], src.gyro_oxr[1], src.gyro_oxr[2]};
                const float a_norm = Vec3Length(a_raw);
                const float g_norm = Vec3Length(g_raw);
                const float accel_dev = std::fabs(a_norm - 9.80665f);

                // Fast variance-based stationary gyro zero-rate bias estimation:
                // Par-CG012 hardware gyro offsets can reach 1.0~2.6 deg/s (0.02~0.045 rad/s),
                // so detect stillness by low sample-to-sample variance instead of tight raw |g| threshold!
                if (hs.has_prev_imu_sample) {
                    float dg = Vec3Length(Vec3Sub(g_raw, hs.prev_raw_gyro_oxr));
                    float da = Vec3Length(Vec3Sub(a_raw, hs.prev_raw_accel_oxr));
                    if (dg < 0.040f && da < 0.40f && g_norm < 0.25f && accel_dev < 1.2f) {
                        hs.still_streak++;
                        if (hs.still_streak >= 10) {
                            if (hs.gyro_bias_samples < 35) {
                                hs.gyro_bias_accum = Vec3Add(hs.gyro_bias_accum, g_raw);
                                hs.gyro_bias_samples++;
                                float inv = 1.0f / static_cast<float>(hs.gyro_bias_samples);
                                hs.gyro_bias_oxr = Vec3Scale(hs.gyro_bias_accum, inv);
                            } else {
                                constexpr float kBiasEma = 0.03f;
                                hs.gyro_bias_oxr = {
                                    hs.gyro_bias_oxr.x + kBiasEma * (g_raw.x - hs.gyro_bias_oxr.x),
                                    hs.gyro_bias_oxr.y + kBiasEma * (g_raw.y - hs.gyro_bias_oxr.y),
                                    hs.gyro_bias_oxr.z + kBiasEma * (g_raw.z - hs.gyro_bias_oxr.z)
                                };
                            }
                        }
                    } else {
                        hs.still_streak = 0;
                    }
                }
                hs.prev_raw_gyro_oxr = g_raw;
                hs.prev_raw_accel_oxr = a_raw;
                hs.has_prev_imu_sample = true;

                HvrVec3 g_corr = Vec3Sub(g_raw, hs.gyro_bias_oxr);
                float g_corr_norm = Vec3Length(g_corr);
                // Smooth stillness deadband suppresses sub-0.8 deg/s hand tremor & residual bias drift
                if (g_corr_norm < 0.014f) {
                    g_corr = {0.0f, 0.0f, 0.0f};
                } else if (g_corr_norm < 0.028f) {
                    float s = (g_corr_norm - 0.014f) / 0.014f;
                    g_corr = Vec3Scale(g_corr, s);
                }

                // Gate Madgwick accelerometer correction during rapid hand swings so linear accel doesn't tilt pitch/roll
                hs.ahrs.SetBeta(accel_dev < 1.8f ? 0.055f : 0.008f);
                hs.ahrs.UpdateImu(g_corr.x, g_corr.y, g_corr.z, a_raw.x, a_raw.y, a_raw.z, dt);

                HvrQuat q_ahrs = hs.ahrs.GetOrientation();
                if (!hs.yaw_initialized) {
                    float ahrs_yaw = QuatExtractYawRad(q_ahrs);
                    hs.yaw_offset_rad = WrapAngleRad(head_yaw - ahrs_yaw);
                    hs.yaw_initialized = true;
                }

                HvrQuat q_yaw_off = QuatFromEulerRad(hs.yaw_offset_rad, 0.0f, 0.0f);
                hs.world_orientation = QuatNormalize(QuatMultiply(q_yaw_off, q_ahrs));

                constexpr float kOmegaEma = 0.25f;
                hs.angular_velocity_local = {
                    hs.angular_velocity_local.x * (1.0f - kOmegaEma) + g_corr.x * kOmegaEma,
                    hs.angular_velocity_local.y * (1.0f - kOmegaEma) + g_corr.y * kOmegaEma,
                    hs.angular_velocity_local.z * (1.0f - kOmegaEma) + g_corr.z * kOmegaEma
                };

                hs.last_imu_ns = host_ts_ns;
                hs.imu_packets++;
            }
        } else if (!hs.yaw_initialized) {
            // Before UVC stream wakes up 250Hz controller IMU, keep orientation level with headset heading
            hs.world_orientation = QuatFromEulerRad(head_yaw, 0.0f, 0.0f);
        }
    }

    return true;
}

HvrVec3 HvrControllerTracker::UnprojectCam640(float u, float v) const {
    const float fx = calib_.fx * 2.0f;
    const float fy = calib_.fy * 2.0f;
    const float cx = calib_.cx * 2.0f;
    const float cy = calib_.cy * 2.0f;
    float mx = (u - cx) / fx;
    float my = (cy - v) / fy;
    float theta = std::sqrt(mx * mx + my * my);
    if (theta < 1e-5f) {
        return {0.0f, 0.0f, -1.0f};
    }
    theta = std::min(theta, 1.32f);
    float s = std::tan(theta) / theta;
    return Vec3Normalize({mx * s, my * s, -1.0f});
}

bool HvrControllerTracker::ProjectCam640(const HvrVec3& pt_cam_xr, float& out_u, float& out_v) const {
    if (pt_cam_xr.z >= -0.05f) return false;
    const float fx = calib_.fx * 2.0f;
    const float fy = calib_.fy * 2.0f;
    const float cx = calib_.cx * 2.0f;
    const float cy = calib_.cy * 2.0f;

    float depth = -pt_cam_xr.z;
    float xn = pt_cam_xr.x / depth;
    float yn = pt_cam_xr.y / depth;
    float r_pin = std::sqrt(xn * xn + yn * yn);
    float s = (r_pin > 1e-5f) ? (std::atan(r_pin) / r_pin) : 1.0f;
    out_u = cx + fx * (xn * s);
    out_v = cy - fy * (yn * s);
    return (out_u >= 2.0f && out_u <= 637.0f && out_v >= 2.0f && out_v <= 477.0f);
}

void HvrControllerTracker::ExtractIrBlobs640x480(
    const uint8_t* img_row0, uint32_t stride_bytes, uint32_t height,
    std::vector<IrBlob2D>& out_blobs, uint8_t& out_max_luma) const {
    out_blobs.clear();
    out_max_luma = 0;
    const int H = static_cast<int>(std::min<uint32_t>(height, 480u));
    constexpr int W = 640;
    if (!img_row0 || H < 16 || stride_bytes < 640) return;

    if (visited_mask_.size() != static_cast<size_t>(W * 480)) {
        visited_mask_.resize(static_cast<size_t>(W * 480), 0);
    }
    std::memset(visited_mask_.data(), 0, static_cast<size_t>(W * H));

    // Par-CG012 dark IR frames have background luma ~1..6; IR LEDs glow 50..255 depending on distance & angle
    constexpr uint8_t kSeedThresh = 55;
    constexpr uint8_t kGrowThresh = 30;
    const __m256i v_thresh = _mm256_set1_epi8(static_cast<char>(kSeedThresh));
    const __m256i v_zero = _mm256_setzero_si256();
    __m256i v_max = _mm256_setzero_si256();

    for (int y = 4; y < H - 4; ++y) {
        const uint8_t* row = img_row0 + static_cast<size_t>(y) * stride_bytes;
        for (int x = 0; x <= W - 32; x += 32) {
            __m256i v = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(row + x));
            v_max = _mm256_max_epu8(v_max, v);
            __m256i diff = _mm256_subs_epu8(v, v_thresh);
            __m256i eq0 = _mm256_cmpeq_epi8(diff, v_zero);
            uint32_t mask = ~static_cast<uint32_t>(_mm256_movemask_epi8(eq0));
            if (mask == 0) continue;

            while (mask != 0) {
                unsigned long bit = 0;
                _BitScanForward(&bit, mask);
                mask &= (mask - 1u);
                int sx = x + static_cast<int>(bit);
                if (sx < 3 || sx >= W - 3) continue;
                int start_idx = y * W + sx;
                if (visited_mask_[static_cast<size_t>(start_idx)]) continue;

                // 8-connected BFS flood fill for sub-pixel intensity-weighted IR LED centroid
                bfs_queue_.clear();
                bfs_queue_.push_back(start_idx);
                visited_mask_[static_cast<size_t>(start_idx)] = 1;

                double sum_w = 0.0, sum_wx = 0.0, sum_wy = 0.0;
                uint8_t peak = 0;
                int min_x = sx, max_x = sx, min_y = y, max_y = y;
                size_t q_head = 0;

                while (q_head < bfs_queue_.size()) {
                    int idx = bfs_queue_[q_head++];
                    int cy = idx / W;
                    int cx = idx - cy * W;
                    uint8_t val = img_row0[static_cast<size_t>(cy) * stride_bytes + static_cast<size_t>(cx)];
                    if (val > peak) peak = val;
                    double w = static_cast<double>(val - (kGrowThresh - 1));
                    sum_w += w;
                    sum_wx += w * static_cast<double>(cx);
                    sum_wy += w * static_cast<double>(cy);
                    if (cx < min_x) min_x = cx;
                    if (cx > max_x) max_x = cx;
                    if (cy < min_y) min_y = cy;
                    if (cy > max_y) max_y = cy;

                    if (bfs_queue_.size() >= 320) continue; // Cap oversized non-LED glare blobs

                    for (int dy = -1; dy <= 1; ++dy) {
                        int ny = cy + dy;
                        if (ny < 2 || ny >= H - 2) continue;
                        const uint8_t* nrow = img_row0 + static_cast<size_t>(ny) * stride_bytes;
                        for (int dx = -1; dx <= 1; ++dx) {
                            if (dx == 0 && dy == 0) continue;
                            int nx = cx + dx;
                            if (nx < 2 || nx >= W - 2) continue;
                            int nidx = ny * W + nx;
                            if (!visited_mask_[static_cast<size_t>(nidx)] && nrow[nx] >= kGrowThresh) {
                                visited_mask_[static_cast<size_t>(nidx)] = 1;
                                bfs_queue_.push_back(nidx);
                            }
                        }
                    }
                }

                const int px_count = static_cast<int>(bfs_queue_.size());
                const int bw = max_x - min_x + 1;
                const int bh = max_y - min_y + 1;
                // Accept compact LED-shaped bright spots; reject broad daylight/lamp regions and 1px hot noise
                if (peak >= 70 && px_count <= 260 && bw <= 28 && bh <= 28 &&
                    (px_count >= 2 || peak >= 120) && sum_w > 1.0) {
                    IrBlob2D b{};
                    b.u = static_cast<float>(sum_wx / sum_w);
                    b.v = static_cast<float>(sum_wy / sum_w);
                    b.mass = static_cast<float>(sum_w);
                    b.peak = peak;
                    b.pixel_count = px_count;
                    out_blobs.push_back(b);
                    if (out_blobs.size() >= 64) {
                        break;
                    }
                }
            }
            if (out_blobs.size() >= 64) break;
        }
        if (out_blobs.size() >= 64) break;
    }

    alignas(32) uint8_t max_lanes[32]{};
    _mm256_store_si256(reinterpret_cast<__m256i*>(max_lanes), v_max);
    uint8_t m = 0;
    for (int i = 0; i < 32; ++i) {
        if (max_lanes[i] > m) m = max_lanes[i];
    }
    out_max_luma = m;
}

uint32_t HvrControllerTracker::ProcessIrStereoFrame(
    const uint8_t* raw_frame_1280x480,
    uint32_t width,
    uint32_t height,
    uint32_t stride_bytes,
    int64_t host_ts_ns,
    const HvrPose& raw_head_pose) {
    if (!raw_frame_1280x480 || width < 640 || height < 480 || stride_bytes < 1280) {
        return 0;
    }

    // 1. Extract sub-pixel 2D IR LED centroids from Left (0..639) and Right (640..1279) 640x480 cameras
    std::lock_guard<std::mutex> lock(mutex_);
    ir_frames_processed_++;

    ExtractIrBlobs640x480(raw_frame_1280x480, stride_bytes, height, blobs_l_, last_ir_max_l_);
    ExtractIrBlobs640x480(raw_frame_1280x480 + 640, stride_bytes, height, blobs_r_, last_ir_max_r_);
    last_ir_blobs_l_ = static_cast<uint32_t>(blobs_l_.size());
    last_ir_blobs_r_ = static_cast<uint32_t>(blobs_r_.size());

    const uint32_t total_blobs = last_ir_blobs_l_ + last_ir_blobs_r_;
    if (!hands_[0].connected && !hands_[1].connected) {
        return total_blobs;
    }
    if (blobs_l_.empty() && blobs_r_.empty()) {
        return 0;
    }

    // 2. Stereo Ray-Midpoint Triangulation in Head OpenXR Frame (+X right, +Y up, -Z forward)
    const float half_b = calib_.baseline_meters * 0.5f;
    const float toe_rad = calib_.stereo_toe_out_deg * kDegToRad;
    const HvrVec3 cam_pos_l{-half_b, 0.0f, 0.0f};
    const HvrVec3 cam_pos_r{+half_b, 0.0f, 0.0f};
    const HvrQuat q_l_to_head = QuatFromEulerRad(+toe_rad, 0.0f, 0.0f);
    const HvrQuat q_r_to_head = QuatFromEulerRad(-toe_rad, 0.0f, 0.0f);

    std::vector<HvrVec3> rays_l(blobs_l_.size());
    std::vector<HvrVec3> rays_r(blobs_r_.size());
    for (size_t i = 0; i < blobs_l_.size(); ++i) {
        rays_l[i] = Vec3Normalize(QuatRotateVec3(q_l_to_head, UnprojectCam640(blobs_l_[i].u, blobs_l_[i].v)));
    }
    for (size_t j = 0; j < blobs_r_.size(); ++j) {
        rays_r[j] = Vec3Normalize(QuatRotateVec3(q_r_to_head, UnprojectCam640(blobs_r_[j].u, blobs_r_[j].v)));
    }

    const HvrVec3 w0 = Vec3Sub(cam_pos_l, cam_pos_r); // (-baseline, 0, 0)
    std::vector<StereoPairCand> cands;
    cands.reserve(blobs_l_.size() * 2);

    for (size_t i = 0; i < rays_l.size(); ++i) {
        const HvrVec3& dL = rays_l[i];
        float d = Vec3Dot(dL, w0);
        for (size_t j = 0; j < rays_r.size(); ++j) {
            const HvrVec3& dR = rays_r[j];
            float b = Vec3Dot(dL, dR);
            float denom = 1.0f - b * b;
            if (denom < 1e-4f) continue;

            float e = Vec3Dot(dR, w0);
            float s = (b * e - d) / denom;
            float t = (e - b * d) / denom;
            if (s < 0.10f || s > 2.20f || t < 0.10f || t > 2.20f) continue;

            HvrVec3 pL = Vec3Add(cam_pos_l, Vec3Scale(dL, s));
            HvrVec3 pR = Vec3Add(cam_pos_r, Vec3Scale(dR, t));
            HvrVec3 mid = Vec3Scale(Vec3Add(pL, pR), 0.5f);
            if (mid.z >= -0.08f) continue;

            float skew = Vec3Length(Vec3Sub(pL, pR));
            float max_skew = 0.012f + 0.012f * (-mid.z);
            if (skew <= max_skew) {
                cands.push_back({static_cast<int>(i), static_cast<int>(j), skew, mid});
            }
        }
    }

    std::sort(cands.begin(), cands.end(), [](const StereoPairCand& a, const StereoPairCand& b) {
        return a.skew < b.skew;
    });

    std::vector<uint8_t> used_l(blobs_l_.size(), 0);
    std::vector<uint8_t> used_r(blobs_r_.size(), 0);
    std::vector<HvrVec3> stereo_pts;
    stereo_pts.reserve(cands.size());

    for (const auto& c : cands) {
        if (!used_l[static_cast<size_t>(c.idx_l)] && !used_r[static_cast<size_t>(c.idx_r)]) {
            used_l[static_cast<size_t>(c.idx_l)] = 1;
            used_r[static_cast<size_t>(c.idx_r)] = 1;
            stereo_pts.push_back(c.pt_head);
        }
    }

    // 3. Spatial 3D Clustering (each controller IR ring has ~10.4cm diameter -> 13.5cm linkage radius)
    std::vector<Cluster3D> clusters;
    std::vector<uint8_t> pt_vis(stereo_pts.size(), 0);
    for (size_t i = 0; i < stereo_pts.size(); ++i) {
        if (pt_vis[i]) continue;
        Cluster3D cl{};
        std::vector<size_t> q{i};
        pt_vis[i] = 1;
        for (size_t qi = 0; qi < q.size(); ++qi) {
            const HvrVec3& p = stereo_pts[q[qi]];
            cl.pts.push_back(p);
            for (size_t k = 0; k < stereo_pts.size(); ++k) {
                if (!pt_vis[k] && Vec3Length(Vec3Sub(stereo_pts[k], p)) <= 0.135f) {
                    pt_vis[k] = 1;
                    q.push_back(k);
                }
            }
        }
        // Require >=3 triangulated IR LEDs per controller ring to reject 2-blob monitor/lamp reflections
        if (cl.pts.size() >= 3) {
            HvrVec3 sum{0.0f, 0.0f, 0.0f};
            for (const auto& p : cl.pts) sum = Vec3Add(sum, p);
            cl.centroid = Vec3Scale(sum, 1.0f / static_cast<float>(cl.pts.size()));
            // Reject outliers farther than 9cm from cluster centroid (ring radius is ~5.2cm)
            std::vector<HvrVec3> clean;
            clean.reserve(cl.pts.size());
            HvrVec3 sum2{0.0f, 0.0f, 0.0f};
            for (const auto& p : cl.pts) {
                if (Vec3Length(Vec3Sub(p, cl.centroid)) <= 0.095f) {
                    clean.push_back(p);
                    sum2 = Vec3Add(sum2, p);
                }
            }
            if (clean.size() >= 3) {
                cl.pts = std::move(clean);
                cl.centroid = Vec3Scale(sum2, 1.0f / static_cast<float>(cl.pts.size()));
                clusters.push_back(std::move(cl));
            }
        }
    }

    std::sort(clusters.begin(), clusters.end(), [](const Cluster3D& a, const Cluster3D& b) {
        return a.pts.size() > b.pts.size();
    });
    if (clusters.size() > 6) clusters.resize(6);

    // 4. Compute predicted head-frame positions for Left & Right hands
    const HvrQuat q_head_inv = QuatConjugate(QuatNormalize(raw_head_pose.orientation));
    HvrVec3 pred_head[2]{
        {-0.22f, -0.18f, -0.42f},
        {+0.22f, -0.18f, -0.42f}
    };
    bool has_recent_opt[2]{false, false};
    for (int h = 0; h < 2; ++h) {
        if (hands_[h].connected && hands_[h].has_optical_pos &&
            (host_ts_ns - hands_[h].last_optical_ns) < 1000000000LL) {
            pred_head[h] = QuatRotateVec3(q_head_inv, Vec3Sub(hands_[h].optical_pos_world, raw_head_pose.position));
            has_recent_opt[h] = true;
        }
    }

    // Optimal 1-to-1 assignment of top clusters to connected hands
    int assigned_cluster[2]{-1, -1};
    auto eval_cost = [&](int h, int ci) -> float {
        const HvrVec3& c = clusters[static_cast<size_t>(ci)].centroid;
        float dist = Vec3Length(Vec3Sub(c, pred_head[h]));
        float side_pen = 0.0f;
        if (!has_recent_opt[h]) {
            // Left controller naturally starts on -X side, Right on +X side
            if (h == 0 && c.x > 0.05f) side_pen = 0.35f;
            if (h == 1 && c.x < -0.05f) side_pen = 0.35f;
        }
        return dist + side_pen;
    };

    if (!clusters.empty()) {
        if (hands_[0].connected && hands_[1].connected) {
            float best_total = 1e9f;
            int best_c0 = -1, best_c1 = -1;
            int nc = static_cast<int>(clusters.size());
            // Try assigning both hands, or only 1 hand (if the other is out of FOV)
            for (int c0 = -1; c0 < nc; ++c0) {
                for (int c1 = -1; c1 < nc; ++c1) {
                    if (c0 != -1 && c0 == c1) continue;
                    if (c0 == -1 && c1 == -1) continue;
                    float cost = 0.0f;
                    bool ok = true;
                    if (c0 != -1) {
                        float d0 = eval_cost(0, c0);
                        if (has_recent_opt[0] && d0 > 0.55f) ok = false;
                        cost += d0;
                    } else {
                        cost += 0.65f; // Penalty for leaving hand unassigned
                    }
                    if (c1 != -1) {
                        float d1 = eval_cost(1, c1);
                        if (has_recent_opt[1] && d1 > 0.55f) ok = false;
                        cost += d1;
                    } else {
                        cost += 0.65f;
                    }
                    if (ok && cost < best_total) {
                        best_total = cost;
                        best_c0 = c0;
                        best_c1 = c1;
                    }
                }
            }
            assigned_cluster[0] = best_c0;
            assigned_cluster[1] = best_c1;
        } else {
            int active_h = hands_[0].connected ? 0 : 1;
            float best_d = 1e9f;
            int best_c = -1;
            for (int ci = 0; ci < static_cast<int>(clusters.size()); ++ci) {
                float d = eval_cost(active_h, ci);
                if ((!has_recent_opt[active_h] || d <= 0.65f) && d < best_d) {
                    best_d = d;
                    best_c = ci;
                }
            }
            assigned_cluster[active_h] = best_c;
        }
    }

    auto commit_optical_position = [&](int h, const HvrVec3& pos_head, uint32_t matched_leds) {
        HandState& hs = hands_[h];
        HvrVec3 pos_world = Vec3Add(raw_head_pose.position, QuatRotateVec3(raw_head_pose.orientation, pos_head));

        float dt = (hs.last_optical_ns > 0 && host_ts_ns > hs.last_optical_ns)
            ? static_cast<float>(static_cast<double>(host_ts_ns - hs.last_optical_ns) * 1e-9)
            : (1.0f / 30.0f);
        if (dt < 0.005f || dt > 0.25f) dt = 1.0f / 30.0f;

        if (!hs.has_optical_pos || (host_ts_ns - hs.last_optical_ns) > 500000000LL) {
            hs.optical_pos_world = pos_world;
            hs.smooth_pos_world = pos_world;
            hs.smooth_vel_world = {0.0f, 0.0f, 0.0f};
            hs.filtered_dpos = {0.0f, 0.0f, 0.0f};
            hs.has_optical_pos = true;
        } else {
            HvrVec3 step = Vec3Sub(pos_world, hs.smooth_pos_world);
            float step_len = Vec3Length(step);
            // 3.5mm ZUPT deadband keeps pointer steady when holding controller still on small buttons
            if (step_len < 0.0035f) {
                hs.smooth_vel_world = {0.0f, 0.0f, 0.0f};
                hs.filtered_dpos = Vec3Scale(hs.filtered_dpos, 0.5f);
            } else {
                HvrVec3 raw_vel = Vec3Scale(Vec3Sub(pos_world, hs.optical_pos_world), 1.0f / dt);
                float vlen = Vec3Length(raw_vel);
                if (vlen > 4.5f) raw_vel = Vec3Scale(raw_vel, 4.5f / vlen);

                float a_d = OneEuroAlpha(dt, 12.0f);
                hs.filtered_dpos = {
                    hs.filtered_dpos.x + a_d * (raw_vel.x - hs.filtered_dpos.x),
                    hs.filtered_dpos.y + a_d * (raw_vel.y - hs.filtered_dpos.y),
                    hs.filtered_dpos.z + a_d * (raw_vel.z - hs.filtered_dpos.z)
                };
                float speed = Vec3Length(hs.filtered_dpos);
                float cutoff = 1.6f + 18.0f * speed;
                float a_p = OneEuroAlpha(dt, cutoff);
                HvrVec3 next_pos = {
                    hs.smooth_pos_world.x + a_p * (pos_world.x - hs.smooth_pos_world.x),
                    hs.smooth_pos_world.y + a_p * (pos_world.y - hs.smooth_pos_world.y),
                    hs.smooth_pos_world.z + a_p * (pos_world.z - hs.smooth_pos_world.z)
                };
                hs.smooth_vel_world = Vec3Scale(hs.filtered_dpos, 0.35f);
                hs.smooth_pos_world = next_pos;
            }
            hs.optical_pos_world = pos_world;
        }

        hs.last_optical_ns = host_ts_ns;
        hs.last_matched_leds = matched_leds;
        hs.optical_blend = std::min(1.0f, hs.optical_blend + 0.35f);
    };

    // 5. Constellation ICP Grip Refinement + Optical Yaw Drift Fusion for stereo-tracked hands
    for (int h = 0; h < 2; ++h) {
        if (!hands_[h].connected || assigned_cluster[h] < 0) continue;

        HandState& hs = hands_[h];
        const Cluster3D& cl = clusters[static_cast<size_t>(assigned_cluster[h])];
        HvrQuat q_ctrl_head = QuatNormalize(QuatMultiply(q_head_inv, hs.world_orientation));

        // Rotate all 16 factory LED positions & normals into Head frame
        HvrVec3 led_pos_head[16];
        HvrVec3 led_nrm_head[16];
        HvrVec3 view_to_cam = Vec3Normalize(Vec3Scale(cl.centroid, -1.0f));
        HvrVec3 vis_sum{0.0f, 0.0f, 0.0f};
        int vis_cnt = 0;

        for (int k = 0; k < 16; ++k) {
            HvrVec3 lp{}, ln{};
            GetLedModelOxr(static_cast<uint8_t>(h), k, lp, ln);
            led_pos_head[k] = QuatRotateVec3(q_ctrl_head, lp);
            led_nrm_head[k] = QuatRotateVec3(q_ctrl_head, ln);
            if (Vec3Dot(led_nrm_head[k], view_to_cam) > -0.10f) {
                vis_sum = Vec3Add(vis_sum, led_pos_head[k]);
                vis_cnt++;
            }
        }

        HvrVec3 vis_centroid = (vis_cnt > 0)
            ? Vec3Scale(vis_sum, 1.0f / static_cast<float>(vis_cnt))
            : HvrVec3{0.0f, 0.015f, 0.006f};

        // Initialize grip origin by subtracting camera-facing LED centroid offset
        HvrVec3 pos_grip_head = Vec3Sub(cl.centroid, vis_centroid);

        // 3 iterations of 1-to-1 nearest-LED ICP refinement
        std::vector<int> matched_model(cl.pts.size(), -1);
        uint32_t matched_count = 0;

        for (int iter = 0; iter < 3; ++iter) {
            std::fill(matched_model.begin(), matched_model.end(), -1);
            bool used_model[16]{};
            HvrVec3 accum{0.0f, 0.0f, 0.0f};
            uint32_t cnt = 0;

            for (size_t pi = 0; pi < cl.pts.size(); ++pi) {
                float best_d = 0.042f;
                int best_k = -1;
                for (int k = 0; k < 16; ++k) {
                    if (used_model[k]) continue;
                    HvrVec3 pred = Vec3Add(pos_grip_head, led_pos_head[k]);
                    float d = Vec3Length(Vec3Sub(cl.pts[pi], pred));
                    if (d < best_d) {
                        best_d = d;
                        best_k = k;
                    }
                }
                if (best_k >= 0) {
                    used_model[best_k] = true;
                    matched_model[pi] = best_k;
                    accum = Vec3Add(accum, Vec3Sub(cl.pts[pi], led_pos_head[best_k]));
                    cnt++;
                }
            }
            if (cnt >= 2) {
                pos_grip_head = Vec3Scale(accum, 1.0f / static_cast<float>(cnt));
                matched_count = cnt;
            } else {
                break;
            }
        }

        // Note: Do NOT apply greedy nearest-LED Procrustes yaw feedback on the 2cm-thin ring;
        // stereo depth Z noise across same-height LEDs can introduce spurious yaw torque.
        // Orientation stays rock-solid via variance-calibrated 100Hz IMU + Recenter alignment.

        commit_optical_position(h, pos_grip_head, matched_count > 0 ? matched_count : static_cast<uint32_t>(cl.pts.size()));
    }

    // 6. Monocular Outer-FOV Fallback (extends 6DoF tracking into the +/-75 deg non-overlapping wings of Par-CG012!)
    for (int h = 0; h < 2; ++h) {
        if (!hands_[h].connected || assigned_cluster[h] >= 0) continue;

        // Left hand naturally sits in Left camera outer wing; Right hand in Right camera outer wing
        const int pref_cam = (h == 0) ? 0 : 1;
        const auto& blobs = (pref_cam == 0) ? blobs_l_ : blobs_r_;
        const auto& used = (pref_cam == 0) ? used_l : used_r;
        const auto& rays = (pref_cam == 0) ? rays_l : rays_r;
        const HvrVec3& cam_origin = (pref_cam == 0) ? cam_pos_l : cam_pos_r;

        // Group unmatched blobs within 95px into largest compact 2D cluster
        std::vector<int> best_grp;
        std::vector<uint8_t> gvis(blobs.size(), 0);
        for (size_t i = 0; i < blobs.size(); ++i) {
            if (used[i] || gvis[i]) continue;
            std::vector<int> grp{static_cast<int>(i)};
            gvis[i] = 1;
            for (size_t qi = 0; qi < grp.size(); ++qi) {
                const auto& a = blobs[static_cast<size_t>(grp[qi])];
                for (size_t k = 0; k < blobs.size(); ++k) {
                    if (used[k] || gvis[k]) continue;
                    float du = blobs[k].u - a.u;
                    float dv = blobs[k].v - a.v;
                    if (du * du + dv * dv <= 95.0f * 95.0f) {
                        gvis[k] = 1;
                        grp.push_back(static_cast<int>(k));
                    }
                }
            }
            if (grp.size() > best_grp.size()) {
                best_grp = std::move(grp);
            }
        }

        if (best_grp.size() >= 3) {
            HvrVec3 mean_ray{0.0f, 0.0f, 0.0f};
            for (int idx : best_grp) {
                mean_ray = Vec3Add(mean_ray, rays[static_cast<size_t>(idx)]);
            }
            mean_ray = Vec3Normalize(mean_ray);

            // Compute RMS angular radius of observed LED cluster vs known physical ring RMS radius (~0.036m)
            float sum_ang2 = 0.0f;
            for (int idx : best_grp) {
                float c = std::clamp(Vec3Dot(rays[static_cast<size_t>(idx)], mean_ray), -1.0f, 1.0f);
                float ang = std::acos(c);
                sum_ang2 += ang * ang;
            }
            float rms_ang = std::sqrt(sum_ang2 / static_cast<float>(best_grp.size()));
            if (rms_ang > 0.015f) {
                constexpr float kRingRmsRadiusM = 0.036f;
                float est_dist = std::clamp(kRingRmsRadiusM / rms_ang, 0.18f, 1.45f);
                if (has_recent_opt[h]) {
                    float prev_dist = Vec3Length(Vec3Sub(pred_head[h], cam_origin));
                    est_dist = prev_dist * 0.65f + est_dist * 0.35f;
                }
                HvrVec3 pos_head = Vec3Add(cam_origin, Vec3Scale(mean_ray, est_dist));
                commit_optical_position(h, pos_head, static_cast<uint32_t>(best_grp.size()));
            }
        }
    }

    return total_blobs;
}

void HvrControllerTracker::AlignYawToHead(const HvrQuat& raw_head_orientation, bool force_all) {
    float head_yaw = QuatExtractYawRad(raw_head_orientation);
    std::lock_guard<std::mutex> lock(mutex_);
    for (int h = 0; h < 2; ++h) {
        HandState& hs = hands_[h];
        if (!hs.connected) continue;
        if (force_all || hs.optical_blend < 0.5f) {
            float ahrs_yaw = QuatExtractYawRad(hs.ahrs.GetOrientation());
            hs.yaw_offset_rad = WrapAngleRad(head_yaw - ahrs_yaw);
            hs.yaw_initialized = true;
            HvrQuat q_yaw_off = QuatFromEulerRad(hs.yaw_offset_rad, 0.0f, 0.0f);
            hs.world_orientation = QuatNormalize(QuatMultiply(q_yaw_off, hs.ahrs.GetOrientation()));
        }
    }
}

HvrVec3 HvrControllerTracker::ComputeElbowFallbackWorldPos(
    uint8_t hand_index, const HvrPose& head_pose, const HvrQuat& ctrl_world_rot) {
    const float side = (hand_index == 0) ? -1.0f : 1.0f;
    float head_yaw = QuatExtractYawRad(head_pose.orientation);
    HvrQuat q_torso = QuatFromEulerRad(head_yaw, 0.0f, 0.0f);

    // Anatomical shoulder -> elbow -> forearm pivot (matches Unity HvrThreeDofKinematics)
    HvrVec3 elbow_local{side * 0.21f, -0.34f, -0.06f};
    HvrVec3 elbow_world = Vec3Add(head_pose.position, QuatRotateVec3(q_torso, elbow_local));

    // Raise elbow slightly when controller pitches upward
    HvrVec3 ctrl_fwd = QuatRotateVec3(ctrl_world_rot, {0.0f, 0.0f, -1.0f});
    float raise = std::clamp(ctrl_fwd.y * 0.14f, -0.06f, 0.14f);
    elbow_world.y += raise;

    // Forearm extends 28cm forward along controller -Z axis
    HvrVec3 forearm = QuatRotateVec3(ctrl_world_rot, {0.0f, 0.0f, -0.28f});
    return Vec3Add(elbow_world, forearm);
}

bool HvrControllerTracker::GetControllerState(
    uint8_t hand_index,
    int64_t now_ns,
    const HvrPose& raw_head_pose,
    HvrControllerState& out_state) const {
    out_state = HvrControllerState{};
    out_state.handedness = hand_index;
    out_state.connected = 0;
    out_state.pose = PoseIdentity();
    if (hand_index > 1) return false;

    std::lock_guard<std::mutex> lock(mutex_);
    const HandState& hs = hands_[hand_index];
    if (!hs.connected) {
        return false;
    }

    // Drop stale connection if HID packets stopped for > 2.5s or RF telemetry froze > 3.5s
    if (hs.last_packet_ns > 0 && now_ns > hs.last_packet_ns &&
        (now_ns - hs.last_packet_ns) > 2500000000LL) {
        return false;
    }
    if (hs.last_rf_change_ns > 0 && now_ns > hs.last_rf_change_ns &&
        (now_ns - hs.last_rf_change_ns) > 3500000000LL) {
        return false;
    }

    out_state.connected = 1;
    out_state.handedness = hand_index;
    out_state.battery_percent = hs.battery_percent;
    out_state.trigger = hs.trigger;
    out_state.grip = hs.grip;
    out_state.thumbstick_x = hs.thumbstick_x;
    out_state.thumbstick_y = hs.thumbstick_y;
    out_state.buttons_mask = hs.buttons_mask;

    HvrQuat ori = hs.world_orientation;
    HvrVec3 elbow_pos = ComputeElbowFallbackWorldPos(hand_index, raw_head_pose, ori);

    // Compute smooth blend weight between optical 6DoF and 3DoF elbow fallback
    float opt_weight = 0.0f;
    if (hs.has_optical_pos && hs.last_optical_ns > 0 && now_ns >= hs.last_optical_ns) {
        double age_sec = static_cast<double>(now_ns - hs.last_optical_ns) * 1e-9;
        if (age_sec <= 0.18) {
            opt_weight = hs.optical_blend;
        } else if (age_sec < 0.85) {
            float decay = static_cast<float>((age_sec - 0.18) / (0.85 - 0.18));
            float smooth = 1.0f - (decay * decay * (3.0f - 2.0f * decay));
            opt_weight = hs.optical_blend * smooth;
        }
    }

    HvrVec3 pos = {
        elbow_pos.x * (1.0f - opt_weight) + hs.smooth_pos_world.x * opt_weight,
        elbow_pos.y * (1.0f - opt_weight) + hs.smooth_pos_world.y * opt_weight,
        elbow_pos.z * (1.0f - opt_weight) + hs.smooth_pos_world.z * opt_weight
    };

    out_state.pose.orientation = ori;
    out_state.pose.position = pos;
    out_state.pose.angular_velocity = hs.angular_velocity_local;
    out_state.pose.linear_velocity = Vec3Scale(hs.smooth_vel_world, opt_weight);
    out_state.pose.timestamp_ns = (hs.last_imu_ns > 0) ? hs.last_imu_ns : hs.last_packet_ns;
    out_state.pose.valid_flags = HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID;
    if (hs.imu_packets > 0) {
        out_state.pose.valid_flags |= HVR_POSE_ANG_VEL_VALID;
    }
    if (opt_weight > 0.25f) {
        out_state.pose.valid_flags |= HVR_POSE_LIN_VEL_VALID;
    }
    return true;
}

void HvrControllerTracker::QueueHaptic(uint8_t hand_index, float amplitude, float duration_sec) {
    if (hand_index > 1) return;
    std::lock_guard<std::mutex> lock(mutex_);
    if (!haptics_enabled_) return;
    PendingHaptic& ph = haptics_[hand_index];
    ph.pending = true;
    ph.amplitude = std::clamp(amplitude, 0.0f, 1.0f);
    ph.duration_sec = std::clamp(duration_sec, 0.0f, 5.0f);
}

bool HvrControllerTracker::PopPendingHapticReport(int64_t now_ns, uint8_t out_64[64]) {
    if (!out_64) return false;
    std::lock_guard<std::mutex> lock(mutex_);
    if (!haptics_enabled_) return false;
    for (int h = 0; h < 2; ++h) {
        PendingHaptic& ph = haptics_[h];
        if (!ph.pending) continue;
        // Rate limit per hand to 25ms unless explicitly stopping (amp == 0)
        if (ph.amplitude > 0.01f && ph.last_sent_ns > 0 && (now_ns - ph.last_sent_ns) < 25000000LL) {
            continue;
        }
        ph.pending = false;
        ph.last_sent_ns = now_ns;
        haptics_sent_[h]++;
        return BuildHapticOutputReport(static_cast<uint8_t>(h), ph.amplitude, ph.duration_sec, out_64);
    }
    return false;
}

bool HvrControllerTracker::HasAnyConnected() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return hands_[0].connected || hands_[1].connected;
}

ControllerTelemetryStats HvrControllerTracker::GetStats(int64_t now_ns) const {
    std::lock_guard<std::mutex> lock(mutex_);
    if (now_ns <= 0) now_ns = GetMonotonicTimeNs();
    ControllerTelemetryStats s{};
    for (int h = 0; h < 2; ++h) {
        s.connected[h] = hands_[h].connected;
        s.imu_active[h] = hands_[h].connected && hands_[h].imu_packets > 0 &&
                          now_ns >= hands_[h].last_imu_ns &&
                          (now_ns - hands_[h].last_imu_ns) < 1000000000LL;
        s.optical_6dof_active[h] = hands_[h].connected && hands_[h].has_optical_pos &&
                                   now_ns >= hands_[h].last_optical_ns &&
                                   (now_ns - hands_[h].last_optical_ns) < 400000000LL;
        s.battery_percent[h] = hands_[h].battery_percent;
        s.matched_ir_leds[h] = s.optical_6dof_active[h] ? hands_[h].last_matched_leds : 0;
        s.imu_packets[h] = hands_[h].imu_packets;
        s.haptics_sent[h] = haptics_sent_[h];
    }
    s.ir_blobs_left_cam = last_ir_blobs_l_;
    s.ir_blobs_right_cam = last_ir_blobs_r_;
    s.ir_max_luma_left_cam = last_ir_max_l_;
    s.ir_max_luma_right_cam = last_ir_max_r_;
    s.ir_frames_processed = ir_frames_processed_;
    return s;
}

} // namespace hvr
