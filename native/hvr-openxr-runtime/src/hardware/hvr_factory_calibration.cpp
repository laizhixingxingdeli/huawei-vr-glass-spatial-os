#include "hvr_factory_calibration.h"
#include "../core/hvr_logger.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>

namespace hvr {

namespace {

HvrQuat QuatSlerpFast(const HvrQuat& a_in, const HvrQuat& b_in, float t) {
    HvrQuat a = QuatNormalize(a_in);
    HvrQuat b = QuatNormalize(b_in);
    float dot = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
    if (dot < 0.0f) {
        dot = -dot;
        b = {-b.x, -b.y, -b.z, -b.w};
    }
    if (dot > 0.9995f) {
        return QuatNormalize({
            a.x + t * (b.x - a.x),
            a.y + t * (b.y - a.y),
            a.z + t * (b.z - a.z),
            a.w + t * (b.w - a.w)
        });
    }
    float theta = std::acos(std::clamp(dot, -1.0f, 1.0f));
    float sin_t = std::sin(theta);
    float wa = std::sin((1.0f - t) * theta) / sin_t;
    float wb = std::sin(t * theta) / sin_t;
    return QuatNormalize({
        wa * a.x + wb * b.x,
        wa * a.y + wb * b.y,
        wa * a.z + wb * b.z,
        wa * a.w + wb * b.w
    });
}

bool ReadTextFileShared(const std::string& path, std::string& out) {
    out.clear();
    if (path.empty()) return false;
    std::wstring wp = Utf8ToWideSmart(path);
    if (wp.empty()) return false;
    HANDLE hf = CreateFileW(
        wp.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hf == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(hf, &sz) || sz.QuadPart <= 0 || sz.QuadPart > 1024 * 1024) {
        CloseHandle(hf);
        return false;
    }
    out.resize(static_cast<size_t>(sz.QuadPart));
    DWORD got = 0;
    BOOL ok = ReadFile(hf, out.data(), static_cast<DWORD>(sz.QuadPart), &got, nullptr);
    CloseHandle(hf);
    if (!ok) { out.clear(); return false; }
    out.resize(got);
    return true;
}

bool ExtractJsonFloat(const std::string& text, const char* key, float& out) {
    std::string pat = std::string("\"") + key + "\"";
    size_t pos = text.find(pat);
    if (pos == std::string::npos) return false;
    pos = text.find(':', pos + pat.size());
    if (pos == std::string::npos) return false;
    ++pos;
    while (pos < text.size() && std::isspace(static_cast<unsigned char>(text[pos]))) ++pos;
    char* endp = nullptr;
    float v = std::strtof(text.c_str() + pos, &endp);
    if (!endp || endp == text.c_str() + pos || !std::isfinite(v)) return false;
    out = v;
    return true;
}

bool ExtractJsonFloatArray(const std::string& text, const char* key, float* dst, size_t count) {
    std::string pat = std::string("\"") + key + "\"";
    size_t pos = text.find(pat);
    if (pos == std::string::npos) return false;
    pos = text.find('[', pos + pat.size());
    if (pos == std::string::npos) return false;
    size_t end_br = text.find(']', pos + 1);
    if (end_br == std::string::npos) return false;

    std::vector<float> vals;
    const char* cur = text.c_str() + pos + 1;
    const char* lim = text.c_str() + end_br;
    while (cur < lim && vals.size() < count) {
        while (cur < lim && (*cur == ' ' || *cur == '\t' || *cur == ',' || *cur == ';' || *cur == '\r' || *cur == '\n')) {
            ++cur;
        }
        if (cur >= lim) break;
        char* endp = nullptr;
        float v = std::strtof(cur, &endp);
        if (!endp || endp == cur || !std::isfinite(v)) break;
        vals.push_back(v);
        cur = endp;
    }
    if (vals.size() != count) return false;
    for (size_t i = 0; i < count; ++i) dst[i] = vals[i];
    return true;
}

} // namespace

bool Kb4CameraModel::IsMonotonic(float max_theta_rad) const {
    if (!use_kb4) return true;
    constexpr int kSteps = 32;
    float prev_td = -1.0f;
    for (int i = 0; i <= kSteps; ++i) {
        float th = (max_theta_rad * static_cast<float>(i)) / static_cast<float>(kSteps);
        float t2 = th * th;
        float td = th * (1.0f + t2 * (k[0] + t2 * (k[1] + t2 * (k[2] + t2 * k[3]))));
        float dtd = 1.0f + t2 * (3.0f * k[0] + t2 * (5.0f * k[1] + t2 * (7.0f * k[2] + t2 * 9.0f * k[3])));
        if (!std::isfinite(td) || !std::isfinite(dtd) || dtd < 0.08f || td < prev_td) {
            return false;
        }
        prev_td = td;
    }
    return true;
}

bool Kb4CameraModel::Project(const HvrVec3& pt_cam_xr, float& out_u, float& out_v, float res_scale) const {
    if (pt_cam_xr.z >= -0.05f) return false;
    const float sfx = fx * res_scale;
    const float sfy = fy * res_scale;
    const float scx = cx * res_scale;
    const float scy = cy * res_scale;
    const float max_w = 640.0f * res_scale;
    const float max_h = 480.0f * res_scale;

    float depth = -pt_cam_xr.z;
    float xn = pt_cam_xr.x / depth;
    float yn = pt_cam_xr.y / depth;
    float r = std::sqrt(xn * xn + yn * yn);
    float scale = 1.0f;
    if (r > 1e-6f) {
        float theta = std::atan(r);
        if (theta > 1.38f) return false;
        float td = theta;
        if (use_kb4) {
            float t2 = theta * theta;
            td = theta * (1.0f + t2 * (k[0] + t2 * (k[1] + t2 * (k[2] + t2 * k[3]))));
        }
        scale = td / r;
    }
    out_u = scx + sfx * (xn * scale);
    out_v = scy - sfy * (yn * scale);
    return (out_u >= 2.0f && out_u <= max_w - 3.0f && out_v >= 2.0f && out_v <= max_h - 3.0f);
}

bool Kb4CameraModel::ProjectWithJacobian(
    const HvrVec3& pt_cam_xr,
    float& out_u,
    float& out_v,
    float out_du_dp[3],
    float out_dv_dp[3],
    float res_scale) const {
    if (!Project(pt_cam_xr, out_u, out_v, res_scale)) return false;

    const float sfx = fx * res_scale;
    const float sfy = fy * res_scale;
    const float x = pt_cam_xr.x;
    const float y = pt_cam_xr.y;
    const float d = -pt_cam_xr.z; // positive depth
    const float inv_d = 1.0f / d;
    const float xn = x * inv_d;
    const float yn = y * inv_d;
    const float r2 = xn * xn + yn * yn;
    const float r = std::sqrt(r2);

    // Compute d(mx, my) / d(xn, yn) where mx = xn * td/r, my = yn * td/r
    float dmx_dxn = 1.0f, dmx_dyn = 0.0f;
    float dmy_dxn = 0.0f, dmy_dyn = 1.0f;
    if (r > 1e-4f) {
        float th = std::atan(r);
        float t2 = th * th;
        float td = th;
        float dtd_dth = 1.0f;
        if (use_kb4) {
            td = th * (1.0f + t2 * (k[0] + t2 * (k[1] + t2 * (k[2] + t2 * k[3]))));
            dtd_dth = 1.0f + t2 * (3.0f * k[0] + t2 * (5.0f * k[1] + t2 * (7.0f * k[2] + t2 * 9.0f * k[3])));
        }
        float dth_dr = 1.0f / (1.0f + r2);
        float dtd_dr = dtd_dth * dth_dr;
        float s = td / r;
        float ds_dr_over_r = (dtd_dr * r - td) / (r2 * r);

        dmx_dxn = s + xn * xn * ds_dr_over_r;
        dmx_dyn = xn * yn * ds_dr_over_r;
        dmy_dxn = dmx_dyn;
        dmy_dyn = s + yn * yn * ds_dr_over_r;
    }

    // dxn/dp = [1/d, 0, x/d^2], dyn/dp = [0, 1/d, y/d^2] (since d = -pz -> dd/dpz = -1)
    float dxn_dp[3] = {inv_d, 0.0f, xn * inv_d};
    float dyn_dp[3] = {0.0f, inv_d, yn * inv_d};

    for (int i = 0; i < 3; ++i) {
        out_du_dp[i] =  sfx * (dmx_dxn * dxn_dp[i] + dmx_dyn * dyn_dp[i]);
        out_dv_dp[i] = -sfy * (dmy_dxn * dxn_dp[i] + dmy_dyn * dyn_dp[i]);
    }
    return true;
}

HvrVec3 Kb4CameraModel::UnprojectPlaneRay(float u, float v, float res_scale) const {
    const float sfx = fx * res_scale;
    const float sfy = fy * res_scale;
    const float scx = cx * res_scale;
    const float scy = cy * res_scale;
    float mx = (u - scx) / sfx;
    float my = (scy - v) / sfy;
    float rd = std::sqrt(mx * mx + my * my);
    if (rd < 1e-6f) {
        return {0.0f, 0.0f, -1.0f};
    }

    // Solve theta_d(theta) = rd via 5 Newton-Raphson iterations (<1e-7 rad accuracy)
    float theta = std::min(rd, 1.32f);
    if (use_kb4) {
        for (int it = 0; it < 5; ++it) {
            float t2 = theta * theta;
            float f = theta * (1.0f + t2 * (k[0] + t2 * (k[1] + t2 * (k[2] + t2 * k[3])))) - rd;
            float df = 1.0f + t2 * (3.0f * k[0] + t2 * (5.0f * k[1] + t2 * (7.0f * k[2] + t2 * 9.0f * k[3])));
            if (df < 0.05f) break;
            float step = f / df;
            theta = std::clamp(theta - step, 0.0f, 1.36f);
            if (std::fabs(step) < 1e-6f) break;
        }
    }
    theta = std::min(theta, 1.34f);
    float s = std::tan(theta) / rd;
    return {mx * s, my * s, -1.0f};
}

HvrVec3 Kb4CameraModel::UnprojectUnitRay(float u, float v, float res_scale) const {
    HvrVec3 p = UnprojectPlaneRay(u, v, res_scale);
    float len = Vec3Length(p);
    return (len > 1e-6f) ? Vec3Scale(p, 1.0f / len) : HvrVec3{0.0f, 0.0f, -1.0f};
}

void ImuFactoryCompensator::ApplyGyro(float g[3]) const {
    if (!enabled) return;
    float x = (g[0] - gyro_bias[0]) * gyro_scale[0];
    float y = (g[1] - gyro_bias[1]) * gyro_scale[1];
    float z = (g[2] - gyro_bias[2]) * gyro_scale[2];
    g[0] = x + gyro_misalign[0] * y + gyro_misalign[1] * z;
    g[1] = y + gyro_misalign[2] * z;
    g[2] = z;
}

void ImuFactoryCompensator::ApplyAccel(float a[3]) const {
    if (!enabled) return;
    float x = (a[0] - accel_bias[0]) * accel_scale[0];
    float y = (a[1] - accel_bias[1]) * accel_scale[1];
    float z = (a[2] - accel_bias[2]) * accel_scale[2];
    a[0] = x + accel_misalign[0] * y + accel_misalign[1] * z;
    a[1] = y + accel_misalign[2] * z;
    a[2] = z;
}

StereoRigCalibration StereoRigCalibration::MakeParCg012Default() {
    StereoRigCalibration c{};
    // Cam0 (Left 640x480) verified factory IMX600 + fisheye KB4 intrinsics
    c.cam[0].fx = 235.6933f;
    c.cam[0].fy = 235.7249f;
    c.cam[0].cx = 319.5595f;
    c.cam[0].cy = 246.0510f;
    c.cam[0].k[0] =  0.246199f;
    c.cam[0].k[1] = -0.198493f;
    c.cam[0].k[2] =  0.075743f;
    c.cam[0].k[3] = -0.012601f;
    c.cam[0].use_kb4 = true;

    // Cam1 (Right 640x480) verified intrinsics + monotonic KB4 (fixing Huawei default XML k1 typo)
    c.cam[1].fx = 234.2281f;
    c.cam[1].fy = 234.2281f;
    c.cam[1].cx = 320.0301f;
    c.cam[1].cy = 242.2163f;
    c.cam[1].k[0] =  0.246199f;
    c.cam[1].k[1] = -0.185948f;
    c.cam[1].k[2] =  0.066250f;
    c.cam[1].k[3] = -0.010274f;
    c.cam[1].use_kb4 = true;

    c.baseline_meters = 0.12436f;
    c.stereo_toe_out_deg = 21.5f;
    c.hmd_delay_cam_to_imu_sec = -0.029865f;
    c.ctrl_delay_cam_to_imu_sec = -0.032000f;

    // Par-CG012 factory HMD IMU linear compensation (scale + accel bias; gyro bias handled online too)
    c.hmd_imu.enabled = true;
    c.hmd_imu.gyro_bias[0] = -0.003290f;
    c.hmd_imu.gyro_bias[1] = -0.008782f;
    c.hmd_imu.gyro_bias[2] =  0.005958f;
    c.hmd_imu.gyro_scale[0] = 1.011239f;
    c.hmd_imu.gyro_scale[1] = 0.996610f;
    c.hmd_imu.gyro_scale[2] = 0.996922f;
    c.hmd_imu.gyro_misalign[0] = -0.000462f;
    c.hmd_imu.gyro_misalign[1] = -0.007396f;
    c.hmd_imu.gyro_misalign[2] = -0.009409f;
    c.hmd_imu.accel_bias[0] = -0.238046f;
    c.hmd_imu.accel_bias[1] =  0.038089f;
    c.hmd_imu.accel_bias[2] = -0.071799f;
    c.hmd_imu.accel_scale[0] = 0.999567f;
    c.hmd_imu.accel_scale[1] = 1.002731f;
    c.hmd_imu.accel_scale[2] = 1.003578f;

    // Par-CG012 Left/Right Controller factory IMU scale/misalignment (bias auto-estimated online in ESKF)
    c.ctrl_imu[0].enabled = true;
    c.ctrl_imu[0].gyro_scale[0] = 1.000052f;
    c.ctrl_imu[0].gyro_scale[1] = 1.001241f;
    c.ctrl_imu[0].gyro_scale[2] = 1.001162f;
    c.ctrl_imu[0].accel_scale[0] = 0.996156f;
    c.ctrl_imu[0].accel_scale[1] = 0.992792f;
    c.ctrl_imu[0].accel_scale[2] = 0.993863f;

    c.ctrl_imu[1].enabled = true;
    c.ctrl_imu[1].gyro_scale[0] = 0.998644f;
    c.ctrl_imu[1].gyro_scale[1] = 1.002011f;
    c.ctrl_imu[1].gyro_scale[2] = 0.996628f;
    c.ctrl_imu[1].accel_scale[0] = 1.000003f;
    c.ctrl_imu[1].accel_scale[1] = 0.989936f;
    c.ctrl_imu[1].accel_scale[2] = 0.998762f;

    c.source = "default_kb4";
    return c;
}

bool StereoRigCalibration::LoadFromJsonFile(const std::string& json_path) {
    std::string text;
    if (!ReadTextFileShared(json_path, text)) return false;

    float intr[4]{};
    if (ExtractJsonFloatArray(text, "left_intrinsics_fx_fy_cx_cy", intr, 4)) {
        cam[0].fx = intr[0]; cam[0].fy = intr[1]; cam[0].cx = intr[2]; cam[0].cy = intr[3];
    }
    if (ExtractJsonFloatArray(text, "right_intrinsics_fx_fy_cx_cy", intr, 4)) {
        cam[1].fx = intr[0]; cam[1].fy = intr[1]; cam[1].cx = intr[2]; cam[1].cy = intr[3];
    }

    float kb[4]{};
    if (ExtractJsonFloatArray(text, "left_distortion_kb4", kb, 4)) {
        Kb4CameraModel cand = cam[0];
        std::memcpy(cand.k, kb, sizeof(kb));
        cand.use_kb4 = true;
        if (cand.IsMonotonic()) {
            cam[0] = cand;
        }
    }
    if (ExtractJsonFloatArray(text, "right_distortion_kb4", kb, 4)) {
        Kb4CameraModel cand = cam[1];
        std::memcpy(cand.k, kb, sizeof(kb));
        cand.use_kb4 = true;
        if (cand.IsMonotonic()) {
            cam[1] = cand;
        } else {
            // Auto-heal known corrupted Huawei XML right k1 by mirroring left lens KB4 curve
            std::memcpy(cam[1].k, cam[0].k, sizeof(cam[0].k));
            cam[1].use_kb4 = cam[0].use_kb4;
            HVR_LOG_WARN("Calib", "Right KB4 distortion non-monotonic; auto-healed from verified left fisheye curve");
        }
    }

    ExtractJsonFloat(text, "delay_cam_to_imu_sec", hmd_delay_cam_to_imu_sec);
    ExtractJsonFloat(text, "controller_delay_cam_to_imu_sec", ctrl_delay_cam_to_imu_sec);
    ExtractJsonFloat(text, "baseline_meters", baseline_meters);
    ExtractJsonFloat(text, "stereo_toe_out_deg", stereo_toe_out_deg);

    float vec3[3]{};
    if (ExtractJsonFloatArray(text, "gyro_bias_rad_s", vec3, 3)) {
        std::memcpy(hmd_imu.gyro_bias, vec3, sizeof(vec3));
    }
    if (ExtractJsonFloatArray(text, "accel_bias_m_s2", vec3, 3)) {
        std::memcpy(hmd_imu.accel_bias, vec3, sizeof(vec3));
    }

    source = "json_kb4";
    HVR_LOG_INFO("Calib", "Loaded Par-CG012 KB4 calibration '%s' (L=%.1f,%.1f R=%.1f,%.1f delay=%.1fms)",
                 json_path.c_str(), cam[0].fx, cam[0].cy, cam[1].fx, cam[1].cy, hmd_delay_cam_to_imu_sec * 1000.0f);
    return true;
}

void StereoRigCalibration::BuildFlashHashQueryReport(uint8_t target, uint8_t out_64[64]) {
    if (!out_64) return;
    std::memset(out_64, 0, 64);
    uint8_t dst = 0x81; // 0 = HMD/Camera
    if (target == 1) dst = 0x83;      // Left Controller
    else if (target == 2) dst = 0x82; // Right Controller
    out_64[0] = 0x02;
    out_64[1] = dst;
    out_64[2] = 0x80;
    out_64[3] = 0x00;
    out_64[4] = 0x05;
    out_64[5] = 0x2A; // Onboard calibration flash hash command
}

bool StereoRigCalibration::ParseFlashHashResponse(
    const uint8_t* data, size_t len, uint8_t& out_target, std::string& out_hex_hash) {
    out_hex_hash.clear();
    if (!data || len < 65) return false;
    // Sub-packet at [44..48]: 80 <src> <len_hi> <len_lo> 2A ... followed by SHA-256 hash starting at [49]
    if (data[48] != 0x2A) return false;
    uint8_t src = data[45];
    if (src == 0x81) out_target = 0;
    else if (src == 0x83) out_target = 1;
    else if (src == 0x82) out_target = 2;
    else out_target = 0;

    bool any_nonzero = false;
    char buf[72]{};
    for (int i = 0; i < 16; ++i) { // First 16 bytes (128-bit fingerprint)
        uint8_t b = data[49 + i];
        if (b != 0) any_nonzero = true;
        std::snprintf(buf + i * 2, 3, "%02X", static_cast<unsigned>(b));
    }
    if (!any_nonzero) return false;
    out_hex_hash = buf;
    return true;
}

void PoseRingBuffer::Reset() {
    std::lock_guard<std::mutex> lock(mutex_);
    head_ = 0;
    count_ = 0;
}

void PoseRingBuffer::Push(int64_t timestamp_ns, const HvrPose& pose) {
    if (timestamp_ns <= 0) return;
    std::lock_guard<std::mutex> lock(mutex_);
    ring_[head_] = {timestamp_ns, pose};
    head_ = (head_ + 1) % kCapacity;
    if (count_ < kCapacity) count_++;
}

bool PoseRingBuffer::SampleAt(int64_t target_ts_ns, HvrPose& out_pose) const {
    std::lock_guard<std::mutex> lock(mutex_);
    if (count_ == 0) return false;

    const size_t newest_idx = (head_ + kCapacity - 1) % kCapacity;
    const size_t oldest_idx = (count_ == kCapacity) ? head_ : 0;

    if (target_ts_ns >= ring_[newest_idx].ts_ns) {
        out_pose = ring_[newest_idx].pose;
        return true;
    }
    if (target_ts_ns <= ring_[oldest_idx].ts_ns) {
        out_pose = ring_[oldest_idx].pose;
        return true;
    }

    // Walk backward from newest (usually target_ts_ns is only ~30ms = 30 samples back!)
    size_t cur = newest_idx;
    for (size_t step = 1; step < count_; ++step) {
        size_t prev = (cur + kCapacity - 1) % kCapacity;
        if (ring_[prev].ts_ns <= target_ts_ns && target_ts_ns <= ring_[cur].ts_ns) {
            int64_t span = ring_[cur].ts_ns - ring_[prev].ts_ns;
            float t = (span > 0)
                ? std::clamp(static_cast<float>(static_cast<double>(target_ts_ns - ring_[prev].ts_ns) / static_cast<double>(span)), 0.0f, 1.0f)
                : 0.0f;
            const HvrPose& a = ring_[prev].pose;
            const HvrPose& b = ring_[cur].pose;
            out_pose = a;
            out_pose.orientation = QuatSlerpFast(a.orientation, b.orientation, t);
            out_pose.position = {
                a.position.x + t * (b.position.x - a.position.x),
                a.position.y + t * (b.position.y - a.position.y),
                a.position.z + t * (b.position.z - a.position.z)
            };
            out_pose.linear_velocity = {
                a.linear_velocity.x + t * (b.linear_velocity.x - a.linear_velocity.x),
                a.linear_velocity.y + t * (b.linear_velocity.y - a.linear_velocity.y),
                a.linear_velocity.z + t * (b.linear_velocity.z - a.linear_velocity.z)
            };
            out_pose.angular_velocity = {
                a.angular_velocity.x + t * (b.angular_velocity.x - a.angular_velocity.x),
                a.angular_velocity.y + t * (b.angular_velocity.y - a.angular_velocity.y),
                a.angular_velocity.z + t * (b.angular_velocity.z - a.angular_velocity.z)
            };
            out_pose.timestamp_ns = target_ts_ns;
            return true;
        }
        cur = prev;
    }

    out_pose = ring_[newest_idx].pose;
    return true;
}

} // namespace hvr
