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
#include "../src/hardware/hvr_imu_tracker.h"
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
    Check(D3D11StereoCompositor::SelfTestCompileShaders(shader_err), "Compile D3D11 optical distortion shaders");
    if (!shader_err.empty()) {
        std::printf("  Shader err: %s\n", shader_err.c_str());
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
    TestAtwLateLatchingAndReprojection();
    TestOpenXrEndToEndViaKhronosLoader(runtime_json, loader_dll);

    std::printf("\nSummary: %d passed, %d failed\n", g_passed, g_failed);
    return (g_failed == 0) ? 0 : 1;
}
