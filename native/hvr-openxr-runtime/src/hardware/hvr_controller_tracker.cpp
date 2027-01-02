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
    return (n > 1e-7f) ? Vec3Scale(v, 1.0f / n) : HvrVec3{0.0f, 0.0f, -1.0f};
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
    rig_ = StereoRigCalibration::MakeParCg012Default();
    visited_mask_.resize(640 * 480, 0);
    bfs_queue_.reserve(512);
    blobs_l_.reserve(64);
    blobs_r_.reserve(64);
    Reset();
}

void HvrControllerTracker::Configure(const StereoVioCalibration& calib) {
    std::lock_guard<std::mutex> lock(mutex_);
    // Backward-compatible legacy symmetric calibration helper (disables KB4 if custom symmetric calib passed)
    for (int c = 0; c < 2; ++c) {
        rig_.cam[c].fx = calib.fx * 2.0f;
        rig_.cam[c].fy = calib.fy * 2.0f;
        rig_.cam[c].cx = calib.cx * 2.0f;
        rig_.cam[c].cy = calib.cy * 2.0f;
        rig_.cam[c].use_kb4 = false;
    }
    rig_.baseline_meters = calib.baseline_meters;
    rig_.stereo_toe_out_deg = calib.stereo_toe_out_deg;
}

void HvrControllerTracker::ConfigureRig(const StereoRigCalibration& rig) {
    std::lock_guard<std::mutex> lock(mutex_);
    rig_ = rig;
}

void HvrControllerTracker::SetHapticsConfig(bool enabled, float intensity_scale) {
    std::lock_guard<std::mutex> lock(mutex_);
    haptics_enabled_ = enabled;
    haptics_intensity_scale_ = std::clamp(intensity_scale, 0.10f, 1.0f);
}

void HvrControllerTracker::Reset() {
    std::lock_guard<std::mutex> lock(mutex_);
    for (int h = 0; h < 2; ++h) {
        hands_[h] = HandState{};
        hands_[h].eskf.Reset();
        haptics_[h] = PendingHaptic{};
        haptics_sent_[h] = 0;
    }
    last_ir_blobs_l_ = 0;
    last_ir_blobs_r_ = 0;
    last_ir_max_l_ = 0;
    last_ir_max_r_ = 0;
    ir_frames_processed_ = 0;
}

void HvrControllerTracker::GetLedModelOxr(uint8_t hand_index, int led_idx, HvrVec3& out_pos, HvrVec3& out_normal) {
    int idx = std::clamp(led_idx, 0, 15);
    const LedEntry& e = kHandler1LedsRing[idx];
    float ry = (hand_index == 0) ? e.py : -e.py;
    float rny = (hand_index == 0) ? e.ny : -e.ny;
    out_pos = {-ry, e.px, e.pz};
    out_normal = Vec3Normalize({-rny, e.nx, e.nz});
}

