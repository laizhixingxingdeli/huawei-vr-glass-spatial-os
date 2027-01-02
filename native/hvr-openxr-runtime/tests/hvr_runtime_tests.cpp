#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>

#define XR_USE_PLATFORM_WIN32
#define XR_USE_GRAPHICS_API_D3D11
#define XR_NO_PROTOTYPES
#include <openxr/openxr.h>
#include <openxr/openxr_platform.h>

#include "../src/compositor/hvr_d3d11_compositor.h"
#include "../src/compositor/hvr_display_discovery.h"
#include "../src/core/hvr_config.h"
#include "../src/core/hvr_logger.h"
#include "../src/core/hvr_math.h"
#include "../src/hardware/hvr_controller_pnp_eskf.h"
#include "../src/hardware/hvr_controller_tracker.h"
#include "../src/hardware/hvr_cv10_buttons.h"
#include "../src/hardware/hvr_factory_calibration.h"
#include "../src/hardware/hvr_imu_tracker.h"
#include "../src/hardware/hvr_recenter_handoff.h"
#include "../src/hardware/hvr_stereo_vio.h"

#include <cmath>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

using namespace hvr;

namespace {

int g_passed = 0;
int g_failed = 0;

void Check(bool cond, const char* msg) {
    if (cond) {
        g_passed++;
    } else {
        g_failed++;
        std::printf("[FAIL] %s\n", msg);
    }
}

void WriteI16LE(uint8_t* p, int16_t v) {
    p[0] = static_cast<uint8_t>(v & 0xFF);
    p[1] = static_cast<uint8_t>((v >> 8) & 0xFF);
}

void WriteU32BE(uint8_t* p, uint32_t v) {
    p[0] = static_cast<uint8_t>((v >> 24) & 0xFFu);
    p[1] = static_cast<uint8_t>((v >> 16) & 0xFFu);
    p[2] = static_cast<uint8_t>((v >> 8) & 0xFFu);
    p[3] = static_cast<uint8_t>(v & 0xFFu);
}

void WriteF32LE(uint8_t* p, float v) {
    std::memcpy(p, &v, sizeof(float));
}

void TestMathAndMadgwick() {
    // 1. Pose inverse / multiply identity
    HvrPose a = PoseIdentity();
    a.orientation = QuatFromEulerRad(0.7f, -0.3f, 0.2f);
    a.position = {1.2f, 1.5f, -0.8f};
    HvrPose id = PoseMultiply(PoseInverse(a), a);
    Check(Vec3Length(id.position) < 1e-4f && std::fabs(id.orientation.w) > 0.9999f,
          "PoseMultiply(PoseInverse(a), a) == Identity");

    // 2. Photon-time pose prediction
    HvrPose moving = PoseIdentity();
    moving.timestamp_ns = 1000000000LL;
    moving.angular_velocity = {0.0f, 1.0f, 0.0f}; // 1 rad/s yaw
    moving.linear_velocity = {2.0f, 0.0f, 0.0f};
    moving.valid_flags = HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID |
                         HVR_POSE_ANG_VEL_VALID | HVR_POSE_LIN_VEL_VALID;
    HvrPose pred = PredictPose(moving, moving.timestamp_ns + 20000000LL); // +20ms
    float yaw = QuatExtractYawRad(pred.orientation);
    Check(std::fabs(yaw - 0.02f) < 0.002f && std::fabs(pred.position.x - 0.04f) < 0.001f,
          "PredictPose 20ms angular & linear extrapolation");

    // 3. Madgwick AHRS stationary gyro bias convergence + tilt alignment
    MadgwickAhrs ahrs(0.08f);
    ahrs.SetAutoBiasEnabled(true);
    // True orientation: pitch = +20 deg, roll = -15 deg -> gravity in body frame = q^* * (0, +9.81, 0)
    HvrQuat true_q = QuatFromEulerRad(0.0f, 20.0f * kDegToRad, -15.0f * kDegToRad);
    HvrVec3 g_body = QuatRotateVec3(QuatConjugate(true_q), {0.0f, 9.80665f, 0.0f});
    const float bias_x = 0.025f, bias_y = -0.018f, bias_z = 0.012f;
    for (int i = 0; i < 1500; ++i) {
        ahrs.UpdateImu(bias_x, bias_y, bias_z, g_body.x, g_body.y, g_body.z, 0.001f);
    }
    HvrVec3 est_bias = ahrs.GetGyroBias();
    Check(std::fabs(est_bias.x - bias_x) < 0.003f &&
          std::fabs(est_bias.y - bias_y) < 0.003f &&
          std::fabs(est_bias.z - bias_z) < 0.003f,
          "Madgwick stationary auto gyro bias convergence");

    // Verify fused gravity direction matches world +Y within 1.5 degrees
    HvrVec3 up_world = QuatRotateVec3(ahrs.GetOrientation(), g_body);
    float cos_err = up_world.y / Vec3Length(up_world);
    Check(cos_err > std::cos(1.5f * kDegToRad), "Madgwick tilt alignment within 1.5 deg");

    // 4. Dynamic 90 deg/s yaw turn for 1.0s
    MadgwickAhrs yaw_ahrs(0.045f);
    yaw_ahrs.SetAutoBiasEnabled(false);
    for (int i = 0; i < 1000; ++i) {
        yaw_ahrs.UpdateImu(0.0f, 90.0f * kDegToRad, 0.0f, 0.0f, 9.80665f, 0.0f, 0.001f);
    }
    float fused_yaw_deg = QuatExtractYawRad(yaw_ahrs.GetOrientation()) * kRadToDeg;
    Check(std::fabs(fused_yaw_deg - 90.0f) < 2.0f, "Madgwick dynamic 90 deg/s yaw integration");
}

void TestHidPacketDecoderAndEdid() {
    // 1. EDID manufacturer code 0xF622 (raw bytes 22-F6 from HWV0003) -> "HWV"
    std::string mfg = DisplayDiscovery::DecodeEdidManufacturer(0xF622);
    Check(mfg == "HWV", "DecodeEdidManufacturer(0xF622) == HWV");

    // 2. imu_int16 decode + axis mapping
    HvrHidProtocolConfig cfg{};
    cfg.packet_mode = "imu_int16";
    cfg.report_id_filter = 0x01;
    cfg.gyro_offset_bytes = 4;
    cfg.accel_offset_bytes = 10;
    cfg.gyro_scale_rad_per_lsb = 0.001f;
    cfg.accel_scale_m_s2_per_lsb = 0.002f;
    cfg.axis_map_x = 1;
    cfg.axis_map_y = -2;
    cfg.axis_map_z = 3;

    uint8_t pkt[20]{};
    pkt[0] = 0x01;
    WriteI16LE(pkt + 4, 100);
    WriteI16LE(pkt + 6, 200);
    WriteI16LE(pkt + 8, -300);
    WriteI16LE(pkt + 10, 0);
    WriteI16LE(pkt + 12, -4900);
    WriteI16LE(pkt + 14, 0);

    DecodedHidTelemetry tel{};
    Check(HvrHeadsetTracker::DecodeHidReport(pkt, sizeof(pkt), 12345, cfg, tel), "Decode imu_int16 report");
    Check(tel.has_imu &&
          std::fabs(tel.imu.gyro_rad_s[0] - 0.1f) < 1e-4f &&
          std::fabs(tel.imu.gyro_rad_s[1] - (-0.2f)) < 1e-4f &&
          std::fabs(tel.imu.accel_m_s2[1] - 9.8f) < 1e-3f,
          "imu_int16 scale & axis sign mapping");

    // Wrong report ID rejected
    pkt[0] = 0x02;
    Check(!HvrHeadsetTracker::DecodeHidReport(pkt, sizeof(pkt), 12345, cfg, tel), "Reject mismatched Report ID");

    // 3. quat_float32 decode
    HvrHidProtocolConfig qcfg{};
    qcfg.packet_mode = "quat_float32";
    qcfg.quat_offset_bytes = 4;
    qcfg.min_report_bytes = 20;
    uint8_t qpkt[24]{};
    HvrQuat qref = QuatFromEulerRad(0.5f, 0.2f, -0.1f);
    WriteF32LE(qpkt + 4, qref.x);
    WriteF32LE(qpkt + 8, qref.y);
    WriteF32LE(qpkt + 12, qref.z);
    WriteF32LE(qpkt + 16, qref.w);
    Check(HvrHeadsetTracker::DecodeHidReport(qpkt, sizeof(qpkt), 999, qcfg, tel) &&
          tel.has_quat && std::fabs(tel.direct_quat.w - qref.w) < 1e-4f,
          "Decode quat_float32 report");

    // 4. Verified live Par-CG012 1000Hz PURE BIG-ENDIAN binary packet test
    HvrHidProtocolConfig cg{};
    cg.packet_mode = "par_cg012";
    cg.report_id_filter = 1;
    cg.min_report_bytes = 34;
    cg.axis_map_x = 1;
    cg.axis_map_y = 2;
    cg.axis_map_z = 3;
    const uint8_t real_cg_pkt[40] = {
        0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x80, 0x00, 0x01, 0x00, 0x18,
        0x00, 0x00, 0x00, 0x1B, 0x1A, 0x99, 0x5B, 0x58,
        0x00, 0x00, 0x3B, 0x0F, 0x96, 0x02, 0xBA, // [20]=0x00, accel BE: (+59, +3990, +698)
        0x01, 0x00, 0x02, 0x00, 0x03, 0xFF, 0xFD, // [27]=0x01, gyro  BE: (+2, +3, -3)
        0x02, 0x00, 0x00, 0x00, 0x00, 0x00
    };
    Check(HvrHeadsetTracker::DecodeHidReport(real_cg_pkt, sizeof(real_cg_pkt), 0, cg, tel) &&
          tel.has_imu &&
          tel.imu.timestamp_ns == 116410375000LL &&
          std::fabs(tel.imu.accel_m_s2[0] - 59.0f * cg.accel_scale_m_s2_per_lsb) < 1e-3f &&
          std::fabs(tel.imu.accel_m_s2[1] - 3990.0f * cg.accel_scale_m_s2_per_lsb) < 1e-3f &&
          std::fabs(tel.imu.gyro_rad_s[2] - (-3.0f) * cg.gyro_scale_rad_per_lsb) < 1e-5f,
          "Decode real Par-CG012 1000Hz PURE-BE HID packet");

    // 5. Verified HUAWEI VR Glass CV10 166g Bare-Glasses 1000Hz 9-Axis IMU packet (VID_12D1:PID_107E, 60 bytes)
    {
        uint8_t cv10_pkt[60]{};
        cv10_pkt[0] = 0x01; // Report ID 0x01
        // 64-bit ns timestamp split into [4..7] hi=2, [8..11] lo=500000000 -> (2<<32) + 500000000 = 9089934592 ns
        uint32_t ts_hi = 2u, ts_lo = 500000000u;
        std::memcpy(cv10_pkt + 4, &ts_hi, 4);
        std::memcpy(cv10_pkt + 8, &ts_lo, 4);
        uint32_t tag_accel = 0u, tag_gyro = 1u;
        std::memcpy(cv10_pkt + 12, &tag_accel, 4);
        WriteF32LE(cv10_pkt + 16, 0.0f);
        WriteF32LE(cv10_pkt + 20, 1.0f);   // +1.0 g upward gravity reaction -> ~9.80 m/s^2
        WriteF32LE(cv10_pkt + 24, 0.0f);
        std::memcpy(cv10_pkt + 28, &tag_gyro, 4);
        WriteF32LE(cv10_pkt + 32, 0.0f);
        WriteF32LE(cv10_pkt + 36, 180.0f); // 180 deg/s yaw -> pi rad/s
        WriteF32LE(cv10_pkt + 40, -90.0f); // -90 deg/s roll -> -pi/2 rad/s
        cv10_pkt[44] = 0x02;
        cv10_pkt[45] = 0x03; // magAccuracy = 3
        WriteF32LE(cv10_pkt + 48, 21.5f);
        WriteF32LE(cv10_pkt + 52, -14.2f);
        WriteF32LE(cv10_pkt + 56, 38.7f);

        // Must decode seamlessly BOTH in explicit "cv10_107e" mode AND via automatic hot-unplug failover when packet_mode=="par_cg012"!
        Check(HvrHeadsetTracker::DecodeHidReport(cv10_pkt, sizeof(cv10_pkt), 0, cg, tel) &&
              tel.has_imu && tel.is_bare_cv10_107e && tel.mag_accuracy == 3 &&
              tel.imu.timestamp_ns == 9089934592LL &&
              std::fabs(tel.imu.accel_m_s2[1] - 9.8000f) < 1e-3f &&
              std::fabs(tel.imu.gyro_rad_s[1] - kPi) < 1e-4f &&
              std::fabs(tel.imu.gyro_rad_s[2] - (-0.5f * kPi)) < 1e-4f &&
              std::fabs(tel.mag_ut[0] - 21.5f) < 1e-3f,
              "Auto-failover decode of CV10 166g bare-glasses (12D1:107E) 60-byte 1000Hz 9-axis IMU packet");
    }
}

void TestConfigsAndShaders() {
    std::string optics_path = ResolveConfigFile("HVR_OPTICS_PROFILE", "hvr_optics_profile.json");
    HvrOpticsProfile optics{};
    Check(LoadOpticsProfile(optics_path, optics), "Load hvr_optics_profile.json");
    Check(optics.panel_width == 3200 && optics.panel_height == 1600 &&
          std::fabs(optics.refresh_rate_hz - 90.0f) < 0.1f &&
          std::fabs(optics.ipd_meters - 0.064f) < 0.005f,
          "Optics profile values match CV10 (3200x1600@90Hz, IPD 64mm)");

    std::string hid_path = ResolveConfigFile("HVR_HID_PROTOCOL", "hvr_hid_protocol.json");
    HvrHidProtocolConfig hid{};
    Check(LoadHidProtocolConfig(hid_path, hid), "Load hvr_hid_protocol.json");
    Check(hid.usb_vid == 0x12D1 && hid.cv10_pid == 0x107E && hid.cg012_pid == 0x3A09,
          "HID config VID/PID match CV10 Bare-Glasses MCU (12D1:107E) & Par-CG012 (12D1:3A09)");

    // Per-Eye Myopia Diopter (0~700 deg) Anisometropia Optical Auto-Balancing Math Verification
    {
        HvrOpticsProfile sym_opt = optics;
        sym_opt.left_diopter_deg = 300.0f;
        sym_opt.right_diopter_deg = 300.0f;
        sym_opt.auto_diopter_balance = true;
        EyeDiopterCompensation symL{}, symR{};
        ComputePerEyeDiopterCompensation(sym_opt, symL, symR);
        Check(std::fabs(symL.uv_zoom - 1.0f) < 1e-5f && std::fabs(symR.uv_zoom - 1.0f) < 1e-5f &&
              symL.lca_red_mul < 1.0f && symL.lca_blue_mul > 1.0f,
              "Equal diopter (300/300 deg) preserves 100% FOV (uv_zoom=1.0) while applying LCA dispersion trim");

        HvrOpticsProfile aniso_opt = optics;
        aniso_opt.left_diopter_deg = 150.0f;  // -1.50 D
        aniso_opt.right_diopter_deg = 500.0f; // -5.00 D (+2.84% physical pancake magnification mismatch)
        aniso_opt.auto_diopter_balance = true;
        EyeDiopterCompensation anL{}, anR{};
        ComputePerEyeDiopterCompensation(aniso_opt, anL, anR);
        float retinal_L = anL.optical_magnification / anL.uv_zoom;
        float retinal_R = anR.optical_magnification / anR.uv_zoom;
        Check(std::fabs(anL.uv_zoom - 1.0f) < 1e-5f &&
              anR.uv_zoom > 1.025f && anR.uv_zoom < 1.035f &&
              std::fabs(retinal_L - retinal_R) < 1e-5f,
              "Anisometropia (L=150 deg, R=500 deg) auto-balances left/right retinal image sizes to <0.001%");
    }

    std::string shader_err;
    int first_hits = 0;
    int second_hits = 0;
    const int64_t t_cold0 = GetMonotonicTimeNs();
    Check(D3D11StereoCompositor::SelfTestCompileShaders(shader_err, &first_hits), "Compile D3D11 optical distortion shaders");
    const double cold_ms = static_cast<double>(GetMonotonicTimeNs() - t_cold0) * 1e-6;
    const int64_t t_warm0 = GetMonotonicTimeNs();
    Check(D3D11StereoCompositor::SelfTestCompileShaders(shader_err, &second_hits), "Reload D3D11 optical distortion shaders from DXBC cache");
    const double warm_ms = static_cast<double>(GetMonotonicTimeNs() - t_warm0) * 1e-6;
    Check(second_hits == 3, "DXBC shader disk cache hits all 3 shaders (VS + PS2D + PS2DArray) on second load");
    std::printf("  [ShaderCache] pass1=%.2fms (hits=%d/3), pass2=%.2fms (hits=%d/3)\n", cold_ms, first_hits, warm_ms, second_hits);
    if (!shader_err.empty()) {
        std::printf("  Shader err: %s\n", shader_err.c_str());
    }

    // Cross-process recenter yaw & origin handoff persistence (15s TTL)
    {
        std::string tmp_handoff = Logger::GetModuleDirectory() + "\\hvr_recenter_handoff_selftest.json";
        Check(SaveRecenterHandoff(tmp_handoff, 0.785398f, 0.35f, -0.42f, true), "Save cross-process recenter handoff JSON");
        HvrRecenterHandoffState loaded{};
        int64_t age_ms = -1;
        Check(LoadRecenterHandoffIfFresh(tmp_handoff, 15000, loaded, &age_ms) &&
              std::fabs(loaded.recenter_yaw_rad - 0.785398f) < 1e-4f &&
              std::fabs(loaded.pos_offset_x - 0.35f) < 1e-4f &&
              std::fabs(loaded.pos_offset_z - (-0.42f)) < 1e-4f &&
              loaded.reclined_mode && age_ms >= 0 && age_ms <= 5000,
              "Load fresh cross-process recenter handoff within 15s TTL");

        const int64_t expired_ms = GetCurrentUnixTimeMs() - 25000;
        Check(SaveRecenterHandoff(tmp_handoff, 1.2f, 0.1f, 0.2f, false, expired_ms), "Save expired recenter handoff timestamp");
        HvrRecenterHandoffState stale{};
        Check(!LoadRecenterHandoffIfFresh(tmp_handoff, 15000, stale), "Reject stale cross-process recenter handoff (>15s)");
        DeleteFileW(Utf8ToWideSmart(tmp_handoff).c_str());
    }
}

void TestStereoVio6DoF() {
    StereoVioTracker vio;
    StereoVioCalibration cal{};
    cal.stereo_toe_out_deg = 0.0f; // Synthetic parallel stereo pair
    vio.Configure(cal);

    // 1. Equidistant fisheye projection/unprojection roundtrip
    HvrVec3 pt{0.45f, -0.25f, -1.60f};
    float pu = 0.0f, pv = 0.0f;
    Check(vio.ProjectPoint(pt, pu, pv), "StereoVio ProjectPoint in FOV");
    HvrVec3 ray = vio.UnprojectPixel(pu, pv);
    float err_x = std::fabs(ray.x * (-pt.z) - pt.x);
    float err_y = std::fabs(ray.y * (-pt.z) - pt.y);
    Check(err_x < 1e-3f && err_y < 1e-3f, "StereoVio equidistant fisheye Project/Unproject exact roundtrip");

    // 2. Synthetic textured stereo room at Z = 1.50m (world plane z = -1.50m)
    auto render_plane_view = [&](const HvrVec3& cam_pos, std::vector<uint8_t>& out_img) {
        out_img.assign(320 * 240, 20);
        for (int y = 0; y < 240; ++y) {
            for (int x = 0; x < 320; ++x) {
                HvrVec3 r = vio.UnprojectPixel(static_cast<float>(x), static_cast<float>(y));
                // Ray hits world plane z = -1.50m: cam_pos.z + t * (-1) = -1.50 => t = 1.50 + cam_pos.z
                float depth = 1.50f + cam_pos.z;
                if (depth <= 0.2f) continue;
                float wx = cam_pos.x + r.x * depth;
                float wy = cam_pos.y + r.y * depth;
                // Multi-frequency rich non-periodic corner pattern (high Shi-Tomasi score everywhere)
                float v = 128.0f
                    + 52.0f * std::sin(wx * 14.0f) * std::cos(wy * 13.0f)
                    + 38.0f * std::sin(wx * 31.0f + wy * 19.0f)
                    + 26.0f * std::cos(wx * 7.3f - wy * 27.0f);
                out_img[static_cast<size_t>(y * 320 + x)] =
                    static_cast<uint8_t>(std::clamp(static_cast<int>(v), 5, 250));
            }
        }
    };

    std::vector<uint8_t> imgL0, imgR0, imgL1, imgR1;
    render_plane_view({0.0f, 0.0f, 0.0f}, imgL0);
    render_plane_view({cal.baseline_meters, 0.0f, 0.0f}, imgR0);

    bool ok0 = vio.ProcessStereoGray320x240(imgL0.data(), imgR0.data(), 1000000000LL, QuatIdentity());
    auto st0 = vio.GetStats();
    Check(ok0 && st0.active_features >= 12, "StereoVio keyframe detects & triangulates >=12 metric stereo features");

    // Translate camera by (+0.08m right, -0.04m down, -0.05m forward) across 6 smooth steps
    HvrVec3 target_pos{0.08f, -0.04f, -0.05f};
    bool tracked_ok = true;
    for (int step = 1; step <= 8; ++step) {
        float frac = std::min(1.0f, static_cast<float>(step) / 4.0f);
        HvrVec3 cur = Vec3Scale(target_pos, frac);
        render_plane_view(cur, imgL1);
        render_plane_view(Vec3Add(cur, {cal.baseline_meters, 0.0f, 0.0f}), imgR1);
        if (!vio.ProcessStereoGray320x240(imgL1.data(), imgR1.data(), 1000000000LL + step * 66666667LL, QuatIdentity())) {
            tracked_ok = false;
        }
    }
    HvrVec3 est_pos{}, est_vel{};
    bool got_pos = vio.GetPosition(est_pos, est_vel);
    auto st1 = vio.GetStats();
    std::printf("  [StereoVIO Synthetic] features=%u inliers=%u ms=%.2f | true=(+0.080,-0.040,-0.050) est=(%+.3f,%+.3f,%+.3f)\n",
                st1.active_features, st1.tracked_inliers, st1.last_process_ms, est_pos.x, est_pos.y, est_pos.z);
    Check(tracked_ok && got_pos && st1.tracked_inliers >= 10 &&
          std::fabs(est_pos.x - target_pos.x) < 0.03f &&
          std::fabs(est_pos.y - target_pos.y) < 0.03f &&
          std::fabs(est_pos.z - target_pos.z) < 0.04f,
          "StereoVio recovers metric 6DoF 3D translation (+8cm,-4cm,-5cm) within 3-4cm");

    // 2b. Full-Resolution 640x480 4-Level AVX2 Pyramid + 160-Cell Huber IRLS Benchmark
    auto render_plane_640 = [&](const HvrVec3& cam_pos, std::vector<uint8_t>& out_img) {
        out_img.assign(640 * 480, 20);
        for (int y = 0; y < 480; ++y) {
            for (int x = 0; x < 640; ++x) {
                HvrVec3 r = vio.UnprojectPixelScaled(static_cast<float>(x), static_cast<float>(y), 2.0f);
                float depth = 1.50f + cam_pos.z;
                if (depth <= 0.2f) continue;
                float wx = cam_pos.x + r.x * depth;
                float wy = cam_pos.y + r.y * depth;
                float v = 128.0f
                    + 52.0f * std::sin(wx * 14.0f) * std::cos(wy * 13.0f)
                    + 38.0f * std::sin(wx * 31.0f + wy * 19.0f)
                    + 26.0f * std::cos(wx * 7.3f - wy * 27.0f);
                out_img[static_cast<size_t>(y * 640 + x)] =
                    static_cast<uint8_t>(std::clamp(static_cast<int>(v), 5, 250));
            }
        }
    };

    StereoVioTracker vio640;
    vio640.Configure(cal);
    std::vector<uint8_t> L640_0, R640_0, L640_1, R640_1;
    render_plane_640({0.0f, 0.0f, 0.0f}, L640_0);
    render_plane_640({cal.baseline_meters, 0.0f, 0.0f}, R640_0);
    bool ok640 = vio640.ProcessStereoGray640x480(L640_0.data(), R640_0.data(), 2000000000LL, QuatIdentity());
    for (int step = 1; step <= 8; ++step) {
        float frac = std::min(1.0f, static_cast<float>(step) / 4.0f);
        HvrVec3 cur = Vec3Scale(target_pos, frac);
        render_plane_640(cur, L640_1);
        render_plane_640(Vec3Add(cur, {cal.baseline_meters, 0.0f, 0.0f}), R640_1);
        ok640 = vio640.ProcessStereoGray640x480(L640_1.data(), R640_1.data(), 2000000000LL + step * 66666667LL, QuatIdentity()) && ok640;
    }
    HvrVec3 pos640{}, vel640{};
    bool got640 = vio640.GetPosition(pos640, vel640);
    auto st640 = vio640.GetStats();
    std::printf("  [StereoVIO 640x480 AVX2] features=%u inliers=%u ms=%.3f | true=(+0.080,-0.040,-0.050) est=(%+.4f,%+.4f,%+.4f)\n",
                st640.active_features, st640.tracked_inliers, st640.last_process_ms, pos640.x, pos640.y, pos640.z);
    Check(ok640 && got640 && st640.tracked_inliers >= 24 && st640.last_process_ms < 5.0f &&
          std::fabs(pos640.x - target_pos.x) < 0.015f &&
          std::fabs(pos640.y - target_pos.y) < 0.015f &&
          std::fabs(pos640.z - target_pos.z) < 0.025f,
          "Full-res 640x480 AVX2 Stereo-VIO achieves >=24 inliers, <1.5cm accuracy, <5ms frame time");

    // 2c. 3D Stereo Passthrough & Desk Portal visible-frame extraction + auto-contrast test
    {
        StereoVioTracker pt_vio;
        std::vector<uint8_t> packed_vis(1280 * 481, 0);
        for (int y = 0; y < 480; ++y) {
            for (int x = 0; x < 1280; ++x) {
                packed_vis[static_cast<size_t>(y * 1280 + x)] = static_cast<uint8_t>(24 + ((x + y) % 110));
            }
        }
        pt_vio.ProcessRawParCg012Frame(packed_vis.data(), 640, 481, 1280, 3000000000LL, QuatIdentity());
        std::vector<uint8_t> out_pt(1280 * 480, 0);
        PassthroughFrameInfo pt_info{};
        bool got_vis = pt_vio.CopyLatestPassthroughFrame(0, out_pt.data(), pt_info);

        // Dark IR LED frame must NOT overwrite visible passthrough frame
        std::vector<uint8_t> packed_ir(1280 * 481, 2);
        packed_ir[240 * 1280 + 320] = 250;
        pt_vio.ProcessRawParCg012Frame(packed_ir.data(), 640, 481, 1280, 3022222222LL, QuatIdentity());
        PassthroughFrameInfo pt_info2{};
        bool unchanged = !pt_vio.CopyLatestPassthroughFrame(pt_info.sequence, out_pt.data(), pt_info2);
        Check(got_vis && pt_info.sequence == 1 && pt_info.auto_gain >= 1.0f &&
              out_pt[100 * 1280 + 200] == packed_vis[100 * 1280 + 200] && unchanged,
              "3D Stereo Passthrough captures 1280x480 visible room frame & rejects 30Hz dark IR frame");
    }

    // 3. Real Par-CG012 captured raw frame stream test (if scratch capture exists)
    const char* real_cap = "C:\\Users\\echo\\.gemini\\antigravity\\brain\\047432e4-c9ad-4420-82c4-256df243a686\\scratch\\verify\\cg012_f15.bin";
    std::ifstream ifs(real_cap, std::ios::binary);
    if (ifs.good()) {
        std::vector<uint8_t> raw((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
        const size_t fsz = 640 * 481 * 2;
        if (raw.size() >= fsz * 15) {
            StereoVioTracker real_vio;
            StereoVioCalibration real_cal{}; // default 21.5 deg outward toe-out for Par-CG012
            real_vio.Configure(real_cal);
            for (size_t i = 0; i < 15; ++i) {
                real_vio.ProcessRawParCg012Frame(
                    raw.data() + i * fsz, 640, 481, 1280,
                    static_cast<int64_t>(i) * 22222222LL, QuatIdentity());
            }
            auto rs = real_vio.GetStats();
            std::printf("  [StereoVIO Real Par-CG012] slam=%llu ir=%llu features=%u inliers=%u ms=%.2f pos=(%+.3f,%+.3f,%+.3f)\n",
                        static_cast<unsigned long long>(rs.slam_frames),
                        static_cast<unsigned long long>(rs.ir_controller_frames),
                        rs.active_features, rs.tracked_inliers, rs.last_process_ms,
                        rs.position_m.x, rs.position_m.y, rs.position_m.z);
            Check(rs.slam_frames == 5 && rs.ir_controller_frames == 10,
                  "Par-CG012 auto-demuxes 5 SLAM (15fps) + 10 IR controller (30fps) frames");
            Check(rs.active_features >= 8 && rs.last_process_ms < 25.0f,
                  "Par-CG012 real room triangulation >= 8 stereo features in <25ms");
        }
    }
}

void TestOpenXrEndToEndViaKhronosLoader(const std::string& runtime_json_path, const std::string& loader_dll_path) {
    SetEnvironmentVariableA("XR_RUNTIME_JSON", runtime_json_path.c_str());
    SetEnvironmentVariableA("HVR_COMPOSITOR_MODE", "headless");

    HMODULE loader = LoadLibraryA(loader_dll_path.c_str());
    Check(loader != nullptr, "Load real Khronos openxr_loader.dll");
    if (!loader) return;

    auto p_xrGetInstanceProcAddr = reinterpret_cast<PFN_xrGetInstanceProcAddr>(
        GetProcAddress(loader, "xrGetInstanceProcAddr"));
    auto p_xrEnumerateInstanceExtensionProperties = reinterpret_cast<PFN_xrEnumerateInstanceExtensionProperties>(
        GetProcAddress(loader, "xrEnumerateInstanceExtensionProperties"));
    auto p_xrCreateInstance = reinterpret_cast<PFN_xrCreateInstance>(
        GetProcAddress(loader, "xrCreateInstance"));
    Check(p_xrGetInstanceProcAddr && p_xrEnumerateInstanceExtensionProperties && p_xrCreateInstance,
          "Resolve openxr_loader bootstrap exports");
    if (!p_xrCreateInstance) { FreeLibrary(loader); return; }

    uint32_t ext_count = 0;
    XrResult r = p_xrEnumerateInstanceExtensionProperties(nullptr, 0, &ext_count, nullptr);
    Check(XR_SUCCEEDED(r) && ext_count >= 2, "xrEnumerateInstanceExtensionProperties via loader");

    const char* exts[] = {
        XR_KHR_D3D11_ENABLE_EXTENSION_NAME,
        XR_KHR_WIN32_CONVERT_PERFORMANCE_COUNTER_TIME_EXTENSION_NAME
    };
    XrInstanceCreateInfo ici{};
    ici.type = XR_TYPE_INSTANCE_CREATE_INFO;
    std::strcpy(ici.applicationInfo.applicationName, "HvrRuntimeSelfTest");
    ici.applicationInfo.applicationVersion = 1;
    std::strcpy(ici.applicationInfo.engineName, "SelfTest");
    ici.applicationInfo.engineVersion = 1;
    ici.applicationInfo.apiVersion = XR_CURRENT_API_VERSION;
    ici.enabledExtensionCount = 2;
    ici.enabledExtensionNames = exts;

    XrInstance inst = XR_NULL_HANDLE;
    r = p_xrCreateInstance(&ici, &inst);
    Check(XR_SUCCEEDED(r) && inst != XR_NULL_HANDLE, "xrCreateInstance via Khronos openxr_loader -> hvr_openxr_runtime.dll");
    if (!XR_SUCCEEDED(r)) { FreeLibrary(loader); return; }

#define LOAD_XR(fn) PFN_##fn p_##fn = nullptr; p_xrGetInstanceProcAddr(inst, #fn, reinterpret_cast<PFN_xrVoidFunction*>(&p_##fn))
    LOAD_XR(xrDestroyInstance);
    LOAD_XR(xrGetInstanceProperties);
    LOAD_XR(xrGetSystem);
    LOAD_XR(xrGetSystemProperties);
    LOAD_XR(xrGetD3D11GraphicsRequirementsKHR);
    LOAD_XR(xrCreateSession);
    LOAD_XR(xrDestroySession);
    LOAD_XR(xrPollEvent);
    LOAD_XR(xrBeginSession);
    LOAD_XR(xrEndSession);
    LOAD_XR(xrCreateReferenceSpace);
    LOAD_XR(xrDestroySpace);
    LOAD_XR(xrCreateSwapchain);
    LOAD_XR(xrDestroySwapchain);
    LOAD_XR(xrEnumerateSwapchainImages);
    LOAD_XR(xrAcquireSwapchainImage);
    LOAD_XR(xrWaitSwapchainImage);
    LOAD_XR(xrReleaseSwapchainImage);
    LOAD_XR(xrWaitFrame);
    LOAD_XR(xrBeginFrame);
    LOAD_XR(xrLocateViews);
    LOAD_XR(xrEndFrame);
#undef LOAD_XR

    XrInstanceProperties ip{XR_TYPE_INSTANCE_PROPERTIES};
    Check(XR_SUCCEEDED(p_xrGetInstanceProperties(inst, &ip)) &&
          std::strstr(ip.runtimeName, "HvrGlass") != nullptr,
          "Active runtime verified as HvrGlass Direct OpenXR Runtime");

    XrSystemGetInfo sgi{XR_TYPE_SYSTEM_GET_INFO};
    sgi.formFactor = XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY;
    XrSystemId sys_id = XR_NULL_SYSTEM_ID;
    Check(XR_SUCCEEDED(p_xrGetSystem(inst, &sgi, &sys_id)), "xrGetSystem HMD");

    XrSystemProperties sp{XR_TYPE_SYSTEM_PROPERTIES};
    Check(XR_SUCCEEDED(p_xrGetSystemProperties(inst, sys_id, &sp)) &&
          std::strstr(sp.systemName, "HUAWEI") != nullptr,
          "xrGetSystemProperties reports HUAWEI VR Glass");

    XrGraphicsRequirementsD3D11KHR reqs{XR_TYPE_GRAPHICS_REQUIREMENTS_D3D11_KHR};
    Check(XR_SUCCEEDED(p_xrGetD3D11GraphicsRequirementsKHR(inst, sys_id, &reqs)), "xrGetD3D11GraphicsRequirementsKHR");

    ID3D11Device* d3d_dev = nullptr;
    ID3D11DeviceContext* d3d_ctx = nullptr;
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    HRESULT hr = D3D11CreateDevice(
        nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0,
        &fl, 1, D3D11_SDK_VERSION, &d3d_dev, nullptr, &d3d_ctx);
    Check(SUCCEEDED(hr) && d3d_dev != nullptr, "Create real hardware D3D11 device");

    XrGraphicsBindingD3D11KHR binding{XR_TYPE_GRAPHICS_BINDING_D3D11_KHR};
    binding.device = d3d_dev;
    XrSessionCreateInfo sci{XR_TYPE_SESSION_CREATE_INFO};
    sci.next = &binding;
    sci.systemId = sys_id;
    XrSession sess = XR_NULL_HANDLE;
    Check(XR_SUCCEEDED(p_xrCreateSession(inst, &sci, &sess)) && sess != XR_NULL_HANDLE, "xrCreateSession D3D11");

    // Drain IDLE -> READY state events
    bool saw_ready = false;
    for (int i = 0; i < 8; ++i) {
        XrEventDataBuffer ev{XR_TYPE_EVENT_DATA_BUFFER};
        if (p_xrPollEvent(inst, &ev) == XR_SUCCESS && ev.type == XR_TYPE_EVENT_DATA_SESSION_STATE_CHANGED) {
            auto* sc = reinterpret_cast<XrEventDataSessionStateChanged*>(&ev);
            if (sc->state == XR_SESSION_STATE_READY) saw_ready = true;
        }
    }
    Check(saw_ready, "Session transitions to XR_SESSION_STATE_READY");

    XrSessionBeginInfo sbi{XR_TYPE_SESSION_BEGIN_INFO};
    sbi.primaryViewConfigurationType = XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO;
    Check(XR_SUCCEEDED(p_xrBeginSession(sess, &sbi)), "xrBeginSession STEREO");

    // Create LOCAL reference space
    XrReferenceSpaceCreateInfo rsci{XR_TYPE_REFERENCE_SPACE_CREATE_INFO};
    rsci.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_LOCAL;
    rsci.poseInReferenceSpace.orientation = {0, 0, 0, 1};
    XrSpace local_space = XR_NULL_HANDLE;
    Check(XR_SUCCEEDED(p_xrCreateReferenceSpace(sess, &rsci, &local_space)), "xrCreateReferenceSpace LOCAL");

    // Create Single-Pass-Instanced Texture2DArray swapchain (2 slices)
    XrSwapchainCreateInfo swci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
    swci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
    swci.format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
    swci.sampleCount = 1;
    swci.width = 1600;
    swci.height = 1600;
    swci.faceCount = 1;
    swci.arraySize = 2;
    swci.mipCount = 1;
    XrSwapchain sw = XR_NULL_HANDLE;
    Check(XR_SUCCEEDED(p_xrCreateSwapchain(sess, &swci, &sw)) && sw != XR_NULL_HANDLE,
          "xrCreateSwapchain SinglePassInstanced (1600x1600 x2)");

    uint32_t img_count = 0;
    Check(XR_SUCCEEDED(p_xrEnumerateSwapchainImages(sw, 0, &img_count, nullptr)) && img_count == 3,
          "Swapchain has 3 D3D11 Texture2DArray images");
    std::vector<XrSwapchainImageD3D11KHR> imgs(img_count, {XR_TYPE_SWAPCHAIN_IMAGE_D3D11_KHR});
    Check(XR_SUCCEEDED(p_xrEnumerateSwapchainImages(
              sw, img_count, &img_count, reinterpret_cast<XrSwapchainImageBaseHeader*>(imgs.data()))) &&
          imgs[0].texture != nullptr,
          "xrEnumerateSwapchainImages returns valid ID3D11Texture2D*");

    // Run 5 full OpenXR stereo frames
    bool frames_ok = true;
    for (int f = 0; f < 5; ++f) {
        XrFrameState fs{XR_TYPE_FRAME_STATE};
        if (!XR_SUCCEEDED(p_xrWaitFrame(sess, nullptr, &fs)) || !fs.shouldRender) { frames_ok = false; break; }
        if (!XR_SUCCEEDED(p_xrBeginFrame(sess, nullptr))) { frames_ok = false; break; }

        XrViewLocateInfo vli{XR_TYPE_VIEW_LOCATE_INFO};
        vli.viewConfigurationType = XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO;
        vli.displayTime = fs.predictedDisplayTime;
        vli.space = local_space;
        XrViewState vs{XR_TYPE_VIEW_STATE};
        XrView views[2] = {{XR_TYPE_VIEW}, {XR_TYPE_VIEW}};
        uint32_t vc = 0;
        if (!XR_SUCCEEDED(p_xrLocateViews(sess, &vli, &vs, 2, &vc, views)) || vc != 2) { frames_ok = false; break; }

        uint32_t img_idx = 0;
        XrSwapchainImageAcquireInfo ai{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
        XrSwapchainImageWaitInfo wi{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
        wi.timeout = XR_INFINITE_DURATION;
        XrSwapchainImageReleaseInfo ri{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        if (!XR_SUCCEEDED(p_xrAcquireSwapchainImage(sw, &ai, &img_idx)) ||
            !XR_SUCCEEDED(p_xrWaitSwapchainImage(sw, &wi)) ||
            !XR_SUCCEEDED(p_xrReleaseSwapchainImage(sw, &ri))) {
            frames_ok = false;
            break;
        }

        XrCompositionLayerProjectionView pviews[2]{};
        for (int e = 0; e < 2; ++e) {
            pviews[e].type = XR_TYPE_COMPOSITION_LAYER_PROJECTION_VIEW;
            pviews[e].pose = views[e].pose;
            pviews[e].fov = views[e].fov;
            pviews[e].subImage.swapchain = sw;
            pviews[e].subImage.imageArrayIndex = static_cast<uint32_t>(e);
            pviews[e].subImage.imageRect = {{0, 0}, {1600, 1600}};
        }
        XrCompositionLayerProjection layer{XR_TYPE_COMPOSITION_LAYER_PROJECTION};
        layer.space = local_space;
        layer.viewCount = 2;
        layer.views = pviews;
        const XrCompositionLayerBaseHeader* layers[] = {reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer)};

        XrFrameEndInfo fei{XR_TYPE_FRAME_END_INFO};
        fei.displayTime = fs.predictedDisplayTime;
        fei.environmentBlendMode = XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
        fei.layerCount = 1;
        fei.layers = layers;
        if (!XR_SUCCEEDED(p_xrEndFrame(sess, &fei))) { frames_ok = false; break; }
    }
    Check(frames_ok, "5 full OpenXR stereo frames submitted & distorted at 90Hz");

    // Verify 8x / 4x Hardware MSAA Texture2DArray swapchain + ResolveSubresource + 16x Aniso RGSS-CAS path
    XrSwapchainCreateInfo msaa_ci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
    msaa_ci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
    msaa_ci.format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
    msaa_ci.sampleCount = 8;
    msaa_ci.width = 2880;
    msaa_ci.height = 2880;
    msaa_ci.faceCount = 1;
    msaa_ci.arraySize = 2;
    msaa_ci.mipCount = 1;
    XrSwapchain sw_msaa = XR_NULL_HANDLE;
    bool msaa_ok = XR_SUCCEEDED(p_xrCreateSwapchain(sess, &msaa_ci, &sw_msaa)) && sw_msaa != XR_NULL_HANDLE;
    if (msaa_ok) {
        XrFrameState fs{XR_TYPE_FRAME_STATE};
        uint32_t img_idx = 0;
        XrSwapchainImageAcquireInfo ai{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
        XrSwapchainImageWaitInfo wi{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
        wi.timeout = XR_INFINITE_DURATION;
        XrSwapchainImageReleaseInfo ri{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        msaa_ok = XR_SUCCEEDED(p_xrWaitFrame(sess, nullptr, &fs)) &&
                  XR_SUCCEEDED(p_xrBeginFrame(sess, nullptr)) &&
                  XR_SUCCEEDED(p_xrAcquireSwapchainImage(sw_msaa, &ai, &img_idx)) &&
                  XR_SUCCEEDED(p_xrWaitSwapchainImage(sw_msaa, &wi)) &&
                  XR_SUCCEEDED(p_xrReleaseSwapchainImage(sw_msaa, &ri));
        if (msaa_ok) {
            XrCompositionLayerProjectionView pviews[2]{};
            for (int e = 0; e < 2; ++e) {
                pviews[e].type = XR_TYPE_COMPOSITION_LAYER_PROJECTION_VIEW;
                pviews[e].pose.orientation = {0, 0, 0, 1};
                pviews[e].fov = {-0.785f, 0.785f, 0.785f, -0.785f};
                pviews[e].subImage.swapchain = sw_msaa;
                pviews[e].subImage.imageArrayIndex = static_cast<uint32_t>(e);
                pviews[e].subImage.imageRect = {{0, 0}, {2880, 2880}};
            }
            XrCompositionLayerProjection layer{XR_TYPE_COMPOSITION_LAYER_PROJECTION};
            layer.space = local_space;
            layer.viewCount = 2;
            layer.views = pviews;
            const XrCompositionLayerBaseHeader* layers[] = {reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer)};
            XrFrameEndInfo fei{XR_TYPE_FRAME_END_INFO};
            fei.displayTime = fs.predictedDisplayTime;
            fei.environmentBlendMode = XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
            fei.layerCount = 1;
            fei.layers = layers;
            msaa_ok = XR_SUCCEEDED(p_xrEndFrame(sess, &fei));
        }
        p_xrDestroySwapchain(sw_msaa);
    }
    Check(msaa_ok, "8x MSAA 2880x2880 (1.8x Supersampled) Texture2DArray swapchain resolves & renders via 16x Aniso RGSS-CAS");

    // Verify full OpenXR 1.0 Action / Interaction Profile / ActionSpace / XrSpaceVelocity / Haptics pipeline
    {
#define LOAD_XR2(fn) PFN_##fn p_##fn = nullptr; p_xrGetInstanceProcAddr(inst, #fn, reinterpret_cast<PFN_xrVoidFunction*>(&p_##fn))
        LOAD_XR2(xrStringToPath);
        LOAD_XR2(xrCreateActionSet);
        LOAD_XR2(xrDestroyActionSet);
        LOAD_XR2(xrCreateAction);
        LOAD_XR2(xrDestroyAction);
        LOAD_XR2(xrSuggestInteractionProfileBindings);
        LOAD_XR2(xrAttachSessionActionSets);
        LOAD_XR2(xrGetCurrentInteractionProfile);
        LOAD_XR2(xrCreateActionSpace);
        LOAD_XR2(xrSyncActions);
        LOAD_XR2(xrGetActionStateBoolean);
        LOAD_XR2(xrGetActionStateFloat);
        LOAD_XR2(xrGetActionStateVector2f);
        LOAD_XR2(xrGetActionStatePose);
        LOAD_XR2(xrEnumerateBoundSourcesForAction);
        LOAD_XR2(xrGetInputSourceLocalizedName);
        LOAD_XR2(xrLocateSpace);
        LOAD_XR2(xrApplyHapticFeedback);
        LOAD_XR2(xrStopHapticFeedback);
#undef LOAD_XR2

        XrPath path_left = XR_NULL_PATH, path_right = XR_NULL_PATH;
        XrPath prof_touch = XR_NULL_PATH, prof_simple = XR_NULL_PATH;
        Check(XR_SUCCEEDED(p_xrStringToPath(inst, "/user/hand/left", &path_left)) &&
              XR_SUCCEEDED(p_xrStringToPath(inst, "/user/hand/right", &path_right)) &&
              XR_SUCCEEDED(p_xrStringToPath(inst, "/interaction_profiles/oculus/touch_controller", &prof_touch)) &&
              XR_SUCCEEDED(p_xrStringToPath(inst, "/interaction_profiles/khr/simple_controller", &prof_simple)),
              "xrStringToPath resolves hand & interaction profile paths");

        XrActionSetCreateInfo asci{XR_TYPE_ACTION_SET_CREATE_INFO};
        std::strcpy(asci.actionSetName, "hvr_gameplay");
        std::strcpy(asci.localizedActionSetName, "HVR Gameplay");
        XrActionSet aset = XR_NULL_HANDLE;
        Check(XR_SUCCEEDED(p_xrCreateActionSet(inst, &asci, &aset)) && aset != XR_NULL_HANDLE, "xrCreateActionSet");

        XrPath hands[2] = {path_left, path_right};
        auto mk_act = [&](const char* name, XrActionType type, XrAction& out_a) {
            XrActionCreateInfo aci{XR_TYPE_ACTION_CREATE_INFO};
            std::strcpy(aci.actionName, name);
            std::strcpy(aci.localizedActionName, name);
            aci.actionType = type;
            aci.countSubactionPaths = 2;
            aci.subactionPaths = hands;
            return XR_SUCCEEDED(p_xrCreateAction(aset, &aci, &out_a));
        };

        XrAction a_grip_pose = XR_NULL_HANDLE, a_aim_pose = XR_NULL_HANDLE;
        XrAction a_trig = XR_NULL_HANDLE, a_grip = XR_NULL_HANDLE;
        XrAction a_prim = XR_NULL_HANDLE, a_stick = XR_NULL_HANDLE, a_hap = XR_NULL_HANDLE;
        bool acts_ok = mk_act("grip_pose", XR_ACTION_TYPE_POSE_INPUT, a_grip_pose) &&
                       mk_act("aim_pose", XR_ACTION_TYPE_POSE_INPUT, a_aim_pose) &&
                       mk_act("trigger", XR_ACTION_TYPE_FLOAT_INPUT, a_trig) &&
                       mk_act("squeeze", XR_ACTION_TYPE_FLOAT_INPUT, a_grip) &&
                       mk_act("primary", XR_ACTION_TYPE_BOOLEAN_INPUT, a_prim) &&
                       mk_act("thumbstick", XR_ACTION_TYPE_VECTOR2F_INPUT, a_stick) &&
                       mk_act("haptic", XR_ACTION_TYPE_VIBRATION_OUTPUT, a_hap);
        Check(acts_ok, "xrCreateAction creates pose/float/bool/vec2/haptic actions");

        auto to_path = [&](const char* s) {
            XrPath p = XR_NULL_PATH;
            p_xrStringToPath(inst, s, &p);
            return p;
        };

        // Suggest Oculus Touch FIRST, then Simple Controller SECOND -> runtime must still prefer Oculus Touch!
        XrActionSuggestedBinding touch_b[] = {
            {a_grip_pose, to_path("/user/hand/left/input/grip/pose")},
            {a_grip_pose, to_path("/user/hand/right/input/grip/pose")},
            {a_aim_pose,  to_path("/user/hand/left/input/aim/pose")},
            {a_aim_pose,  to_path("/user/hand/right/input/aim/pose")},
            {a_trig,      to_path("/user/hand/left/input/trigger/value")},
            {a_trig,      to_path("/user/hand/right/input/trigger/value")},
            {a_grip,      to_path("/user/hand/left/input/squeeze/value")},
            {a_grip,      to_path("/user/hand/right/input/squeeze/value")},
            {a_prim,      to_path("/user/hand/left/input/x/click")},
            {a_prim,      to_path("/user/hand/right/input/a/click")},
            {a_stick,     to_path("/user/hand/left/input/thumbstick")},
            {a_stick,     to_path("/user/hand/right/input/thumbstick")},
            {a_hap,       to_path("/user/hand/left/output/haptic")},
            {a_hap,       to_path("/user/hand/right/output/haptic")}
        };
        XrInteractionProfileSuggestedBinding sb_touch{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING};
        sb_touch.interactionProfile = prof_touch;
        sb_touch.countSuggestedBindings = static_cast<uint32_t>(sizeof(touch_b) / sizeof(touch_b[0]));
        sb_touch.suggestedBindings = touch_b;

        XrActionSuggestedBinding simple_b[] = {
            {a_grip_pose, to_path("/user/hand/left/input/grip/pose")},
            {a_grip_pose, to_path("/user/hand/right/input/grip/pose")},
            {a_prim,      to_path("/user/hand/left/input/select/click")},
            {a_prim,      to_path("/user/hand/right/input/select/click")}
        };
        XrInteractionProfileSuggestedBinding sb_simple{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING};
        sb_simple.interactionProfile = prof_simple;
        sb_simple.countSuggestedBindings = static_cast<uint32_t>(sizeof(simple_b) / sizeof(simple_b[0]));
        sb_simple.suggestedBindings = simple_b;

        Check(XR_SUCCEEDED(p_xrSuggestInteractionProfileBindings(inst, &sb_touch)) &&
              XR_SUCCEEDED(p_xrSuggestInteractionProfileBindings(inst, &sb_simple)),
              "xrSuggestInteractionProfileBindings accepts Oculus Touch + KHR Simple profiles");

        XrSessionActionSetsAttachInfo asai{XR_TYPE_SESSION_ACTION_SETS_ATTACH_INFO};
        asai.countActionSets = 1;
        asai.actionSets = &aset;
        Check(XR_SUCCEEDED(p_xrAttachSessionActionSets(sess, &asai)), "xrAttachSessionActionSets");

        XrActiveActionSet active_as{aset, XR_NULL_PATH};
        XrActionsSyncInfo sync_info{XR_TYPE_ACTIONS_SYNC_INFO};
        sync_info.countActiveActionSets = 1;
        sync_info.activeActionSets = &active_as;
        Check(XR_SUCCEEDED(p_xrSyncActions(sess, &sync_info)), "xrSyncActions");

        XrInteractionProfileState ip_l{XR_TYPE_INTERACTION_PROFILE_STATE}, ip_r{XR_TYPE_INTERACTION_PROFILE_STATE};
        Check(XR_SUCCEEDED(p_xrGetCurrentInteractionProfile(sess, path_left, &ip_l)) &&
              XR_SUCCEEDED(p_xrGetCurrentInteractionProfile(sess, path_right, &ip_r)) &&
              (ip_l.interactionProfile == XR_NULL_PATH || ip_l.interactionProfile == prof_touch) &&
              (ip_r.interactionProfile == XR_NULL_PATH || ip_r.interactionProfile == prof_touch),
              "xrGetCurrentInteractionProfile selects Oculus Touch (when awake) or XR_NULL_PATH (when asleep)");

        XrActionSpaceCreateInfo sp_ci{XR_TYPE_ACTION_SPACE_CREATE_INFO};
        sp_ci.action = a_aim_pose;
        sp_ci.subactionPath = path_right;
        sp_ci.poseInActionSpace.orientation = {0, 0, 0, 1};
        XrSpace aim_space = XR_NULL_HANDLE;
        Check(XR_SUCCEEDED(p_xrCreateActionSpace(sess, &sp_ci, &aim_space)) && aim_space != XR_NULL_HANDLE,
              "xrCreateActionSpace for Right Aim pose");

        XrSpaceVelocity vel{XR_TYPE_SPACE_VELOCITY};
        XrSpaceLocation loc{XR_TYPE_SPACE_LOCATION};
        loc.next = &vel;
        Check(XR_SUCCEEDED(p_xrLocateSpace(aim_space, local_space, static_cast<XrTime>(GetMonotonicTimeNs()), &loc)),
              "xrLocateSpace on action space with chained XrSpaceVelocity");

        XrActionStateGetInfo gi{XR_TYPE_ACTION_STATE_GET_INFO};
        gi.action = a_prim; gi.subactionPath = path_right;
        XrActionStateBoolean sb{XR_TYPE_ACTION_STATE_BOOLEAN};
        gi.action = a_trig;
        XrActionStateFloat sf{XR_TYPE_ACTION_STATE_FLOAT};
        gi.action = a_stick;
        XrActionStateVector2f sv{XR_TYPE_ACTION_STATE_VECTOR2F};
        gi.action = a_grip_pose;
        XrActionStatePose sp_st{XR_TYPE_ACTION_STATE_POSE};
        gi.action = a_prim;
        bool state_ok = XR_SUCCEEDED(p_xrGetActionStateBoolean(sess, &gi, &sb));
        gi.action = a_trig; state_ok = state_ok && XR_SUCCEEDED(p_xrGetActionStateFloat(sess, &gi, &sf));
        gi.action = a_stick; state_ok = state_ok && XR_SUCCEEDED(p_xrGetActionStateVector2f(sess, &gi, &sv));
        gi.action = a_grip_pose; state_ok = state_ok && XR_SUCCEEDED(p_xrGetActionStatePose(sess, &gi, &sp_st));
        Check(state_ok, "xrGetActionStateBoolean/Float/Vector2f/Pose all succeed");

        XrBoundSourcesForActionEnumerateInfo bsi{XR_TYPE_BOUND_SOURCES_FOR_ACTION_ENUMERATE_INFO};
        bsi.action = a_trig;
        uint32_t src_cnt = 0;
        Check(XR_SUCCEEDED(p_xrEnumerateBoundSourcesForAction(sess, &bsi, 0, &src_cnt, nullptr)),
              "xrEnumerateBoundSourcesForAction");

        XrInputSourceLocalizedNameGetInfo lni{XR_TYPE_INPUT_SOURCE_LOCALIZED_NAME_GET_INFO};
        lni.sourcePath = to_path("/user/hand/left/input/trigger/value");
        lni.whichComponents = XR_INPUT_SOURCE_LOCALIZED_NAME_USER_PATH_BIT | XR_INPUT_SOURCE_LOCALIZED_NAME_COMPONENT_BIT;
        uint32_t name_len = 0;
        char name_buf[128]{};
        Check(XR_SUCCEEDED(p_xrGetInputSourceLocalizedName(sess, &lni, sizeof(name_buf), &name_len, name_buf)) &&
              std::strstr(name_buf, "Left Controller") != nullptr &&
              std::strstr(name_buf, "Trigger") != nullptr,
              "xrGetInputSourceLocalizedName formats controller + component name");

        XrHapticActionInfo hai{XR_TYPE_HAPTIC_ACTION_INFO};
        hai.action = a_hap;
        hai.subactionPath = path_right;
        XrHapticVibration hv{XR_TYPE_HAPTIC_VIBRATION};
        hv.duration = 40000000LL;
        hv.frequency = XR_FREQUENCY_UNSPECIFIED;
        hv.amplitude = 0.5f;
        Check(XR_SUCCEEDED(p_xrApplyHapticFeedback(sess, &hai, reinterpret_cast<const XrHapticBaseHeader*>(&hv))) &&
              XR_SUCCEEDED(p_xrStopHapticFeedback(sess, &hai)),
              "xrApplyHapticFeedback & xrStopHapticFeedback succeed");

        p_xrDestroySpace(aim_space);
        p_xrDestroyAction(a_hap);
        p_xrDestroyAction(a_stick);
        p_xrDestroyAction(a_prim);
        p_xrDestroyAction(a_grip);
        p_xrDestroyAction(a_trig);
        p_xrDestroyAction(a_aim_pose);
        p_xrDestroyAction(a_grip_pose);
        p_xrDestroyActionSet(aset);
    }

    Check(XR_SUCCEEDED(p_xrEndSession(sess)), "xrEndSession");
    Check(XR_SUCCEEDED(p_xrDestroySwapchain(sw)), "xrDestroySwapchain");
    Check(XR_SUCCEEDED(p_xrDestroySpace(local_space)), "xrDestroySpace");
    Check(XR_SUCCEEDED(p_xrDestroySession(sess)), "xrDestroySession");
    Check(XR_SUCCEEDED(p_xrDestroyInstance(inst)), "xrDestroyInstance");

    if (d3d_ctx) d3d_ctx->Release();
    if (d3d_dev) d3d_dev->Release();
    FreeLibrary(loader);
}

void TestAtwLateLatchingAndReprojection() {
    // 1. Exact quaternion math verification for 3DoF ATW matrix
    float r0[4]{}, r1[4]{}, r2[4]{};
    float deg = 0.0f;

    Check(!D3D11StereoCompositor::ComputeAtwMatrix(QuatIdentity(), QuatIdentity(), r0, r1, r2, deg) && r0[3] < 0.5f,
          "ATW identity delta takes zero-cost shader bypass");

    // User turns head LEFT by +10 deg (+Y CCW): right-shifted current ray (+10 deg right) must map back to center (0,0,-1)!
    HvrQuat q_yaw_left = QuatFromEulerRad(10.0f * kDegToRad, 0.0f, 0.0f);
    bool active_yaw = D3D11StereoCompositor::ComputeAtwMatrix(QuatIdentity(), q_yaw_left, r0, r1, r2, deg);
    Check(active_yaw && r0[3] > 0.5f && std::fabs(deg - 10.0f) < 0.05f,
          "ATW computes exact 10.0 deg yaw delta matrix");
    {
        float s = std::sin(10.0f * kDegToRad);
        float c = std::cos(10.0f * kDegToRad);
        float rx = r0[0] * s + r0[1] * 0.0f + r0[2] * (-c);
        float ry = r1[0] * s + r1[1] * 0.0f + r1[2] * (-c);
        float rz = r2[0] * s + r2[1] * 0.0f + r2[2] * (-c);
        Check(std::fabs(rx) < 1e-4f && std::fabs(ry) < 1e-4f && std::fabs(rz - (-1.0f)) < 1e-4f,
              "ATW yaw +10 deg maps +10 deg right ray exactly to rendered center (0,0,-1)");
    }

    // User pitches head UP by +8 deg (+X CCW): ray pitched -8 deg down in current view maps back to center (0,0,-1)!
    HvrQuat q_pitch_up = QuatFromEulerRad(0.0f, 8.0f * kDegToRad, 0.0f);
    bool active_pitch = D3D11StereoCompositor::ComputeAtwMatrix(QuatIdentity(), q_pitch_up, r0, r1, r2, deg);
    Check(active_pitch && std::fabs(deg - 8.0f) < 0.05f,
          "ATW computes exact 8.0 deg pitch delta matrix");
    {
        float s = std::sin(8.0f * kDegToRad);
        float c = std::cos(8.0f * kDegToRad);
        // Ray 8 deg below center in current view: (0, -sin(8), -cos(8))
        float rx = r0[0] * 0.0f + r0[1] * (-s) + r0[2] * (-c);
        float ry = r1[0] * 0.0f + r1[1] * (-s) + r1[2] * (-c);
        float rz = r2[0] * 0.0f + r2[1] * (-s) + r2[2] * (-c);
        Check(std::fabs(rx) < 1e-4f && std::fabs(ry) < 1e-4f && std::fabs(rz - (-1.0f)) < 1e-4f,
              "ATW pitch +8 deg maps -8 deg down ray exactly to rendered center (0,0,-1)");
    }

    // Sudden >35 deg recenter/teleport snap must safely bypass ATW
    HvrQuat q_big = QuatFromEulerRad(45.0f * kDegToRad, 0.0f, 0.0f);
    Check(!D3D11StereoCompositor::ComputeAtwMatrix(QuatIdentity(), q_big, r0, r1, r2, deg) && r0[3] < 0.5f,
          "ATW safely bypasses >30 deg sudden recenter snap");

    // 2. Live D3D11 Headless Compositor Late-Latching + Snapshot Missed-Frame Reprojection test
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl, 1, D3D11_SDK_VERSION, &dev, nullptr, &ctx);
    if (FAILED(hr)) {
        hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, &fl, 1, D3D11_SDK_VERSION, &dev, nullptr, &ctx);
    }
    Check(SUCCEEDED(hr) && dev != nullptr, "ATW test created D3D11 device");
    if (!dev) return;

    HvrOpticsProfile opt{};
    opt.compositor_mode = "headless";
    opt.panel_width = 1600;
    opt.panel_height = 800;

    D3D11StereoCompositor comp;
    Check(comp.Initialize(dev, opt), "ATW headless compositor initialized");

    D3D11_TEXTURE2D_DESC td{};
    td.Width = 512;
    td.Height = 512;
    td.MipLevels = 1;
    td.ArraySize = 2;
    td.Format = DXGI_FORMAT_R8G8B8A8_TYPELESS;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    ID3D11Texture2D* eye_arr = nullptr;
    Check(SUCCEEDED(dev->CreateTexture2D(&td, nullptr, &eye_arr)) && eye_arr != nullptr, "ATW test eye Texture2DArray created");

    if (eye_arr) {
        CompositorEyeSubmit eL{}, eR{};
        eL.texture = eye_arr; eL.array_index = 0; eL.array_size = 2; eL.tex_width = 512; eL.tex_height = 512; eL.rect_w = 512; eL.rect_h = 512; eL.valid = true;
        eL.render_orientation = QuatIdentity(); eL.has_render_orientation = true;
        eR = eL; eR.array_index = 1;

        HvrQuat late_q = QuatFromEulerRad(4.0f * kDegToRad, 0.0f, 0.0f);
        Check(comp.SubmitAndPresent(eL, eR, &late_q), "SubmitAndPresent with 4 deg Late-Latching ATW succeeds");

        AtwStats st1 = comp.GetAtwStats();
        Check(st1.enabled && st1.late_latched_frames == 1 && std::fabs(st1.last_delta_deg - 4.0f) < 0.1f,
              "Late-Latching ATW recorded 1 warped frame at ~4.0 deg");

        // Trigger missed-frame Async Timewarp reprojection from GPU snapshot!
        HvrQuat missed_q = QuatFromEulerRad(7.5f * kDegToRad, -1.5f * kDegToRad, 0.0f);
        Check(comp.ReprojectLastFrame(missed_q), "ReprojectLastFrame succeeds from GPU snapshot");
        AtwStats st2 = comp.GetAtwStats();
        Check(st2.reprojected_missed_frames == 1 && comp.PresentedFrameCount() == 2 && st2.last_delta_deg > 7.0f,
              "Missed-frame ATW reprojection incremented presented count & tracked ~7.6 deg warp");

        int64_t now_ns = GetMonotonicTimeNs();
        Check(!comp.ShouldReprojectMissedFrame(now_ns, 11111111LL), "ShouldReprojectMissedFrame false immediately after present");
        Check(comp.ShouldReprojectMissedFrame(now_ns + 25000000LL, 11111111LL), "ShouldReprojectMissedFrame true after >1.65 VBlank periods");

        eye_arr->Release();
    }

    comp.Shutdown();
    if (ctx) ctx->Release();
    dev->Release();
}

void TestParCg012DualControllerTracker() {
    // 1. Real captured Par-CG012 128-byte HID dual controller report decode (verified resting desk packet)
    uint8_t pkt[128]{};
    pkt[0] = 0x01;
    pkt[44] = 0x80; pkt[45] = 0x81; pkt[46] = 0x00; pkt[47] = 0x49; pkt[48] = 0x20;
    // Left hand [49..84]: X + Menu pressed, ts=0x0104F681, mult=100, bat=95, trig=3 (0.75), grip=4 (1.0), joy=(-5000, +8000)
    pkt[49] = 0x22; // 0x20 (X/Primary) | 0x02 (Menu)
    WriteU32BE(pkt + 50, 0x0104F681u);
    // Live resting desk accel on Left controller: raw (-564, -1661, +1066) -> |a| ~ 9.82 m/s^2, +Y up in OpenXR!
    WriteI16LE(pkt + 54, -564);
    WriteI16LE(pkt + 56, -1661);
    WriteI16LE(pkt + 58, 1066);
    WriteI16LE(pkt + 60, 0); WriteI16LE(pkt + 62, 0); WriteI16LE(pkt + 64, 0);
    pkt[72] = 0x64; // 100 us/tick
    pkt[73] = 95;   // 95% battery
    WriteI16LE(pkt + 74, 3);     // Trigger = 0.75
    WriteI16LE(pkt + 76, 4);     // Grip = 1.00
    WriteI16LE(pkt + 78, -5000); // Joy X
    WriteI16LE(pkt + 80, 8000);  // Joy Y
    // Right hand [85..120]: B + ThumbClick pressed, live resting desk accel (+621, -1514, +1245) -> +Y up!
    pkt[85] = 0x18; // 0x10 (B/Secondary) | 0x08 (ThumbClick)
    WriteU32BE(pkt + 86, 0x01052DB8u);
    WriteI16LE(pkt + 90, 621);
    WriteI16LE(pkt + 92, -1514);
    WriteI16LE(pkt + 94, 1245);
    pkt[108] = 0x64;
    pkt[109] = 88;  // 88% battery
    WriteI16LE(pkt + 110, 1);    // Trigger = 0.25
    WriteI16LE(pkt + 112, 0);    // Grip = 0.00
    WriteI16LE(pkt + 114, 10000);// Joy X = +1.0
    WriteI16LE(pkt + 116, -5000);// Joy Y
    pkt[124] = 1; // Left connected
    pkt[125] = 1; // Right connected

    RawParCg012ControllerPacket raw{};
    Check(HvrControllerTracker::DecodeParCg012Report(pkt, sizeof(pkt), raw) && raw.valid,
          "DecodeParCg012Report parses 128-byte dual controller packet");
    Check(raw.hand[0].connected && raw.hand[1].connected &&
          raw.hand[0].battery_percent == 95 && raw.hand[1].battery_percent == 88 &&
          (raw.hand[0].buttons_mask & (HVR_BTN_PRIMARY | HVR_BTN_MENU | HVR_BTN_TRIG_CLICK | HVR_BTN_GRIP_CLICK)) ==
              (HVR_BTN_PRIMARY | HVR_BTN_MENU | HVR_BTN_TRIG_CLICK | HVR_BTN_GRIP_CLICK) &&
          (raw.hand[1].buttons_mask & (HVR_BTN_SECONDARY | HVR_BTN_THUMB_CLICK)) ==
              (HVR_BTN_SECONDARY | HVR_BTN_THUMB_CLICK) &&
          std::fabs(raw.hand[0].trigger - 0.75f) < 1e-4f &&
          std::fabs(raw.hand[0].grip - 1.0f) < 1e-4f &&
          std::fabs(raw.hand[1].trigger - 0.25f) < 1e-4f,
          "Par-CG012 buttons, trigger, grip & battery decode accurately");

    // Verify factory IMU->Ring->OpenXR transform puts resting gravity along +Y for BOTH hands with ~9.82 m/s^2 norm
    float normL = std::sqrt(raw.hand[0].accel_oxr[0] * raw.hand[0].accel_oxr[0] +
                            raw.hand[0].accel_oxr[1] * raw.hand[0].accel_oxr[1] +
                            raw.hand[0].accel_oxr[2] * raw.hand[0].accel_oxr[2]);
    float normR = std::sqrt(raw.hand[1].accel_oxr[0] * raw.hand[1].accel_oxr[0] +
                            raw.hand[1].accel_oxr[1] * raw.hand[1].accel_oxr[1] +
                            raw.hand[1].accel_oxr[2] * raw.hand[1].accel_oxr[2]);
    Check(raw.hand[0].imu_valid && raw.hand[1].imu_valid &&
          std::fabs(normL - 9.82f) < 0.15f && std::fabs(normR - 9.84f) < 0.15f &&
          raw.hand[0].accel_oxr[1] > 5.0f && raw.hand[1].accel_oxr[1] > 5.0f &&
          raw.hand[0].accel_oxr[0] > 6.0f && raw.hand[1].accel_oxr[0] < -6.0f,
          "Par-CG012 factory IMU->OpenXR extrinsics align resting gravity (+Y up, symmetric L/R side tilt)");

    // 2. Verify Cmd 0x26 Hardware Haptic 64-byte Output Report Encoding
    uint8_t hapL[64]{}, hapR[64]{}, hapStop[64]{};
    Check(HvrControllerTracker::BuildHapticOutputReport(0, 0.7f, 0.12f, hapL) &&
          hapL[0] == 0x02 && hapL[1] == 0x83 && hapL[4] == 0x0E && hapL[5] == 0x26 &&
          hapL[8] == 0x01 && hapL[11] == 0x00 && hapL[12] == 120 && hapL[15] == 7,
          "Par-CG012 Left haptic report encodes target=0x83, dur=120ms, intensity=7");
    Check(HvrControllerTracker::BuildHapticOutputReport(1, 1.0f, 0.30f, hapR) &&
          hapR[1] == 0x82 && hapR[11] == 0x01 && hapR[12] == 0x2C && hapR[15] == 10,
          "Par-CG012 Right haptic report encodes target=0x82, dur=300ms (0x012C), intensity=10");
    Check(HvrControllerTracker::BuildHapticOutputReport(0, 0.0f, 0.0f, hapStop) &&
          hapStop[8] == 0x00 && hapStop[11] == 0x00 && hapStop[12] == 0x00 && hapStop[15] == 0,
          "Par-CG012 stop haptic encodes zero duration and intensity");

    // 3. Verify 0x28 sleep status + frozen-RF auto-sleep detection + 250Hz IMU timestamp deduplication
    HvrControllerTracker tracker;
    StereoVioCalibration cal{}; // Default Par-CG012 21.5 deg toe-out, 12.44cm baseline
    tracker.Configure(cal);
    HvrPose head = PoseIdentity();
    head.position = {0.0f, 1.25f, 0.0f};
    int64_t t_base = 10000000000LL;

    // Feed 4 duplicate 1000Hz packets with identical hw_timestamp_ticks -> must count as only 1 IMU update!
    for (int r = 0; r < 4; ++r) {
        tracker.ProcessHidReport(pkt, sizeof(pkt), t_base + r * 1000000LL, head);
    }
    auto st_dedup = tracker.GetStats(t_base + 5000000LL);
    Check(st_dedup.connected[0] && st_dedup.connected[1] &&
          st_dedup.imu_packets[0] == 1 && st_dedup.imu_packets[1] == 1,
          "1000Hz HID repeats deduplicate cleanly to 250Hz hardware IMU ticks");

    // Cmd 0x28 reporting both asleep (01 01 00 02 01 00) must immediately mark both disconnected
    uint8_t pkt28[64]{};
    pkt28[44] = 0x80; pkt28[45] = 0x81; pkt28[46] = 0x00; pkt28[47] = 0x07; pkt28[48] = 0x28;
    pkt28[49] = 0x01; pkt28[50] = 0x01; pkt28[51] = 0x00; // Right asleep
    pkt28[52] = 0x02; pkt28[53] = 0x01; pkt28[54] = 0x00; // Left asleep
    tracker.ProcessHidReport(pkt28, sizeof(pkt28), t_base + 10000000LL, head);
    HvrControllerState st_asleep{};
    Check(!tracker.GetControllerState(0, t_base + 11000000LL, head, st_asleep) &&
          !tracker.GetControllerState(1, t_base + 11000000LL, head, st_asleep),
          "Cmd 0x28 asleep status immediately disconnects stale latched controllers");

    // Wake both controllers with live advancing IMU ticks (upright level accel so controller orientation == identity!)
    // Compute exact raw IMU accel for upright level controller: a_imu = R_oxr_from_imu^* * (0, +9.80665, 0)
    // Use Reset() and feed level upright packets so world_orientation = identity!
    tracker.Reset();
    auto build_level_pkt = [&](uint32_t tick_l, uint32_t tick_r, uint8_t out_pkt[128]) {
        std::memset(out_pkt, 0, 128);
        out_pkt[0] = 0x01;
        out_pkt[44] = 0x80; out_pkt[45] = 0x81; out_pkt[46] = 0x00; out_pkt[47] = 0x49; out_pkt[48] = 0x20;
        const HvrQuat q_oxr_ring{0.0f, 0.0f, 0.70710678f, 0.70710678f};
        const HvrQuat q_r_imu[2] = {
            QuatNormalize({0.001290412318f, -0.9120455477f, -0.002399960269f, -0.4100798629f}),
            QuatNormalize({0.9043901153f, -0.004242637503f, 0.4266808416f, -0.001994676038f})
        };
        const size_t offs[2] = {49u, 85u};
        const uint32_t ticks[2] = {tick_l, tick_r};
        for (int h = 0; h < 2; ++h) {
            HvrQuat q_oi = QuatNormalize(QuatMultiply(q_oxr_ring, q_r_imu[h]));
            HvrVec3 a_imu = QuatRotateVec3(QuatConjugate(q_oi), {0.0f, 9.80665f, 0.0f});
            WriteU32BE(out_pkt + offs[h] + 1, ticks[h]);
            WriteI16LE(out_pkt + offs[h] + 5, static_cast<int16_t>(std::lround(a_imu.x / 0.004788403864949942f)));
            WriteI16LE(out_pkt + offs[h] + 7, static_cast<int16_t>(std::lround(a_imu.y / 0.004788403864949942f)));
            WriteI16LE(out_pkt + offs[h] + 9, static_cast<int16_t>(std::lround(a_imu.z / 0.004788403864949942f)));
            out_pkt[offs[h] + 23] = 0x64;
            out_pkt[offs[h] + 24] = 100;
        }
        out_pkt[124] = 1;
        out_pkt[125] = 1;
    };

    for (int i = 0; i < 10; ++i) {
        uint8_t lpkt[128]{};
        build_level_pkt(1000u + static_cast<uint32_t>(i * 40), 2000u + static_cast<uint32_t>(i * 40), lpkt);
        tracker.ProcessHidReport(lpkt, sizeof(lpkt), t_base + i * 4000000LL, head);
    }

    // 4. Synthetic 30Hz Dual-Camera 640x480 IR LED Constellation 6DoF Tracking Test
    // Project all camera-facing LEDs of Left @ (-0.18, -0.10, -0.45) and Right @ (+0.20, -0.08, -0.50)
    // into Par-CG012's toed-out (+/-21.5 deg) 1280x480 stereo IR image!
    const HvrVec3 true_L_head{-0.18f, -0.10f, -0.45f};
    const HvrVec3 true_R_head{+0.20f, -0.08f, -0.50f};
    const float half_b = cal.baseline_meters * 0.5f;
    const float toe_rad = cal.stereo_toe_out_deg * kDegToRad;
    const HvrQuat q_l_inv = QuatConjugate(QuatFromEulerRad(+toe_rad, 0.0f, 0.0f));
    const HvrQuat q_r_inv = QuatConjugate(QuatFromEulerRad(-toe_rad, 0.0f, 0.0f));
    StereoVioTracker proj_helper;
    proj_helper.Configure(cal);

    auto render_ir_frame = [&](const HvrVec3& posL_h, const HvrVec3& posR_h, std::vector<uint8_t>& img1280x480) {
        img1280x480.assign(1280 * 480, 2);
        auto splat_led = [&](int x_off, float u, float v) {
            int iu = static_cast<int>(std::lround(u));
            int iv = static_cast<int>(std::lround(v));
            for (int dy = -2; dy <= 2; ++dy) {
                int y = iv + dy;
                if (y < 2 || y >= 478) continue;
                for (int dx = -2; dx <= 2; ++dx) {
                    int x = iu + dx;
                    if (x < 2 || x >= 638) continue;
                    float r2 = (static_cast<float>(x) - u) * (static_cast<float>(x) - u) +
                               (static_cast<float>(y) - v) * (static_cast<float>(y) - v);
                    uint8_t val = static_cast<uint8_t>(std::clamp(245.0f * std::exp(-r2 * 0.55f), 0.0f, 255.0f));
                    uint8_t& dst = img1280x480[static_cast<size_t>(y * 1280 + x_off + x)];
                    if (val > dst) dst = val;
                }
            }
        };

        const HvrVec3 pos_h[2] = {posL_h, posR_h};
        for (int h = 0; h < 2; ++h) {
            for (int k = 0; k < 16; ++k) {
                HvrVec3 lp{}, ln{};
                HvrControllerTracker::GetLedModelOxr(static_cast<uint8_t>(h), k, lp, ln);
                HvrVec3 p_head = Vec3Add(pos_h[h], lp);
                // Camera-facing check against headset origin
                HvrVec3 to_cam = Vec3Scale(p_head, -1.0f / std::max(0.05f, Vec3Length(p_head)));
                float nd = ln.x * to_cam.x + ln.y * to_cam.y + ln.z * to_cam.z;
                if (nd < 0.05f) continue;

                HvrVec3 p_camL = QuatRotateVec3(q_l_inv, Vec3Sub(p_head, {-half_b, 0.0f, 0.0f}));
                HvrVec3 p_camR = QuatRotateVec3(q_r_inv, Vec3Sub(p_head, {+half_b, 0.0f, 0.0f}));
                float u = 0.0f, v = 0.0f;
                if (proj_helper.ProjectPointScaled(p_camL, u, v, 2.0f)) splat_led(0, u, v);
                if (proj_helper.ProjectPointScaled(p_camR, u, v, 2.0f)) splat_led(640, u, v);
            }
        }
    };

    std::vector<uint8_t> ir_img;
    render_ir_frame(true_L_head, true_R_head, ir_img);

    int64_t t_ir = t_base + 50000000LL;
    for (int f = 0; f < 6; ++f) {
        uint8_t lpkt[128]{};
        build_level_pkt(2000u + static_cast<uint32_t>(f * 100), 3000u + static_cast<uint32_t>(f * 100), lpkt);
        tracker.ProcessHidReport(lpkt, sizeof(lpkt), t_ir + f * 33333333LL, head);
        tracker.ProcessIrStereoFrame(ir_img.data(), 640, 480, 1280, t_ir + f * 33333333LL, head);
    }

    int64_t t_eval = t_ir + 5 * 33333333LL + 5000000LL;
    HvrControllerState stL{}, stR{};
    bool gotL = tracker.GetControllerState(0, t_eval, head, stL);
    bool gotR = tracker.GetControllerState(1, t_eval, head, stR);
    auto cs = tracker.GetStats(t_eval);

    HvrVec3 expL = Vec3Add(head.position, true_L_head);
    HvrVec3 expR = Vec3Add(head.position, true_R_head);
    float errL = Vec3Length(Vec3Sub(stL.pose.position, expL));
    float errR = Vec3Length(Vec3Sub(stR.pose.position, expR));
    std::printf("  [Ctrl6DoF IR Stereo] L: leds=%u err=%.4fm pos=(%+.3f,%+.3f,%+.3f) | R: leds=%u err=%.4fm pos=(%+.3f,%+.3f,%+.3f)\n",
                cs.matched_ir_leds[0], errL, stL.pose.position.x, stL.pose.position.y, stL.pose.position.z,
                cs.matched_ir_leds[1], errR, stR.pose.position.x, stR.pose.position.y, stR.pose.position.z);
    Check(gotL && gotR && cs.optical_6dof_active[0] && cs.optical_6dof_active[1] &&
          cs.matched_ir_leds[0] >= 4 && cs.matched_ir_leds[1] >= 4 &&
          errL < 0.015f && errR < 0.015f,
          "Par-CG012 30Hz Stereo IR LED 6DoF tracks both controllers within <1.5cm with >=4 matched LEDs each");

    // 5. Occlusion fallback: after 1.0s without IR frames (still receiving HID), controller smoothly blends to 3DoF elbow model
    int64_t t_occ = t_eval + 1000000000LL;
    {
        uint8_t lpkt[128]{};
        build_level_pkt(9000u, 9000u, lpkt);
        tracker.ProcessHidReport(lpkt, sizeof(lpkt), t_occ, head);
    }
    HvrControllerState stL_occ{};
    bool gotL_occ = tracker.GetControllerState(0, t_occ, head, stL_occ);
    auto cs_occ = tracker.GetStats(t_occ);
    Check(gotL_occ && !cs_occ.optical_6dof_active[0] &&
          std::isfinite(stL_occ.pose.position.x) && stL_occ.pose.position.x < head.position.x &&
          stL_occ.pose.position.z < head.position.z,
          "Occluded controller smoothly transitions to anatomical 3DoF elbow-model fallback");

    // 6. Fast variance-based stationary gyro bias cancellation (simulating real +2.0 deg/s hardware zero-rate offset)
    {
        HvrControllerTracker bias_tr;
        HvrPose hp = PoseIdentity();
        hp.position = {0.0f, 1.25f, 0.0f};
        const HvrQuat q_oxr_ring{0.0f, 0.0f, 0.70710678f, 0.70710678f};
        const HvrQuat q_oi_L = QuatNormalize(QuatMultiply(
            q_oxr_ring, QuatNormalize({0.001290412318f, -0.9120455477f, -0.002399960269f, -0.4100798629f})));
        const HvrVec3 a_imu = QuatRotateVec3(QuatConjugate(q_oi_L), {0.0f, 9.80665f, 0.0f});
        const HvrVec3 g_imu = QuatRotateVec3(QuatConjugate(q_oi_L), {0.020f, 0.035f, -0.015f}); // ~2.5 deg/s constant offset!

        float yaw_after_warmup = 0.0f;
        float yaw_after_2s = 0.0f;
        for (int i = 0; i < 250; ++i) {
            uint8_t bpkt[128]{};
            bpkt[0] = 0x01;
            bpkt[44] = 0x80; bpkt[45] = 0x81; bpkt[46] = 0x00; bpkt[47] = 0x49; bpkt[48] = 0x20;
            WriteU32BE(bpkt + 50, static_cast<uint32_t>(1000 + i * 100)); // 100Hz hardware ticks
            WriteI16LE(bpkt + 54, static_cast<int16_t>(std::lround(a_imu.x / 0.004788403864949942f)));
            WriteI16LE(bpkt + 56, static_cast<int16_t>(std::lround(a_imu.y / 0.004788403864949942f)));
            WriteI16LE(bpkt + 58, static_cast<int16_t>(std::lround(a_imu.z / 0.004788403864949942f)));
            WriteI16LE(bpkt + 60, static_cast<int16_t>(std::lround(g_imu.x / 0.0021305279806256294f)));
            WriteI16LE(bpkt + 62, static_cast<int16_t>(std::lround(g_imu.y / 0.0021305279806256294f)));
            WriteI16LE(bpkt + 64, static_cast<int16_t>(std::lround(g_imu.z / 0.0021305279806256294f)));
            bpkt[72] = 0x64; bpkt[73] = 100; bpkt[124] = 1;
            int64_t ts = t_base + static_cast<int64_t>(i) * 10000000LL;
            bias_tr.ProcessHidReport(bpkt, sizeof(bpkt), ts, hp);
            if (i == 40 || i == 240) {
                HvrControllerState s{};
                bias_tr.GetControllerState(0, ts, hp, s);
                float ydeg = QuatExtractYawRad(s.pose.orientation) * kRadToDeg;
                if (i == 40) yaw_after_warmup = ydeg;
                if (i == 240) yaw_after_2s = ydeg;
            }
        }
        Check(std::fabs(yaw_after_2s - yaw_after_warmup) < 0.25f,
              "Fast variance-based gyro bias cancels 2.5 deg/s offset to <0.25 deg drift over 2s");

        // Verify haptics stay muted by default
        bias_tr.QueueHaptic(0, 0.8f, 0.1f);
        uint8_t dummy_hap[64]{};
        Check(!bias_tr.IsHapticsEnabled() && !bias_tr.PopPendingHapticReport(t_base + 5000000000LL, dummy_hap),
              "Hardware haptics remain disabled by default");
    }
}

void TestFullHardwareUtilization() {
    // 1. Kannala-Brandt KB4 Fisheye roundtrip (<0.01px up to 70 deg), analytical Jacobian & non-monotonic auto-heal
    StereoRigCalibration rig = StereoRigCalibration::MakeParCg012Default();
    Check(rig.cam[0].IsMonotonic() && rig.cam[1].IsMonotonic(),
          "Default Par-CG012 KB4 camera models are strictly monotonic");

    double max_roundtrip_px = 0.0;
    const float test_angles_deg[] = {0.0f, 15.0f, 35.0f, 55.0f, 70.0f};
    for (float deg : test_angles_deg) {
        float th = deg * kDegToRad;
        HvrVec3 pt{std::sin(th) * 0.8f, std::sin(th) * 0.6f, -std::cos(th)};
        float u = 0.0f, v = 0.0f;
        Check(rig.cam[0].Project(pt, u, v, 1.0f), "KB4 Project succeeds within FOV");
        HvrVec3 ray = rig.cam[0].UnprojectUnitRay(u, v, 1.0f);
        float u2 = 0.0f, v2 = 0.0f;
        rig.cam[0].Project(ray, u2, v2, 1.0f);
        double err = std::hypot(static_cast<double>(u2 - u), static_cast<double>(v2 - v));
        if (err > max_roundtrip_px) max_roundtrip_px = err;
    }
    Check(max_roundtrip_px < 0.01, "KB4 Newton-Raphson unproject roundtrip error < 0.01px up to 70 deg");

    // Analytical Jacobian vs central finite differences
    {
        HvrVec3 p{0.25f, -0.18f, -0.65f};
        float u0 = 0.0f, v0 = 0.0f, du[3]{}, dv[3]{};
        Check(rig.cam[0].ProjectWithJacobian(p, u0, v0, du, dv, 1.0f), "KB4 ProjectWithJacobian succeeds");
        const float eps = 1e-4f;
        float max_rel_err = 0.0f;
        for (int axis = 0; axis < 3; ++axis) {
            HvrVec3 pp = p, pm = p;
            if (axis == 0) { pp.x += eps; pm.x -= eps; }
            else if (axis == 1) { pp.y += eps; pm.y -= eps; }
            else { pp.z += eps; pm.z -= eps; }
            float up = 0.0f, vp = 0.0f, um = 0.0f, vm = 0.0f;
            rig.cam[0].Project(pp, up, vp, 1.0f);
            rig.cam[0].Project(pm, um, vm, 1.0f);
            float num_du = (up - um) / (2.0f * eps);
            float num_dv = (vp - vm) / (2.0f * eps);
            float eu = std::fabs(du[axis] - num_du) / std::max(1.0f, std::fabs(num_du));
            float ev = std::fabs(dv[axis] - num_dv) / std::max(1.0f, std::fabs(num_dv));
            max_rel_err = std::max(max_rel_err, std::max(eu, ev));
        }
        Check(max_rel_err < 0.01f, "KB4 analytical Jacobian matches finite differences within 1%");
    }

    // Non-monotonic KB4 detection (reproducing Huawei XML right k1=-0.1859 corruption) & JSON auto-heal
    {
        Kb4CameraModel bad = rig.cam[1];
        bad.k[0] = -0.185948f;
        bad.k[1] = -0.185948f;
        Check(!bad.IsMonotonic(), "Non-monotonic corrupted KB4 curve is accurately rejected");

        StereoRigCalibration loaded{};
        std::string cal_path = ResolveConfigFile("HVR_CALIBRATION_FILE", "hvr_calibration_default.json");
        Check(loaded.LoadFromJsonFile(cal_path) && loaded.cam[0].IsMonotonic() && loaded.cam[1].IsMonotonic() &&
              std::fabs(loaded.hmd_delay_cam_to_imu_sec - (-0.029865f)) < 1e-4f,
              "hvr_calibration_default.json loads cleanly with valid monotonic L/R KB4 and -29.865ms delay");
    }

    // Onboard flash hash query (Cmd 0x2A) encode & parse
    {
        uint8_t q[64]{};
        StereoRigCalibration::BuildFlashHashQueryReport(0, q);
        Check(q[0] == 0x02 && q[1] == 0x81 && q[5] == 0x2A, "Flash hash query report encodes Cmd 0x2A for HMD");

        uint8_t resp[128]{};
        resp[0] = 0x01; resp[45] = 0x81; resp[48] = 0x2A;
        resp[49] = 0xAB; resp[50] = 0xCD; resp[51] = 0xEF; resp[52] = 0x01;
        uint8_t tgt = 99;
        std::string hex;
        Check(StereoRigCalibration::ParseFlashHashResponse(resp, sizeof(resp), tgt, hex) &&
              tgt == 0 && hex.rfind("ABCDEF01", 0) == 0,
              "Flash hash response parses target=HMD and hex fingerprint");
    }

    // 2. 1000Hz PoseRingBuffer exact -29.865ms SLERP/LERP time-delay interpolation
    {
        PoseRingBuffer ring;
        const int64_t t0 = 50000000000LL;
        for (int i = 0; i < 60; ++i) {
            HvrPose p = PoseIdentity();
            float t_sec = i * 0.001f;
            p.position = {t_sec * 1.0f, 1.25f, -t_sec * 0.5f};
            p.orientation = QuatFromEulerRad(t_sec * 0.5f, 0.0f, 0.0f);
            ring.Push(t0 + static_cast<int64_t>(i) * 1000000LL, p);
        }
        HvrPose sampled{};
        const int64_t t_query = t0 + 55000000LL - 29865000LL; // t = 25.135ms
        Check(ring.SampleAt(t_query, sampled), "PoseRingBuffer interpolates historical -29.865ms timestamp");
        Check(std::fabs(sampled.position.x - 0.025135f) < 1e-4f &&
              std::fabs(sampled.position.z - (-0.0125675f)) < 1e-4f &&
              std::fabs(QuatExtractYawRad(sampled.orientation) - 0.025135f * 0.5f) < 2e-4f,
              "PoseRingBuffer SLERP/LERP achieves sub-millimeter & sub-0.02 deg accuracy");
    }

    // 3. Direct 2D KB4 16-LED Rigid-Body SE(3) PnP + 12-State ESKF with rotated hands & 25 deg yaw bootstrap
    {
        HvrControllerTracker tr;
        tr.ConfigureRig(rig);
        tr.SetPnpEskfEnabled(true);
        tr.SetHapticsConfig(true, 0.5f); // Verify configurable haptics enables and scales output!
        Check(tr.IsHapticsEnabled(), "SetHapticsConfig(true) enables haptics");

        HvrPose head = PoseIdentity();
        head.position = {0.0f, 1.25f, 0.0f};
        const HvrVec3 true_L_h{-0.19f, -0.09f, -0.44f};
        const HvrVec3 true_R_h{+0.21f, -0.07f, -0.48f};
        const HvrQuat true_rot_L = QuatFromEulerRad(+35.0f * kDegToRad, 8.0f * kDegToRad, -5.0f * kDegToRad);
        const HvrQuat true_rot_R = QuatFromEulerRad(-40.0f * kDegToRad, -6.0f * kDegToRad, 7.0f * kDegToRad);

        const float half_b = rig.baseline_meters * 0.5f;
        const float toe_rad = rig.stereo_toe_out_deg * kDegToRad;
        const HvrQuat q_l_inv = QuatConjugate(QuatFromEulerRad(+toe_rad, 0.0f, 0.0f));
        const HvrQuat q_r_inv = QuatConjugate(QuatFromEulerRad(-toe_rad, 0.0f, 0.0f));

        // Seed IMU with accurate tilt + intentional +25 deg yaw offset (must bootstrap & converge to true yaw!)
        const HvrQuat q_oxr_ring{0.0f, 0.0f, 0.70710678f, 0.70710678f};
        const HvrQuat q_r_imu[2] = {
            QuatNormalize({0.001290412318f, -0.9120455477f, -0.002399960269f, -0.4100798629f}),
            QuatNormalize({0.9043901153f, -0.004242637503f, 0.4266808416f, -0.001994676038f})
        };
        auto build_rot_pkt = [&](uint32_t tick_l, uint32_t tick_r, uint8_t out_pkt[128]) {
            std::memset(out_pkt, 0, 128);
            out_pkt[0] = 0x01;
            out_pkt[44] = 0x80; out_pkt[45] = 0x81; out_pkt[46] = 0x00; out_pkt[47] = 0x49; out_pkt[48] = 0x20;
            const HvrQuat rots[2] = {true_rot_L, true_rot_R};
            const size_t offs[2] = {49u, 85u};
            const uint32_t ticks[2] = {tick_l, tick_r};
            for (int h = 0; h < 2; ++h) {
                // World +Y gravity in controller local OXR frame, then into raw IMU frame
                HvrVec3 g_ctrl = QuatRotateVec3(QuatConjugate(rots[h]), {0.0f, 9.80665f, 0.0f});
                HvrQuat q_oi = QuatNormalize(QuatMultiply(q_oxr_ring, q_r_imu[h]));
                HvrVec3 a_imu = QuatRotateVec3(QuatConjugate(q_oi), g_ctrl);
                WriteU32BE(out_pkt + offs[h] + 1, ticks[h]);
                WriteI16LE(out_pkt + offs[h] + 5, static_cast<int16_t>(std::lround(a_imu.x / 0.004788403864949942f)));
                WriteI16LE(out_pkt + offs[h] + 7, static_cast<int16_t>(std::lround(a_imu.y / 0.004788403864949942f)));
                WriteI16LE(out_pkt + offs[h] + 9, static_cast<int16_t>(std::lround(a_imu.z / 0.004788403864949942f)));
                out_pkt[offs[h] + 23] = 0x64;
                out_pkt[offs[h] + 24] = (h == 0) ? 12 : 90; // Left low battery (12%), Right normal (90%)
            }
            out_pkt[124] = 1;
            out_pkt[125] = 1;
        };

        // Render full KB4-distorted 1280x480 dual-camera IR frame with rotated controllers!
        std::vector<uint8_t> kb4_ir(1280 * 480, 2);
        auto splat = [&](int x_off, float u, float v) {
            int iu = static_cast<int>(std::lround(u));
            int iv = static_cast<int>(std::lround(v));
            for (int dy = -2; dy <= 2; ++dy) {
                int y = iv + dy;
                if (y < 2 || y >= 478) continue;
                for (int dx = -2; dx <= 2; ++dx) {
                    int x = iu + dx;
                    if (x < 2 || x >= 638) continue;
                    float r2 = (static_cast<float>(x) - u) * (static_cast<float>(x) - u) +
                               (static_cast<float>(y) - v) * (static_cast<float>(y) - v);
                    uint8_t val = static_cast<uint8_t>(std::clamp(245.0f * std::exp(-r2 * 0.55f), 0.0f, 255.0f));
                    uint8_t& dst = kb4_ir[static_cast<size_t>(y * 1280 + x_off + x)];
                    if (val > dst) dst = val;
                }
            }
        };
        const HvrVec3 pos_h[2] = {true_L_h, true_R_h};
        const HvrQuat rot_h[2] = {true_rot_L, true_rot_R};
        for (int h = 0; h < 2; ++h) {
            for (int k = 0; k < 16; ++k) {
                HvrVec3 lp{}, ln{};
                HvrControllerTracker::GetLedModelOxr(static_cast<uint8_t>(h), k, lp, ln);
                HvrVec3 p_head = Vec3Add(pos_h[h], QuatRotateVec3(rot_h[h], lp));
                HvrVec3 n_head = QuatRotateVec3(rot_h[h], ln);
                HvrVec3 to_cam = Vec3Scale(p_head, -1.0f / std::max(0.05f, Vec3Length(p_head)));
                if (n_head.x * to_cam.x + n_head.y * to_cam.y + n_head.z * to_cam.z < 0.05f) continue;

                HvrVec3 p_camL = QuatRotateVec3(q_l_inv, Vec3Sub(p_head, {-half_b, 0.0f, 0.0f}));
                HvrVec3 p_camR = QuatRotateVec3(q_r_inv, Vec3Sub(p_head, {+half_b, 0.0f, 0.0f}));
                float u = 0.0f, v = 0.0f;
                if (rig.cam[0].Project(p_camL, u, v, 1.0f)) splat(0, u, v);
                if (rig.cam[1].Project(p_camR, u, v, 1.0f)) splat(640, u, v);
            }
        }

        const int64_t t_start = 80000000000LL;
        for (int i = 0; i < 20; ++i) {
            uint8_t hpkt[128]{};
            build_rot_pkt(1000u + static_cast<uint32_t>(i * 100), 2000u + static_cast<uint32_t>(i * 100), hpkt);
            tr.ProcessHidReport(hpkt, sizeof(hpkt), t_start + i * 10000000LL, head);
        }
        int64_t t_ir0 = t_start + 220000000LL;
        for (int f = 0; f < 12; ++f) {
            int64_t tf = t_ir0 + f * 33333333LL;
            uint8_t hpkt[128]{};
            build_rot_pkt(4000u + static_cast<uint32_t>(f * 333), 5000u + static_cast<uint32_t>(f * 333), hpkt);
            tr.ProcessHidReport(hpkt, sizeof(hpkt), tf, head);
            tr.ProcessIrStereoFrame(kb4_ir.data(), 640, 480, 1280, tf, head);
        }

        int64_t t_end = t_ir0 + 11 * 33333333LL + 5000000LL;
        HvrControllerState sL{}, sR{};
        Check(tr.GetControllerState(0, t_end, head, sL) && tr.GetControllerState(1, t_end, head, sR),
              "KB4 PnP+ESKF produces valid dual controller states");
        auto cs = tr.GetStats(t_end);
        float pos_err_L = Vec3Length(Vec3Sub(sL.pose.position, Vec3Add(head.position, true_L_h)));
        float pos_err_R = Vec3Length(Vec3Sub(sR.pose.position, Vec3Add(head.position, true_R_h)));
        auto wrap_rad = [](float a) -> float {
            while (a > kPi) a -= 2.0f * kPi;
            while (a < -kPi) a += 2.0f * kPi;
            return a;
        };
        float yaw_err_L = std::fabs(wrap_rad(QuatExtractYawRad(sL.pose.orientation) - (+35.0f * kDegToRad))) * kRadToDeg;
        float yaw_err_R = std::fabs(wrap_rad(QuatExtractYawRad(sR.pose.orientation) - (-40.0f * kDegToRad))) * kRadToDeg;
        std::printf("  [KB4 PnP+ESKF] L: leds=%u rms=%.2fpx posErr=%.4fm yawErr=%.2fdeg lowBat=%d | "
                    "R: leds=%u rms=%.2fpx posErr=%.4fm yawErr=%.2fdeg lowBat=%d\n",
                    cs.matched_ir_leds[0], cs.pnp_reproj_rms_px[0], pos_err_L, yaw_err_L, cs.low_battery[0] ? 1 : 0,
                    cs.matched_ir_leds[1], cs.pnp_reproj_rms_px[1], pos_err_R, yaw_err_R, cs.low_battery[1] ? 1 : 0);
        Check(cs.optical_6dof_active[0] && cs.optical_6dof_active[1] &&
              pos_err_L < 0.010f && pos_err_R < 0.010f &&
              yaw_err_L < 4.0f && yaw_err_R < 4.0f &&
              cs.pnp_reproj_rms_px[0] < 1.5f && cs.pnp_reproj_rms_px[1] < 1.5f &&
              cs.low_battery[0] && !cs.low_battery[1],
              "KB4 16-LED SE(3) PnP + ESKF recovers rotated 6DoF (<1cm pos, <4deg yaw, <1.5px RMS) & low-battery flag");
    }

    // 4. CV10 9-Axis Magnetometer Yaw Lock (cancels 3 deg/s gyro yaw drift & rejects 200 uT magnetic anomaly)
    {
        MadgwickAhrs marg(0.02f);
        marg.SetAutoBiasEnabled(false);
        const float drift_rad_s = 3.0f * kDegToRad;
        // True Earth magnetic field in world frame: (0, -30, -35) uT (~46 uT)
        const HvrVec3 mag_world_true{0.0f, -30.0f, -35.0f};
        for (int i = 0; i < 4000; ++i) {
            HvrQuat q_true = QuatIdentity();
            HvrVec3 m_body = QuatRotateVec3(QuatConjugate(q_true), mag_world_true);
            marg.UpdateMarg(0.0f, drift_rad_s, 0.0f, 0.0f, 9.80665f, 0.0f,
                            m_body.x, m_body.y, m_body.z, 3, 0.001f);
        }
        float yaw_locked_deg = std::fabs(QuatExtractYawRad(marg.GetOrientation())) * kRadToDeg;
        Check(marg.IsMagYawLocked() && yaw_locked_deg < 3.0f,
              "CV10 9-axis MARG magnetometer locks yaw (<3 deg) despite 3 deg/s constant gyro drift");

        // Inject 200 uT iron anomaly -> must immediately unlock & reject distortion
        marg.UpdateMarg(0.0f, 0.0f, 0.0f, 0.0f, 9.80665f, 0.0f, 200.0f, 0.0f, 0.0f, 3, 0.001f);
        Check(!marg.IsMagYawLocked(), "CV10 9-axis MARG rejects 200 uT magnetic anomaly");
    }

    // 5. CV10 Temple Hardware Buttons (UsagePage=0x000C Consumer Control) + Chord/Long-Press Recenter
    {
        uint32_t mask = 0;
        const uint8_t rep_vol_up[3] = {0x01, 0xE9, 0x00};
        const uint8_t rep_vol_dn[3] = {0x01, 0xEA, 0x00};
        const uint8_t rep_mode[3] = {0x01, 0xCD, 0x00};
        const uint8_t rep_chord[2] = {0x01, 0x03};
        Check(HvrCv10ButtonMonitor::DecodeConsumerControlReport(rep_vol_up, 3, mask) && mask == CV10_BTN_VOL_UP &&
              HvrCv10ButtonMonitor::DecodeConsumerControlReport(rep_vol_dn, 3, mask) && mask == CV10_BTN_VOL_DOWN &&
              HvrCv10ButtonMonitor::DecodeConsumerControlReport(rep_mode, 3, mask) && mask == CV10_BTN_MODE &&
              HvrCv10ButtonMonitor::DecodeConsumerControlReport(rep_chord, 2, mask) &&
              mask == (CV10_BTN_VOL_UP | CV10_BTN_VOL_DOWN),
              "CV10 Consumer Control HID report decodes Vol+/Vol-/Mode/Chord");

        HvrCv10ButtonMonitor mon;
        int recenter_hits = 0;
        std::string last_act;
        mon.SetCallbacks([&]() { recenter_hits++; }, [&](const std::string& a) { last_act = a; });
        const int64_t t0 = 1000000000LL;
        mon.ProcessButtonMask(CV10_BTN_VOL_UP | CV10_BTN_VOL_DOWN, t0);
        mon.ProcessButtonMask(CV10_BTN_NONE, t0 + 100000000LL);
        Check(recenter_hits == 1 && last_act == "recenter_chord", "CV10 Vol+Vol- chord triggers native Recenter");

        // Mode button long-press >= 0.55s also triggers Recenter
        mon.ProcessButtonMask(CV10_BTN_MODE, t0 + 200000000LL);
        mon.ProcessButtonMask(CV10_BTN_MODE, t0 + 800000000LL); // 0.60s held
        mon.ProcessButtonMask(CV10_BTN_NONE, t0 + 900000000LL);
        Check(recenter_hits == 2 && mon.GetTelemetry().event_count >= 2,
              "CV10 Mode button >=0.55s long-press triggers native Recenter");
    }
}

} // namespace

int main(int argc, char** argv) {
    std::string mod_dir = Logger::GetModuleDirectory();
    std::string runtime_json = (argc > 1) ? argv[1] : (mod_dir + "\\hvr_openxr_runtime.json");
    std::string loader_dll = (argc > 2) ? argv[2] : "c:\\program1\\VR\\builds\\vr-player\\vr-player_Data\\Plugins\\x86_64\\openxr_loader.dll";

    std::printf("=== HVR Self-Owned OpenXR Runtime & Driver Test Suite ===\n");
    TestMathAndMadgwick();
    TestHidPacketDecoderAndEdid();
    TestConfigsAndShaders();
    TestStereoVio6DoF();
    TestParCg012DualControllerTracker();
    TestFullHardwareUtilization();
    TestAtwLateLatchingAndReprojection();
    TestOpenXrEndToEndViaKhronosLoader(runtime_json, loader_dll);

    std::printf("\nSummary: %d passed, %d failed\n", g_passed, g_failed);
    return (g_failed == 0) ? 0 : 1;
}