bool HvrControllerTracker::DecodeParCg012Report(
    const uint8_t* data, size_t len, RawParCg012ControllerPacket& out) {
    out = RawParCg012ControllerPacket{};
    if (!data || len < 126 || data[48] != 0x20) {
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
        if (raw_btn & 0x20u) mask |= HVR_BTN_PRIMARY;
        if (raw_btn & 0x10u) mask |= HVR_BTN_SECONDARY;
        if (raw_btn & 0x02u) mask |= HVR_BTN_MENU;
        if (raw_btn & 0x08u) mask |= HVR_BTN_THUMB_CLICK;

        hd.hw_timestamp_ticks = ReadU32BE(base + 1);
        hd.timestamp_multiplier = base[23];
        uint32_t mult = (hd.timestamp_multiplier != 0) ? static_cast<uint32_t>(hd.timestamp_multiplier) : 1u;
        hd.hw_timestamp_sec = static_cast<double>(hd.hw_timestamp_ticks) * 1e-6 * static_cast<double>(mult);

        HvrVec3 a_imu{
            static_cast<float>(ReadI16LE(base + 5)) * kCtrlAccelScale,
            static_cast<float>(ReadI16LE(base + 7)) * kCtrlAccelScale,
            static_cast<float>(ReadI16LE(base + 9)) * kCtrlAccelScale
        };
        HvrVec3 g_imu{
            static_cast<float>(ReadI16LE(base + 11)) * kCtrlGyroScale,
            static_cast<float>(ReadI16LE(base + 13)) * kCtrlGyroScale,
            static_cast<float>(ReadI16LE(base + 15)) * kCtrlGyroScale
        };

        float a_norm = Vec3Length(a_imu);
        hd.imu_valid = (hd.connected && a_norm > 1.0f && a_norm < 160.0f);

        HvrQuat q_oxr_from_imu = GetOxrFromImu(static_cast<uint8_t>(h));
        HvrVec3 a_oxr = QuatRotateVec3(q_oxr_from_imu, a_imu);
        HvrVec3 g_oxr = QuatRotateVec3(q_oxr_from_imu, g_imu);
        hd.accel_oxr[0] = a_oxr.x; hd.accel_oxr[1] = a_oxr.y; hd.accel_oxr[2] = a_oxr.z;
        hd.gyro_oxr[0]  = g_oxr.x; hd.gyro_oxr[1]  = g_oxr.y; hd.gyro_oxr[2]  = g_oxr.z;

        hd.battery_percent = std::min<uint8_t>(base[24], 100u);
        hd.trigger = std::clamp(static_cast<float>(ReadI16LE(base + 25)) * 0.25f, 0.0f, 1.0f);
        hd.grip    = std::clamp(static_cast<float>(ReadI16LE(base + 27)) * 0.25f, 0.0f, 1.0f);
        // Par-CG012 trigger & grip are 4-step discrete axes (0..4 -> 0.00/0.25/0.50/0.75/1.00);
        // >= 0.45f lets step 2 (0.50) register crisp light taps while step 1 (0.25) ignores rest touches.
        if (hd.trigger >= 0.45f) mask |= HVR_BTN_TRIG_CLICK;
        if (hd.grip >= 0.45f)    mask |= HVR_BTN_GRIP_CLICK;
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

    uint8_t target = 0x86;
    if (hand_index == 0) target = 0x83;
    else if (hand_index == 1) target = 0x82;

    float clamped_amp = std::clamp(amplitude, 0.0f, 1.0f);
    uint8_t intensity = 0;
    uint16_t dur_ms = 0;
    if (clamped_amp > 0.01f && duration_sec > 0.0f) {
        intensity = static_cast<uint8_t>(std::clamp(static_cast<int>(std::lround(clamped_amp * 10.0f)), 1, 10));
        dur_ms = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(duration_sec * 1000.0f)), 10, 5000));
    }

    out_64[0]  = 0x02;
    out_64[1]  = target;
    out_64[2]  = 0x80;
    out_64[3]  = 0x00;
    out_64[4]  = 0x0E;
    out_64[5]  = 0x26;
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
    if (!hs.joy_center_ready && std::abs(raw_x) < 1800 && std::abs(raw_y) < 1800) {
        hs.joy_center_accum_x += static_cast<double>(raw_x);
        hs.joy_center_accum_y += static_cast<double>(raw_y);
        hs.joy_center_samples++;
        hs.joy_center_x = static_cast<float>(hs.joy_center_accum_x / hs.joy_center_samples);
        hs.joy_center_y = static_cast<float>(hs.joy_center_accum_y / hs.joy_center_samples);
        if (hs.joy_center_samples >= 20) hs.joy_center_ready = true;
    }

    float dx = static_cast<float>(raw_x) - hs.joy_center_x;
    float dy = static_cast<float>(raw_y) - hs.joy_center_y;
    if (dx > hs.joy_max_x) hs.joy_max_x = std::min(dx, 32767.0f);
    if (dx < hs.joy_min_x) hs.joy_min_x = std::max(dx, -32768.0f);
    if (dy > hs.joy_max_y) hs.joy_max_y = std::min(dy, 32767.0f);
    if (dy < hs.joy_min_y) hs.joy_min_y = std::max(dy, -32768.0f);

    float nx = std::clamp((dx >= 0.0f) ? (dx / std::max(1000.0f, hs.joy_max_x)) : (dx / std::max(1000.0f, -hs.joy_min_x)), -1.0f, 1.0f);
    float ny = std::clamp((dy >= 0.0f) ? (dy / std::max(1000.0f, hs.joy_max_y)) : (dy / std::max(1000.0f, -hs.joy_min_y)), -1.0f, 1.0f);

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

    // Handle Par-CG012 Cmd 0x28 live awake/sleep status response
    if (data[48] == 0x28 && data[49] == 0x01 && data[50] == 0x01 && data[52] == 0x02 && data[53] == 0x01) {
        const bool alive[2] = {data[54] != 0, data[51] != 0};
        std::lock_guard<std::mutex> lock(mutex_);
        for (int h = 0; h < 2; ++h) {
            HandState& hs = hands_[h];
            if (!alive[h]) {
                if (hs.connected) {
                    HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller asleep/disconnected (0x28)", h == 0 ? "Left" : "Right");
                }
                hs.connected = false;
                hs.confirmed_asleep = true;
                hs.eskf.Reset();
            } else {
                hs.confirmed_asleep = false;
                if (!hs.connected) {
                    hs.connected = true;
                    hs.last_packet_ns = host_ts_ns;
                    hs.last_rf_change_ns = host_ts_ns;
                    hs.eskf.Reset();
                    hs.eskf.SetFallbackSeedPosition(
                        ComputeElbowFallbackWorldPos(static_cast<uint8_t>(h), raw_head_pose, raw_head_pose.orientation));
                    HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller awake (0x28)", h == 0 ? "Left" : "Right");
                }
            }
        }
        return true;
    }

    RawParCg012ControllerPacket pkt{};
    if (!DecodeParCg012Report(data, len, pkt)) return false;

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
                hs.eskf.Reset();
            }
            continue;
        }

        const bool slice_changed = (!hs.has_raw_slice) || (std::memcmp(hs.last_raw_slice, raw_slice, 36) != 0);
        if (slice_changed) {
            std::memcpy(hs.last_raw_slice, raw_slice, 36);
            hs.has_raw_slice = true;
            hs.last_rf_change_ns = host_ts_ns;
            hs.rf_change_count++;
            if (hs.rf_change_count >= 2) hs.confirmed_asleep = false;
        }

        if (hs.confirmed_asleep) continue;

        if (hs.last_rf_change_ns > 0 && host_ts_ns > hs.last_rf_change_ns &&
            (host_ts_ns - hs.last_rf_change_ns) > 3500000000LL) {
            if (hs.connected) {
                HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller idle sleep (RF frozen >3.5s)", h == 0 ? "Left" : "Right");
                hs.connected = false;
                hs.confirmed_asleep = true;
                hs.eskf.Reset();
            }
            continue;
        }

        if (!hs.connected) {
            HVR_LOG_INFO("CtrlTracker", "%s Par-CG012 controller connected (battery=%u%%)",
                         h == 0 ? "Left" : "Right", static_cast<unsigned>(src.battery_percent));
            hs.connected = true;
            hs.has_hw_ticks = false;
            hs.eskf.Reset();
            hs.eskf.SetFallbackSeedPosition(
                ComputeElbowFallbackWorldPos(static_cast<uint8_t>(h), raw_head_pose, raw_head_pose.orientation));
        }

        hs.last_packet_ns = host_ts_ns;
        hs.battery_percent = src.battery_percent;
        hs.trigger = src.trigger;
        hs.grip = src.grip;
        // Hysteresis latch for 4-step trigger/grip: press at step >= 2 (0.50), release at step 0 (<= 0.15)
        if (!hs.trigger_clicked && src.trigger >= 0.45f) hs.trigger_clicked = true;
        else if (hs.trigger_clicked && src.trigger <= 0.15f) hs.trigger_clicked = false;
        if (!hs.grip_clicked && src.grip >= 0.45f) hs.grip_clicked = true;
        else if (hs.grip_clicked && src.grip <= 0.15f) hs.grip_clicked = false;

        uint32_t eff_mask = src.buttons_mask & ~(HVR_BTN_TRIG_CLICK | HVR_BTN_GRIP_CLICK);
        if (hs.trigger_clicked) eff_mask |= HVR_BTN_TRIG_CLICK;
        if (hs.grip_clicked)    eff_mask |= HVR_BTN_GRIP_CLICK;
        hs.buttons_mask = eff_mask;
        UpdateJoystick(hs, src.joy_raw_x, src.joy_raw_y);

        if (src.imu_valid) {
            bool is_new_imu = true;
            float dt = 0.010f;
            if (src.hw_timestamp_ticks != 0) {
                if (hs.has_hw_ticks && src.hw_timestamp_ticks == hs.last_hw_ticks) {
                    is_new_imu = false;
                } else {
                    if (hs.has_hw_ticks && src.hw_timestamp_sec > hs.last_hw_ts_sec) {
                        double d = src.hw_timestamp_sec - hs.last_hw_ts_sec;
                        if (d >= 0.0005 && d <= 0.08) dt = static_cast<float>(d);
                    }
                    hs.last_hw_ticks = src.hw_timestamp_ticks;
                    hs.last_hw_ts_sec = src.hw_timestamp_sec;
                    hs.has_hw_ticks = true;
                }
            } else if (hs.eskf.LastImuNs() > 0 && host_ts_ns > hs.eskf.LastImuNs()) {
                double d = static_cast<double>(host_ts_ns - hs.eskf.LastImuNs()) * 1e-9;
                if (d >= 0.0005 && d <= 0.08) dt = static_cast<float>(d);
            }

            if (is_new_imu) {
                float a_comp[3] = {src.accel_oxr[0], src.accel_oxr[1], src.accel_oxr[2]};
                float g_comp[3] = {src.gyro_oxr[0], src.gyro_oxr[1], src.gyro_oxr[2]};
                // Apply factory scale calibration in IMU/OXR frame (isotropic scale <= 1%)
                rig_.ctrl_imu[h].ApplyAccel(a_comp);
                rig_.ctrl_imu[h].ApplyGyro(g_comp);
                hs.eskf.PredictImu(
                    {g_comp[0], g_comp[1], g_comp[2]},
                    {a_comp[0], a_comp[1], a_comp[2]},
                    dt, host_ts_ns, head_yaw);
            }
        } else if (hs.eskf.ImuPackets() == 0) {
            hs.eskf.AlignYawToHead(head_yaw, true);
        }
    }
    return true;
}

void HvrControllerTracker::ExtractIrBlobs640x480(
    const uint8_t* img_row0, uint32_t stride_bytes, uint32_t height,
    std::vector<IrBlobObs2D>& out_blobs, uint8_t& out_max_luma) const {
    out_blobs.clear();
    out_max_luma = 0;
    const int H = static_cast<int>(std::min<uint32_t>(height, 480u));
    constexpr int W = 640;
    if (!img_row0 || H < 16 || stride_bytes < 640) return;

    if (visited_mask_.size() != static_cast<size_t>(W * 480)) {
        visited_mask_.resize(static_cast<size_t>(W * 480), 0);
    }
    std::memset(visited_mask_.data(), 0, static_cast<size_t>(W * H));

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

                    if (bfs_queue_.size() >= 320) continue;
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
                if (peak >= 70 && px_count <= 260 && bw <= 28 && bh <= 28 &&
                    (px_count >= 2 || peak >= 120) && sum_w > 1.0) {
                    out_blobs.push_back({
                        static_cast<float>(sum_wx / sum_w),
                        static_cast<float>(sum_wy / sum_w),
                        static_cast<float>(sum_w),
                        peak,
                        px_count
                    });
                    if (out_blobs.size() >= 64) break;
                }
            }
            if (out_blobs.size() >= 64) break;
        }
        if (out_blobs.size() >= 64) break;
    }

    alignas(32) uint8_t max_lanes[32]{};
    _mm256_store_si256(reinterpret_cast<__m256i*>(max_lanes), v_max);
    uint8_t m = 0;
    for (int i = 0; i < 32; ++i) if (max_lanes[i] > m) m = max_lanes[i];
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

    std::lock_guard<std::mutex> lock(mutex_);
    ir_frames_processed_++;

    ExtractIrBlobs640x480(raw_frame_1280x480, stride_bytes, height, blobs_l_, last_ir_max_l_);
    ExtractIrBlobs640x480(raw_frame_1280x480 + 640, stride_bytes, height, blobs_r_, last_ir_max_r_);
    last_ir_blobs_l_ = static_cast<uint32_t>(blobs_l_.size());
    last_ir_blobs_r_ = static_cast<uint32_t>(blobs_r_.size());

    const uint32_t total_blobs = last_ir_blobs_l_ + last_ir_blobs_r_;
    if ((!hands_[0].connected && !hands_[1].connected) || total_blobs == 0) {
        return total_blobs;
    }

    // 1. KB4 Fisheye Epipolar Stereo Triangulation for Initial 3D Cluster Seeding
    const float half_b = rig_.baseline_meters * 0.5f;
    const float toe_rad = rig_.stereo_toe_out_deg * kDegToRad;
    const HvrVec3 cam_pos_l{-half_b, 0.0f, 0.0f};
    const HvrVec3 cam_pos_r{+half_b, 0.0f, 0.0f};
    const HvrQuat q_l_to_head = QuatFromEulerRad(+toe_rad, 0.0f, 0.0f);
    const HvrQuat q_r_to_head = QuatFromEulerRad(-toe_rad, 0.0f, 0.0f);

    std::vector<HvrVec3> rays_l(blobs_l_.size());
    std::vector<HvrVec3> rays_r(blobs_r_.size());
    for (size_t i = 0; i < blobs_l_.size(); ++i) {
        rays_l[i] = Vec3Normalize(QuatRotateVec3(q_l_to_head, rig_.cam[0].UnprojectUnitRay(blobs_l_[i].u, blobs_l_[i].v, 1.0f)));
    }
    for (size_t j = 0; j < blobs_r_.size(); ++j) {
        rays_r[j] = Vec3Normalize(QuatRotateVec3(q_r_to_head, rig_.cam[1].UnprojectUnitRay(blobs_r_[j].u, blobs_r_[j].v, 1.0f)));
    }

    const HvrVec3 w0 = Vec3Sub(cam_pos_l, cam_pos_r);
    std::vector<StereoPairCand> cands;
    cands.reserve(blobs_l_.size() * 2);
    for (size_t i = 0; i < rays_l.size(); ++i) {
        float d = Vec3Dot(rays_l[i], w0);
        for (size_t j = 0; j < rays_r.size(); ++j) {
            float b = Vec3Dot(rays_l[i], rays_r[j]);
            float denom = 1.0f - b * b;
            if (denom < 1e-4f) continue;
            float e = Vec3Dot(rays_r[j], w0);
            float s = (b * e - d) / denom;
            float t = (e - b * d) / denom;
            if (s < 0.10f || s > 2.20f || t < 0.10f || t > 2.20f) continue;
            HvrVec3 pL = Vec3Add(cam_pos_l, Vec3Scale(rays_l[i], s));
            HvrVec3 pR = Vec3Add(cam_pos_r, Vec3Scale(rays_r[j], t));
            HvrVec3 mid = Vec3Scale(Vec3Add(pL, pR), 0.5f);
            if (mid.z >= -0.08f) continue;
            float skew = Vec3Length(Vec3Sub(pL, pR));
            if (skew <= 0.014f + 0.014f * (-mid.z)) {
                cands.push_back({static_cast<int>(i), static_cast<int>(j), skew, mid});
            }
        }
    }

    std::sort(cands.begin(), cands.end(), [](const StereoPairCand& a, const StereoPairCand& b) {
        return a.skew < b.skew;
    });

    std::vector<uint8_t> stereo_used_l(blobs_l_.size(), 0);
    std::vector<uint8_t> stereo_used_r(blobs_r_.size(), 0);
    std::vector<HvrVec3> stereo_pts;
    for (const auto& c : cands) {
        if (!stereo_used_l[static_cast<size_t>(c.idx_l)] && !stereo_used_r[static_cast<size_t>(c.idx_r)]) {
            stereo_used_l[static_cast<size_t>(c.idx_l)] = 1;
            stereo_used_r[static_cast<size_t>(c.idx_r)] = 1;
            stereo_pts.push_back(c.pt_head);
        }
    }

    // 2. 3D Spatial Clustering (ring diameter ~10.4cm -> 13.5cm linkage, >=3 points rejects glare)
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
        if (cl.pts.size() >= 3) {
            HvrVec3 sum{0.0f, 0.0f, 0.0f};
            for (const auto& p : cl.pts) sum = Vec3Add(sum, p);
            cl.centroid = Vec3Scale(sum, 1.0f / static_cast<float>(cl.pts.size()));
            std::vector<HvrVec3> clean;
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

    // 3. Assign Stereo Clusters to Left / Right Hands using ESKF Priors
    const HvrQuat q_head_norm = QuatNormalize(raw_head_pose.orientation);
    const HvrQuat q_head_inv = QuatConjugate(q_head_norm);
    HvrVec3 pred_head[2]{{-0.22f, -0.18f, -0.42f}, {+0.22f, -0.18f, -0.42f}};
    bool has_recent_opt[2]{false, false};
    for (int h = 0; h < 2; ++h) {
        if (hands_[h].connected && hands_[h].eskf.HasOpticalLock(host_ts_ns)) {
            pred_head[h] = QuatRotateVec3(q_head_inv, Vec3Sub(hands_[h].eskf.Position(), raw_head_pose.position));
            has_recent_opt[h] = true;
        }
    }

    int assigned_cluster[2]{-1, -1};
    auto eval_cost = [&](int h, int ci) -> float {
        const HvrVec3& c = clusters[static_cast<size_t>(ci)].centroid;
        float dist = Vec3Length(Vec3Sub(c, pred_head[h]));
        float side_pen = (!has_recent_opt[h] && ((h == 0 && c.x > 0.05f) || (h == 1 && c.x < -0.05f))) ? 0.35f : 0.0f;
        return dist + side_pen;
    };

    if (!clusters.empty()) {
        if (hands_[0].connected && hands_[1].connected) {
            float best_total = 1e9f;
            int nc = static_cast<int>(clusters.size());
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
                    } else cost += 0.65f;
                    if (c1 != -1) {
                        float d1 = eval_cost(1, c1);
                        if (has_recent_opt[1] && d1 > 0.55f) ok = false;
                        cost += d1;
                    } else cost += 0.65f;
                    if (ok && cost < best_total) {
                        best_total = cost;
                        assigned_cluster[0] = c0;
                        assigned_cluster[1] = c1;
                    }
                }
            }
        } else {
            int ah = hands_[0].connected ? 0 : 1;
            float best_d = 1e9f;
            for (int ci = 0; ci < static_cast<int>(clusters.size()); ++ci) {
                float d = eval_cost(ah, ci);
                if ((!has_recent_opt[ah] || d <= 0.65f) && d < best_d) {
                    best_d = d;
                    assigned_cluster[ah] = ci;
                }
            }
        }
    }

    // 4. Full 6DoF Rigid-Body 16-LED Direct 2D-Reprojection PnP + ESKF Fusion (Stereo + Monocular Wings!)
    std::vector<uint8_t> pnp_used_l(blobs_l_.size(), 0);
    std::vector<uint8_t> pnp_used_r(blobs_r_.size(), 0);

    for (int h = 0; h < 2; ++h) {
        if (!hands_[h].connected) continue;
        HandState& hs = hands_[h];
        HvrQuat prior_rot_head = QuatNormalize(QuatMultiply(q_head_inv, hs.eskf.Orientation()));

        // Determine initial 3D seed (stereo cluster centroid, or monocular outer-wing ray estimate)
        bool has_seed = false;
        HvrVec3 seed_pos_head = pred_head[h];

        if (assigned_cluster[h] >= 0) {
            const Cluster3D& cl = clusters[static_cast<size_t>(assigned_cluster[h])];
            HvrVec3 to_cam = Vec3Normalize(Vec3Scale(cl.centroid, -1.0f));
            HvrVec3 vis_sum{0.0f, 0.0f, 0.0f};
            int vis_cnt = 0;
            for (int k = 0; k < 16; ++k) {
                HvrVec3 lp{}, ln{};
                GetLedModelOxr(static_cast<uint8_t>(h), k, lp, ln);
                if (Vec3Dot(QuatRotateVec3(prior_rot_head, ln), to_cam) > -0.10f) {
                    vis_sum = Vec3Add(vis_sum, QuatRotateVec3(prior_rot_head, lp));
                    vis_cnt++;
                }
            }
            HvrVec3 vis_off = (vis_cnt > 0) ? Vec3Scale(vis_sum, 1.0f / static_cast<float>(vis_cnt)) : HvrVec3{0.0f, 0.015f, 0.006f};
            seed_pos_head = Vec3Sub(cl.centroid, vis_off);
            has_seed = true;
        } else {
            // Outer-wing monocular seed (Left hand -> Left cam, Right hand -> Right cam)
            const auto& blobs = (h == 0) ? blobs_l_ : blobs_r_;
            const auto& used = (h == 0) ? pnp_used_l : pnp_used_r;
            const auto& rays = (h == 0) ? rays_l : rays_r;
            const HvrVec3& cam_orig = (h == 0) ? cam_pos_l : cam_pos_r;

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
                if (grp.size() > best_grp.size()) best_grp = std::move(grp);
            }
            if (best_grp.size() >= 4) {
                HvrVec3 mean_ray{0.0f, 0.0f, 0.0f};
                for (int idx : best_grp) mean_ray = Vec3Add(mean_ray, rays[static_cast<size_t>(idx)]);
                mean_ray = Vec3Normalize(mean_ray);
                float sum_ang2 = 0.0f;
                for (int idx : best_grp) {
                    float ang = std::acos(std::clamp(Vec3Dot(rays[static_cast<size_t>(idx)], mean_ray), -1.0f, 1.0f));
                    sum_ang2 += ang * ang;
                }
                float rms_ang = std::sqrt(sum_ang2 / static_cast<float>(best_grp.size()));
                if (rms_ang > 0.015f) {
                    float est_dist = std::clamp(0.036f / rms_ang, 0.18f, 1.45f);
                    if (has_recent_opt[h]) {
                        est_dist = Vec3Length(Vec3Sub(pred_head[h], cam_orig)) * 0.65f + est_dist * 0.35f;
                    }
                    seed_pos_head = Vec3Add(cam_orig, Vec3Scale(mean_ray, est_dist));
                    has_seed = true;
                }
            }
        }

        if (!has_seed) continue;

        // Filter out blobs already consumed by the other hand
        std::vector<IrBlobObs2D> avail_l, avail_r;
        std::vector<size_t> map_l, map_r;
        for (size_t i = 0; i < blobs_l_.size(); ++i) {
            if (!pnp_used_l[i]) { avail_l.push_back(blobs_l_[i]); map_l.push_back(i); }
        }
        for (size_t i = 0; i < blobs_r_.size(); ++i) {
            if (!pnp_used_r[i]) { avail_r.push_back(blobs_r_[i]); map_r.push_back(i); }
        }
        std::vector<uint8_t> sub_used_l(avail_l.size(), 0);
        std::vector<uint8_t> sub_used_r(avail_r.size(), 0);

        bool allow_boot = !has_recent_opt[h] || !hs.eskf.IsOpticalYawLocked() || (hs.eskf.LastReprojRmsPx() > 2.2f);
        ControllerPnpResult pnp = SolveController6DoFPnP(
            static_cast<uint8_t>(h), rig_, seed_pos_head, prior_rot_head, q_head_norm,
            avail_l, avail_r, allow_boot, &sub_used_l, &sub_used_r);

        if (pnp.valid) {
            for (size_t i = 0; i < sub_used_l.size(); ++i) if (sub_used_l[i]) pnp_used_l[map_l[i]] = 1;
            for (size_t i = 0; i < sub_used_r.size(); ++i) if (sub_used_r[i]) pnp_used_r[map_r[i]] = 1;

            HvrVec3 pos_world = Vec3Add(raw_head_pose.position, QuatRotateVec3(q_head_norm, pnp.pos_head));
            HvrQuat rot_world = QuatNormalize(QuatMultiply(q_head_norm, pnp.rot_head));
            hs.eskf.UpdateOptical6DoF(
                pos_world, rot_world,
                enable_pnp_orientation_ && pnp.orientation_valid,
                pnp.is_stereo, pnp.matched_unique_leds, pnp.reproj_rms_px, host_ts_ns);
        } else if (assigned_cluster[h] >= 0) {
            // Safe centroid fallback when PnP didn't get enough clean correspondences
            HvrVec3 pos_world = Vec3Add(raw_head_pose.position, QuatRotateVec3(q_head_norm, seed_pos_head));
            hs.eskf.UpdateOptical6DoF(
                pos_world, hs.eskf.Orientation(), false, true,
                static_cast<uint32_t>(clusters[static_cast<size_t>(assigned_cluster[h])].pts.size()),
                4.5f, host_ts_ns);
        }
    }

    return total_blobs;
}

void HvrControllerTracker::AlignYawToHead(const HvrQuat& raw_head_orientation, bool force_all) {
    float head_yaw = QuatExtractYawRad(raw_head_orientation);
    std::lock_guard<std::mutex> lock(mutex_);
    for (int h = 0; h < 2; ++h) {
        if (hands_[h].connected) {
            hands_[h].eskf.AlignYawToHead(head_yaw, force_all);
        }
    }
}

HvrVec3 HvrControllerTracker::ComputeElbowFallbackWorldPos(
    uint8_t hand_index, const HvrPose& head_pose, const HvrQuat& ctrl_world_rot) {
    const float side = (hand_index == 0) ? -1.0f : 1.0f;
    float head_yaw = QuatExtractYawRad(head_pose.orientation);
    HvrQuat q_torso = QuatFromEulerRad(head_yaw, 0.0f, 0.0f);

    HvrVec3 elbow_local{side * 0.21f, -0.34f, -0.06f};
    HvrVec3 elbow_world = Vec3Add(head_pose.position, QuatRotateVec3(q_torso, elbow_local));

    HvrVec3 ctrl_fwd = QuatRotateVec3(ctrl_world_rot, {0.0f, 0.0f, -1.0f});
    elbow_world.y += std::clamp(ctrl_fwd.y * 0.14f, -0.06f, 0.14f);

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
    if (!hs.connected) return false;
    if (hs.last_packet_ns > 0 && now_ns > hs.last_packet_ns && (now_ns - hs.last_packet_ns) > 2500000000LL) return false;
    if (hs.last_rf_change_ns > 0 && now_ns > hs.last_rf_change_ns && (now_ns - hs.last_rf_change_ns) > 3500000000LL) return false;

    out_state.connected = 1;
    out_state.handedness = hand_index;
    out_state.battery_percent = hs.battery_percent;
    out_state.trigger = hs.trigger;
    out_state.grip = hs.grip;
    out_state.thumbstick_x = hs.thumbstick_x;
    out_state.thumbstick_y = hs.thumbstick_y;
    out_state.buttons_mask = hs.buttons_mask;

    HvrQuat ori = hs.eskf.Orientation();
    HvrVec3 elbow_pos = ComputeElbowFallbackWorldPos(hand_index, raw_head_pose, ori);
    HvrVec3 eskf_pos = hs.eskf.Position();
    float opt_weight = hs.eskf.ComputeOpticalBlend(now_ns);

    out_state.pose.orientation = ori;
    out_state.pose.position = {
        elbow_pos.x * (1.0f - opt_weight) + eskf_pos.x * opt_weight,
        elbow_pos.y * (1.0f - opt_weight) + eskf_pos.y * opt_weight,
        elbow_pos.z * (1.0f - opt_weight) + eskf_pos.z * opt_weight
    };
    out_state.pose.angular_velocity = hs.eskf.AngularVelocityLocal();
    out_state.pose.linear_velocity = Vec3Scale(hs.eskf.Velocity(), opt_weight * 0.45f);
    out_state.pose.timestamp_ns = (hs.eskf.LastImuNs() > 0) ? hs.eskf.LastImuNs() : hs.last_packet_ns;
    out_state.pose.valid_flags = HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID;
    if (hs.eskf.ImuPackets() > 0) out_state.pose.valid_flags |= HVR_POSE_ANG_VEL_VALID;
    if (opt_weight > 0.25f) out_state.pose.valid_flags |= HVR_POSE_LIN_VEL_VALID;
    return true;
}

void HvrControllerTracker::QueueHaptic(uint8_t hand_index, float amplitude, float duration_sec) {
    if (hand_index > 1) return;
    std::lock_guard<std::mutex> lock(mutex_);
    if (!haptics_enabled_) return;
    PendingHaptic& ph = haptics_[hand_index];
    ph.pending = true;
    ph.amplitude = std::clamp(amplitude * haptics_intensity_scale_, 0.0f, 1.0f);
    ph.duration_sec = std::clamp(duration_sec, 0.0f, 5.0f);
}

bool HvrControllerTracker::PopPendingHapticReport(int64_t now_ns, uint8_t out_64[64]) {
    if (!out_64) return false;
    std::lock_guard<std::mutex> lock(mutex_);
    if (!haptics_enabled_) return false;
    for (int h = 0; h < 2; ++h) {
        PendingHaptic& ph = haptics_[h];
        if (!ph.pending) continue;
        if (ph.amplitude > 0.01f && ph.last_sent_ns > 0 && (now_ns - ph.last_sent_ns) < 25000000LL) continue;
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
        const auto& hs = hands_[h];
        s.connected[h] = hs.connected;
        s.imu_active[h] = hs.connected && hs.eskf.ImuPackets() > 0 &&
                          now_ns >= hs.eskf.LastImuNs() &&
                          (now_ns - hs.eskf.LastImuNs()) < 1000000000LL;
        s.optical_6dof_active[h] = hs.connected && hs.eskf.HasOpticalLock(now_ns);
        s.battery_percent[h] = hs.battery_percent;
        s.low_battery[h] = hs.connected && hs.battery_percent > 0 && hs.battery_percent <= 15;
        s.matched_ir_leds[h] = s.optical_6dof_active[h] ? hs.eskf.LastMatchedLeds() : 0;
        s.pnp_reproj_rms_px[h] = s.optical_6dof_active[h] ? hs.eskf.LastReprojRmsPx() : 0.0f;
        s.imu_packets[h] = hs.eskf.ImuPackets();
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
