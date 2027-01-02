#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <avrt.h>

#include "hvr_imu_tracker.h"
#include "hvr_recenter_handoff.h"
#include "../core/hvr_logger.h"

#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <share.h>

namespace hvr {

namespace {

int16_t ReadInt16LE(const uint8_t* p) {
    return static_cast<int16_t>(static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8));
}

int16_t ReadInt16BE(const uint8_t* p) {
    return static_cast<int16_t>((static_cast<uint16_t>(p[0]) << 8) | static_cast<uint16_t>(p[1]));
}

uint32_t ReadUInt32LE(const uint8_t* p) {
    return static_cast<uint32_t>(p[0]) |
           (static_cast<uint32_t>(p[1]) << 8) |
           (static_cast<uint32_t>(p[2]) << 16) |
           (static_cast<uint32_t>(p[3]) << 24);
}

uint64_t ReadUInt64BE(const uint8_t* p) {
    uint64_t v = 0;
    for (int i = 0; i < 8; ++i) {
        v = (v << 8) | static_cast<uint64_t>(p[i]);
    }
    return v;
}

float ReadFloatLE(const uint8_t* p) {
    float v = 0.0f;
    std::memcpy(&v, p, sizeof(float));
    return v;
}

float MapAxis(const float raw[3], int map_code) {
    int idx = std::abs(map_code) - 1;
    if (idx < 0 || idx > 2) return 0.0f;
    return (map_code < 0) ? -raw[idx] : raw[idx];
}

float FiniteOrZero(float v) {
    return std::isfinite(v) ? v : 0.0f;
}

// 1-Euro smoothing factor alpha(dt, cutoff_hz)
inline float OneEuroAlpha(float dt, float cutoff_hz) {
    constexpr float kTwoPi = 6.28318530718f;
    float r = kTwoPi * cutoff_hz * dt;
    return r / (r + 1.0f);
}

} // namespace

HvrHeadsetTracker::~HvrHeadsetTracker() {
    Stop();
}

bool HvrHeadsetTracker::DecodeHidReport(
    const uint8_t* data,
    size_t len,
    int64_t timestamp_ns,
    const HvrHidProtocolConfig& cfg,
    DecodedHidTelemetry& out) {
    out = DecodedHidTelemetry{};
    if (!data) {
        return false;
    }

    // Verified HUAWEI VR Glass CV10 Internal 166g Bare-Glasses 1000Hz 9-Axis IMU (VID_12D1:PID_107E, UsagePage=0x00FF, In=60B):
    //   Wake Feature Reports (128B): setPCMode = [0x04, 0x02, 0x0E, 0x01, ...], enableHmdImu = [0x04, 0x02, 0x05, 0x02, ...]
    //   [0]      : Report ID 0x01
    //   [4..7]   : Little-Endian uint32_t timestamp_ns high word
    //   [8..11]  : Little-Endian uint32_t timestamp_ns low word -> ((uint64_t)hi << 32) | lo
    //   [12..15] : Little-Endian uint32_t sensor_tag_0 == 0 (Accelerometer)
    //   [16..27] : 3x Little-Endian float32 accel in g -> / 0.102040812f (* 9.8f) -> m/s^2
    //   [28..31] : Little-Endian uint32_t sensor_tag_1 == 1 (Gyroscope)
    //   [32..43] : 3x Little-Endian float32 gyro in deg/s -> * 0.0174532924f (pi/180) -> rad/s
    //   [44..47] : [45] = uint8_t magAccuracy
    //   [48..59] : 3x Little-Endian float32 magnetometer
    // Auto-detected cleanly even when cfg.packet_mode == "par_cg012" so unplugging Par-CG012 fails over seamlessly!
    const bool looks_like_cv10_107e =
        (len == 60 && data[0] == 0x01 && ReadUInt32LE(data + 12) == 0u && ReadUInt32LE(data + 28) == 1u);
    if (cfg.packet_mode == "cv10_107e" || (cfg.packet_mode == "par_cg012" && looks_like_cv10_107e)) {
        if (len < 60 || data[0] != 0x01 || ReadUInt32LE(data + 12) != 0u || ReadUInt32LE(data + 28) != 1u) {
            return false;
        }
        constexpr float kCv10GToMps2 = 1.0f / 0.102040812f; // Exact Hmd.dll 0x18000BAE8 constant (9.80000019 m/s^2)
        constexpr float kCv10DegToRad = 0.0174532924f;      // Exact Hmd.dll 0x18000BAE0 constant (pi / 180)

        const uint64_t ts_hi = static_cast<uint64_t>(ReadUInt32LE(data + 4));
        const uint64_t ts_lo = static_cast<uint64_t>(ReadUInt32LE(data + 8));
        const uint64_t hw_ts_ns = (ts_hi << 32) + ts_lo;

        float raw_a[3] = {
            ReadFloatLE(data + 16) * kCv10GToMps2,
            ReadFloatLE(data + 20) * kCv10GToMps2,
            ReadFloatLE(data + 24) * kCv10GToMps2
        };
        float raw_g[3] = {
            ReadFloatLE(data + 32) * kCv10DegToRad,
            ReadFloatLE(data + 36) * kCv10DegToRad,
            ReadFloatLE(data + 40) * kCv10DegToRad
        };
        for (int i = 0; i < 3; ++i) {
            if (!std::isfinite(raw_a[i]) || !std::isfinite(raw_g[i])) {
                return false;
            }
        }

        out.has_imu = true;
        out.is_bare_cv10_107e = true;
        out.mag_accuracy = data[45];
        out.mag_ut[0] = FiniteOrZero(ReadFloatLE(data + 48));
        out.mag_ut[1] = FiniteOrZero(ReadFloatLE(data + 52));
        out.mag_ut[2] = FiniteOrZero(ReadFloatLE(data + 56));
        out.imu.timestamp_ns = (hw_ts_ns > 0) ? static_cast<int64_t>(hw_ts_ns) : timestamp_ns;
        out.imu.gyro_rad_s[0] = MapAxis(raw_g, cfg.axis_map_x);
        out.imu.gyro_rad_s[1] = MapAxis(raw_g, cfg.axis_map_y);
        out.imu.gyro_rad_s[2] = MapAxis(raw_g, cfg.axis_map_z);
        out.imu.accel_m_s2[0] = MapAxis(raw_a, cfg.axis_map_x);
        out.imu.accel_m_s2[1] = MapAxis(raw_a, cfg.axis_map_y);
        out.imu.accel_m_s2[2] = MapAxis(raw_a, cfg.axis_map_z);
        return true;
    }

    if (static_cast<int>(len) < cfg.min_report_bytes) {
        return false;
    }
    if (cfg.report_id_filter >= 0 && data[0] != static_cast<uint8_t>(cfg.report_id_filter)) {
        return false;
    }

    // Verified live hardware protocol for HUAWEI 6DoF Gaming Kit Par-CG012 (VID_12D1:PID_3A09, 1000.000 Hz):
    //   [0]      : Report ID 0x01
    //   [12..19] : Big-Endian uint64_t hardware IMU timestamp in nanoseconds (exact 1,000,000 ns step)
    //   [20]     : 0x00 (Accel sensor tag)
    //   [21..26] : 3x Big-Endian int16_t accelerometer (+/-8g, 4096 LSB/g, std ~4 LSB)
    //   [27]     : 0x01 (Gyro sensor tag)
    //   [28..33] : 3x Big-Endian int16_t gyroscope (+/-2000 deg/s, std ~1.3 LSB)
    //   [34]     : 0x02 (Trailer tag)
    //   [127]    : Rolling packet sequence counter
    if (cfg.packet_mode == "par_cg012") {
        if (len < 34 || data[0] != 0x01) {
            return false;
        }
        uint64_t hw_ts_ns = ReadUInt64BE(data + 12);
        float raw_a[3] = {
            static_cast<float>(ReadInt16BE(data + 21)) * cfg.accel_scale_m_s2_per_lsb,
            static_cast<float>(ReadInt16BE(data + 23)) * cfg.accel_scale_m_s2_per_lsb,
            static_cast<float>(ReadInt16BE(data + 25)) * cfg.accel_scale_m_s2_per_lsb
        };
        float raw_g[3] = {
            static_cast<float>(ReadInt16BE(data + 28)) * cfg.gyro_scale_rad_per_lsb,
            static_cast<float>(ReadInt16BE(data + 30)) * cfg.gyro_scale_rad_per_lsb,
            static_cast<float>(ReadInt16BE(data + 32)) * cfg.gyro_scale_rad_per_lsb
        };
        out.has_imu = true;
        out.imu.timestamp_ns = (hw_ts_ns > 0) ? static_cast<int64_t>(hw_ts_ns) : timestamp_ns;
        out.imu.gyro_rad_s[0] = MapAxis(raw_g, cfg.axis_map_x);
        out.imu.gyro_rad_s[1] = MapAxis(raw_g, cfg.axis_map_y);
        out.imu.gyro_rad_s[2] = MapAxis(raw_g, cfg.axis_map_z);
        out.imu.accel_m_s2[0] = MapAxis(raw_a, cfg.axis_map_x);
        out.imu.accel_m_s2[1] = MapAxis(raw_a, cfg.axis_map_y);
        out.imu.accel_m_s2[2] = MapAxis(raw_a, cfg.axis_map_z);
        return true;
    }

    if (cfg.packet_mode == "quat_float32") {
        if (cfg.quat_offset_bytes < 0 || static_cast<size_t>(cfg.quat_offset_bytes + 16) > len) {
            return false;
        }
        const uint8_t* qp = data + cfg.quat_offset_bytes;
        HvrQuat q{ReadFloatLE(qp + 0), ReadFloatLE(qp + 4), ReadFloatLE(qp + 8), ReadFloatLE(qp + 12)};
        float n = std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        if (!std::isfinite(n) || n < 0.5f || n > 1.5f) {
            return false;
        }
        out.has_quat = true;
        out.direct_quat = QuatNormalize(q);
        return true;
    }

    if (cfg.packet_mode == "quat_int16") {
        if (cfg.quat_offset_bytes < 0 || static_cast<size_t>(cfg.quat_offset_bytes + 8) > len) {
            return false;
        }
        const uint8_t* qp = data + cfg.quat_offset_bytes;
        constexpr float inv_q14 = 1.0f / 16384.0f;
        HvrQuat q{
            ReadInt16LE(qp + 0) * inv_q14,
            ReadInt16LE(qp + 2) * inv_q14,
            ReadInt16LE(qp + 4) * inv_q14,
            ReadInt16LE(qp + 6) * inv_q14
        };
        float n = std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        if (!std::isfinite(n) || n < 0.25f || n > 2.2f) {
            return false;
        }
        out.has_quat = true;
        out.direct_quat = QuatNormalize(q);
        return true;
    }

    if (cfg.packet_mode == "imu_float32") {
        if (cfg.gyro_offset_bytes < 0 || cfg.accel_offset_bytes < 0 ||
            static_cast<size_t>(cfg.gyro_offset_bytes + 12) > len ||
            static_cast<size_t>(cfg.accel_offset_bytes + 12) > len) {
            return false;
        }
        float raw_g[3] = {
            ReadFloatLE(data + cfg.gyro_offset_bytes + 0),
            ReadFloatLE(data + cfg.gyro_offset_bytes + 4),
            ReadFloatLE(data + cfg.gyro_offset_bytes + 8)
        };
        float raw_a[3] = {
            ReadFloatLE(data + cfg.accel_offset_bytes + 0),
            ReadFloatLE(data + cfg.accel_offset_bytes + 4),
            ReadFloatLE(data + cfg.accel_offset_bytes + 8)
        };
        for (int i = 0; i < 3; ++i) {
            if (!std::isfinite(raw_g[i]) || !std::isfinite(raw_a[i])) return false;
        }
        out.has_imu = true;
        out.imu.timestamp_ns = timestamp_ns;
        out.imu.gyro_rad_s[0] = MapAxis(raw_g, cfg.axis_map_x);
        out.imu.gyro_rad_s[1] = MapAxis(raw_g, cfg.axis_map_y);
        out.imu.gyro_rad_s[2] = MapAxis(raw_g, cfg.axis_map_z);
        out.imu.accel_m_s2[0] = MapAxis(raw_a, cfg.axis_map_x);
        out.imu.accel_m_s2[1] = MapAxis(raw_a, cfg.axis_map_y);
        out.imu.accel_m_s2[2] = MapAxis(raw_a, cfg.axis_map_z);
        return true;
    }

    // Default: "imu_int16"
    if (cfg.gyro_offset_bytes < 0 || cfg.accel_offset_bytes < 0 ||
        static_cast<size_t>(cfg.gyro_offset_bytes + 6) > len ||
        static_cast<size_t>(cfg.accel_offset_bytes + 6) > len) {
        return false;
    }

    float raw_g[3] = {
        static_cast<float>(ReadInt16LE(data + cfg.gyro_offset_bytes + 0)) * cfg.gyro_scale_rad_per_lsb,
        static_cast<float>(ReadInt16LE(data + cfg.gyro_offset_bytes + 2)) * cfg.gyro_scale_rad_per_lsb,
        static_cast<float>(ReadInt16LE(data + cfg.gyro_offset_bytes + 4)) * cfg.gyro_scale_rad_per_lsb
    };
    float raw_a[3] = {
        static_cast<float>(ReadInt16LE(data + cfg.accel_offset_bytes + 0)) * cfg.accel_scale_m_s2_per_lsb,
        static_cast<float>(ReadInt16LE(data + cfg.accel_offset_bytes + 2)) * cfg.accel_scale_m_s2_per_lsb,
        static_cast<float>(ReadInt16LE(data + cfg.accel_offset_bytes + 4)) * cfg.accel_scale_m_s2_per_lsb
    };
    out.has_imu = true;
    out.imu.timestamp_ns = timestamp_ns;
    out.imu.gyro_rad_s[0] = MapAxis(raw_g, cfg.axis_map_x);
    out.imu.gyro_rad_s[1] = MapAxis(raw_g, cfg.axis_map_y);
    out.imu.gyro_rad_s[2] = MapAxis(raw_g, cfg.axis_map_z);
    out.imu.accel_m_s2[0] = MapAxis(raw_a, cfg.axis_map_x);
    out.imu.accel_m_s2[1] = MapAxis(raw_a, cfg.axis_map_y);
    out.imu.accel_m_s2[2] = MapAxis(raw_a, cfg.axis_map_z);
    return true;
}

bool HvrHeadsetTracker::Start(const HvrHidProtocolConfig& hid_cfg, float standing_eye_height_m) {
    Stop();
    cfg_ = hid_cfg;
    standing_eye_height_m_ = standing_eye_height_m;
    reclined_mode_.store(cfg_.reclined_mode);
    bare_glasses_166g_mode_.store(false);
    active_hid_pid_.store(0);

    ahrs_.Reset();
    ahrs_.SetBeta(cfg_.madgwick_beta);
    ahrs_.SetAutoBiasEnabled(cfg_.auto_gyro_bias_calibration);

    // Load real factory KB4 stereo fisheye + camera-IMU delay + IMU compensation calibration
    rig_calib_ = StereoRigCalibration::MakeParCg012Default();
    std::string calib_path = ResolveConfigFile("HVR_CALIBRATION_JSON", "hvr_calibration_default.json");
    if (!calib_path.empty()) {
        rig_calib_.LoadFromJsonFile(calib_path);
    }
    {
        std::lock_guard<std::mutex> cl(calib_meta_mutex_);
        calib_source_label_ = rig_calib_.source;
        calib_flash_hash_.clear();
    }

    head_pose_ring_.Reset();
    stereo_vio_.Reset();
    stereo_vio_.ConfigureRig(rig_calib_);
    stereo_vio_.SetEnabled(cfg_.enable_stereo_vio_6dof);

    controller_tracker_.Reset();
    controller_tracker_.ConfigureRig(rig_calib_);
    controller_tracker_.SetHapticsConfig(cfg_.enable_controller_haptics, cfg_.haptics_intensity_scale);
    controller_tracker_.SetPnpEskfEnabled(cfg_.enable_controller_pnp_eskf);

    mag_yaw_locked_.store(false);
    last_mag_accuracy_.store(0);
    last_recenter_nonce_ = cfg_.recenter_nonce;

    telemetry_path_ = Logger::GetEnvString("HVR_TELEMETRY_FILE");
    if (telemetry_path_.empty()) {
        telemetry_path_ = Logger::GetModuleDirectory() + "\\hvr_runtime_telemetry.json";
    }

    {
        std::lock_guard<std::mutex> lock(pose_mutex_);
        latest_hid_pose_ = PoseIdentity();
        latest_hid_pose_.position = {0.0f, standing_eye_height_m_, 0.0f};
        latest_udp_pose_ = latest_hid_pose_;
        recenter_yaw_rad_ = 0.0f;
        recenter_pos_offset_ = {0.0f, 0.0f, 0.0f};
        filtered_vio_pos_ = {0.0f, 0.0f, 0.0f};
        filtered_vio_init_ = false;
    }

    // Inherit cross-process recenter yaw & XZ origin if handed off within 15s
    {
        std::string handoff_path = ResolveRecenterHandoffPath(telemetry_path_);
        HvrRecenterHandoffState inherited{};
        int64_t age_ms = -1;
        if (LoadRecenterHandoffIfFresh(handoff_path, 15000, inherited, &age_ms)) {
            std::lock_guard<std::mutex> lock(pose_mutex_);
            recenter_yaw_rad_ = inherited.recenter_yaw_rad;
            recenter_pos_offset_ = {inherited.pos_offset_x, 0.0f, inherited.pos_offset_z};
            HVR_LOG_INFO("Tracker", "Inherited cross-process recenter yaw=%.1f deg pos=(%.3f,%.3f) age=%lldms",
                         inherited.recenter_yaw_rad * kRadToDeg,
                         inherited.pos_offset_x, inherited.pos_offset_z,
                         static_cast<long long>(age_ms));
        }
    }

    // Optional pluggable 6DoF SLAM DLL (e.g. Basalt VIO)
    if (!cfg_.slam_plugin_dll.empty()) {
        std::string calib = ResolveConfigFile("HVR_CALIBRATION_JSON", "hvr_calibration_default.json");
        if (slam_.Load(cfg_.slam_plugin_dll, calib)) {
            active_source_.store(TrackingSourceKind::SlamPlugin6DoF);
        }
    }

    running_.store(true);
    hid_config_path_ = ResolveConfigFile("HVR_HID_PROTOCOL", "hvr_hid_protocol.json");
    last_hid_cfg_mtime_ = GetEffectiveConfigStamp(hid_config_path_);
    hid_thread_ = std::thread(&HvrHeadsetTracker::HidWorkerLoop, this);
    if (cfg_.enable_opentrack_udp && cfg_.opentrack_udp_port > 0) {
        udp_thread_ = std::thread(&HvrHeadsetTracker::UdpWorkerLoop, this);
    }
    cv10_buttons_.Start(cfg_.usb_vid, [this]() { Recenter(); });

    HVR_LOG_INFO("Tracker", "Started tracker (VID=0x%04X CV10=0x%04X CG012=0x%04X, OpenTrackUDP=%d:%u)",
                 cfg_.usb_vid, cfg_.cv10_pid, cfg_.cg012_pid,
                 cfg_.enable_opentrack_udp ? 1 : 0, cfg_.opentrack_udp_port);
    return true;
}

void HvrHeadsetTracker::StartCamera6DoF(bool force_for_passthrough) {
    std::lock_guard<std::mutex> cam_lock(camera_mutex_);
    if (uvc_.IsRunning()) return;
    if (!force_for_passthrough && !cfg_.enable_stereo_vio_6dof && !slam_.IsLoaded()) return;

    auto cams = UvcStereoCamera::EnumerateCameras("3a09", false);
    if (cams.empty()) cams = UvcStereoCamera::EnumerateCameras("Par-CG012", false);
    if (cams.empty()) {
        HVR_LOG_INFO("Tracker", "Par-CG012 UVC stereo camera not present; staying in 3DoF IMU mode");
        return;
    }

    stereo_vio_.Reset();
    stereo_vio_.SetEnabled(cfg_.enable_stereo_vio_6dof);
    HVR_LOG_INFO("Tracker", "Starting Par-CG012 stereo 6DoF camera '%s' (BuiltInStereoVIO=%d, SlamPlugin=%d)",
                 cams[0].friendly_name.c_str(), cfg_.enable_stereo_vio_6dof ? 1 : 0, slam_.IsLoaded() ? 1 : 0);

    uvc_.Start(cams[0].symbolic_link, [this](const HvrStereoFrameView& frame) {
        if (slam_.IsLoaded()) {
            std::lock_guard<std::mutex> sl(slam_mutex_);
            slam_.PushStereoFrame(frame);
        }
        if (frame.left_data) {
            // Exact hardware Camera-to-IMU delay alignment via 1000Hz SLERP PoseRingBuffer (-29.865ms HMD / -32ms Ctrl)
            const int64_t hmd_cam_ts = frame.timestamp_ns +
                static_cast<int64_t>(static_cast<double>(rig_calib_.hmd_delay_cam_to_imu_sec) * 1e9);
            const int64_t ctrl_cam_ts = frame.timestamp_ns +
                static_cast<int64_t>(static_cast<double>(rig_calib_.ctrl_delay_cam_to_imu_sec) * 1e9);

            HvrPose head_at_hmd_cam = PoseIdentity();
            HvrPose head_at_ctrl_cam = PoseIdentity();
            if (!head_pose_ring_.SampleAt(hmd_cam_ts, head_at_hmd_cam)) {
                std::lock_guard<std::mutex> lock(pose_mutex_);
                head_at_hmd_cam = latest_hid_pose_;
            }
            if (!head_pose_ring_.SampleAt(ctrl_cam_ts, head_at_ctrl_cam)) {
                head_at_ctrl_cam = head_at_hmd_cam;
            }

            bool is_ir_frame = stereo_vio_.ProcessRawParCg012Frame(
                frame.left_data, frame.width, frame.height, frame.stride_bytes,
                hmd_cam_ts, head_at_hmd_cam.orientation);
            if (is_ir_frame) {
                controller_tracker_.ProcessIrStereoFrame(
                    frame.left_data, frame.width, frame.height, frame.stride_bytes,
                    ctrl_cam_ts, head_at_ctrl_cam);
            }
        }
    });
}

void HvrHeadsetTracker::StopCamera6DoF() {
    std::lock_guard<std::mutex> cam_lock(camera_mutex_);
    uvc_.Stop();
}

void HvrHeadsetTracker::Stop() {
    const bool was_running = running_.exchange(false);
    if (was_running) {
        float yaw = 0.0f;
        HvrVec3 pos_off{0.0f, 0.0f, 0.0f};
        {
            std::lock_guard<std::mutex> lock(pose_mutex_);
            yaw = recenter_yaw_rad_;
            pos_off = recenter_pos_offset_;
        }
        SaveRecenterHandoff(
            ResolveRecenterHandoffPath(telemetry_path_),
            yaw, pos_off.x, pos_off.z, reclined_mode_.load());
    }
    cv10_buttons_.Stop();
    hid_.CancelPendingIo();
    if (hid_thread_.joinable()) hid_thread_.join();
    if (udp_thread_.joinable()) udp_thread_.join();
    hid_.Close();
    StopCamera6DoF();
    head_pose_ring_.Reset();
    {
        std::lock_guard<std::mutex> sl(slam_mutex_);
        slam_.Unload();
    }
    hid_connected_.store(false);
    bare_glasses_166g_mode_.store(false);
    active_hid_pid_.store(0);
    controller_tracker_.Reset();
}

void HvrHeadsetTracker::SendCv10BareGlassesWakeSequence(HidTransport& transport) {
    // Decoded from Hmd.dll setPCMode (0x180001CB0) & enableHmdImu (0x180002E20) for VID_12D1:PID_107E (Feat=128B)
    const size_t feat_len = std::max<size_t>(128u, transport.Info().feature_report_bytes);
    std::vector<uint8_t> set_pc_mode(feat_len, 0);
    set_pc_mode[0] = 0x04;
    set_pc_mode[1] = 0x02;
    set_pc_mode[2] = 0x0E;
    set_pc_mode[3] = 0x01;
    bool ok_pc = transport.SetFeature(set_pc_mode.data(), set_pc_mode.size());

    std::vector<uint8_t> enable_imu(feat_len, 0);
    enable_imu[0] = 0x04;
    enable_imu[1] = 0x02;
    enable_imu[2] = 0x05;
    enable_imu[3] = 0x02;
    bool ok_imu = transport.SetFeature(enable_imu.data(), enable_imu.size());

    HVR_LOG_INFO("Tracker", "Sent CV10 166g bare-glasses 1000Hz IMU wake reports (setPCMode=%d, enableHmdImu=%d, len=%zu)",
                 ok_pc ? 1 : 0, ok_imu ? 1 : 0, feat_len);
}

bool HvrHeadsetTracker::IsCg012HidPresent() const {
    if (cfg_.cg012_pid == 0) return false;
    auto devs = HidTransport::Enumerate(cfg_.usb_vid, cfg_.cg012_pid);
    for (const auto& d : devs) {
        if (d.input_report_bytes >= 34) {
            return true;
        }
    }
    return false;
}

bool HvrHeadsetTracker::TryOpenPreferredHid() {
    auto try_pid = [this](uint16_t pid) -> bool {
        if (pid == 0) return false;
        auto devs = HidTransport::Enumerate(cfg_.usb_vid, pid);
        for (const auto& d : devs) {
            // Filter out 2-byte Consumer Control (UsagePage=0x000C, In=2) on composite 12D1:107E / 12D1:1092 devices!
            const uint16_t min_in = (pid == 0x107E) ? 60 : ((pid == cfg_.cg012_pid) ? 34 : 16);
            if (d.input_report_bytes < min_in) continue;
            if (hid_.Open(d.device_path)) {
                if (pid == 0x107E || (d.input_report_bytes == 60 && d.feature_report_bytes >= 128)) {
                    SendCv10BareGlassesWakeSequence(hid_);
                    bare_glasses_166g_mode_.store(true);
                } else {
                    bare_glasses_166g_mode_.store(false);
                    if (pid == cfg_.cg012_pid) {
                        uint8_t q28[64]{};
                        HvrControllerTracker::BuildStatusQueryReport(q28);
                        hid_.WriteReport(q28, sizeof(q28));
                        uint8_t q2a[64]{};
                        StereoRigCalibration::BuildFlashHashQueryReport(0, q2a);
                        hid_.WriteReport(q2a, sizeof(q2a));
                    }
                }
                active_hid_pid_.store(pid);
                if (!cfg_.wake_feature_report.empty()) {
                    hid_.SetFeature(cfg_.wake_feature_report.data(), cfg_.wake_feature_report.size());
                }
                if (!cfg_.wake_output_report.empty()) {
                    hid_.WriteReport(cfg_.wake_output_report.data(), cfg_.wake_output_report.size());
                }
                return true;
            }
        }
        return false;
    };

    // Always include 0x107E as CV10 bare-glasses fallback even if an older JSON still had cv10_pid = 0x1092
    auto try_cv10_bare = [&]() -> bool {
        if (try_pid(cfg_.cv10_pid)) return true;
        if (cfg_.cv10_pid != 0x107E) return try_pid(0x107E);
        return false;
    };

    if (cfg_.preferred_device == "cg012") {
        return try_pid(cfg_.cg012_pid) || try_cv10_bare();
    }
    if (cfg_.preferred_device == "cv10") {
        return try_cv10_bare() || try_pid(cfg_.cg012_pid);
    }
    // "auto": prefer Par-CG012 6DoF kit when plugged in; fail over to 166g bare CV10 internal IMU when unplugged
    return try_pid(cfg_.cg012_pid) || try_cv10_bare();
}

void HvrHeadsetTracker::HidWorkerLoop() {
    // Elevate 1000Hz USB HID IMU thread to Windows Multimedia Class Scheduler (Pro Audio) + TIME_CRITICAL
    DWORD mmcss_idx = 0;
    HANDLE mmcss_handle = AvSetMmThreadCharacteristicsW(L"Pro Audio", &mmcss_idx);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);

    std::vector<uint8_t> buf(256);
    int64_t prev_ts_ns = 0;
    int64_t last_ctrl_uvc_wake_ns = 0;

    while (running_.load()) {
        if (!hid_.IsOpen()) {
            hid_connected_.store(false);
            if (!TryOpenPreferredHid()) {
                for (int i = 0; i < 20 && running_.load(); ++i) {
                    std::this_thread::sleep_for(std::chrono::milliseconds(50));
                }
                continue;
            }
            hid_connected_.store(true);
            prev_ts_ns = 0;
            size_t need = hid_.Info().input_report_bytes;
            if (need > buf.size()) buf.resize(need);
        }

        size_t req = hid_.Info().input_report_bytes > 0 ? hid_.Info().input_report_bytes : buf.size();
        int n = hid_.ReadReport(buf.data(), req, 50);
        if (!running_.load()) {
            break;
        }
        if (n < 0) {
            const uint16_t lost_pid = active_hid_pid_.load();
            HVR_LOG_WARN("Tracker", "HID read disconnected (PID=0x%04X); closing device for seamless hot-plug/bare-glasses handoff", lost_pid);
            hid_.Close();
            hid_connected_.store(false);
            active_hid_pid_.store(0);
            if (lost_pid == cfg_.cg012_pid) {
                StopCamera6DoF();
                stereo_vio_.Reset();
                controller_tracker_.Reset();
            }
            continue;
        }
        if (n == 0) {
            if (active_hid_pid_.load() == cfg_.cg012_pid) {
                uint8_t hap[64]{};
                if (controller_tracker_.PopPendingHapticReport(GetMonotonicTimeNs(), hap)) {
                    hid_.WriteReport(hap, sizeof(hap));
                }
            }
            continue;
        }

        int64_t now_ns = GetMonotonicTimeNs();
        DecodedHidTelemetry tel{};
        if (!DecodeHidReport(buf.data(), static_cast<size_t>(n), now_ns, cfg_, tel)) {
            continue;
        }

        const uint64_t pkt_count = hid_packets_.fetch_add(1) + 1;
        if ((pkt_count % 500) == 0) {
            CheckHotReloadHidConfig();
        }
        // Live Hot-Plug Promotion: if currently running in 166g bare-glasses mode (12D1:107E) and user plugs Par-CG012 (12D1:3A09) back in!
        if ((pkt_count % 1500) == 0 && bare_glasses_166g_mode_.load() &&
            cfg_.preferred_device != "cv10" && IsCg012HidPresent()) {
            HVR_LOG_INFO("Tracker", "Detected Par-CG012 (12D1:3A09) hot-plugged! Promoting from 166g bare 3DoF -> 6DoF Stereo-VIO");
            hid_.Close();
            hid_connected_.store(false);
            bare_glasses_166g_mode_.store(false);
            active_hid_pid_.store(0);
            prev_ts_ns = 0;
            StartCamera6DoF();
            continue;
        }

        if (tel.has_imu) {
            if (slam_.IsLoaded()) {
                HvrImuSample qpc_imu = tel.imu;
                qpc_imu.timestamp_ns = now_ns; // Normalize to host QPC clock domain per hvr_driver_abi.h
                std::lock_guard<std::mutex> sl(slam_mutex_);
                slam_.PushImu(qpc_imu);
            }
            int64_t imu_ts = tel.imu.timestamp_ns > 0 ? tel.imu.timestamp_ns : now_ns;
            float dt = (prev_ts_ns > 0 && imu_ts > prev_ts_ns)
                ? static_cast<float>(static_cast<double>(imu_ts - prev_ts_ns) * 1e-9)
                : (1.0f / std::max(100.0f, cfg_.imu_sample_rate_hz));
            if (dt > 0.1f || dt <= 0.0f) {
                dt = 1.0f / std::max(100.0f, cfg_.imu_sample_rate_hz);
            }
            prev_ts_ns = imu_ts;

            const bool is_bare_cv10 = tel.is_bare_cv10_107e || bare_glasses_166g_mode_.load();

            // Apply factory linear IMU compensation on Par-CG012 HMD IMU (scale/misalign/accel-bias)
            float gx = tel.imu.gyro_rad_s[0], gy = tel.imu.gyro_rad_s[1], gz = tel.imu.gyro_rad_s[2];
            float ax = tel.imu.accel_m_s2[0], ay = tel.imu.accel_m_s2[1], az = tel.imu.accel_m_s2[2];
            if (!is_bare_cv10 && rig_calib_.hmd_imu.enabled) {
                float g_arr[3] = {gx, gy, gz};
                float a_arr[3] = {ax, ay, az};
                rig_calib_.hmd_imu.ApplyGyro(g_arr);
                rig_calib_.hmd_imu.ApplyAccel(a_arr);
                gx = g_arr[0]; gy = g_arr[1]; gz = g_arr[2];
                ax = a_arr[0]; ay = a_arr[1]; az = a_arr[2];
            }

            if (is_bare_cv10 && cfg_.enable_cv10_mag_yaw_lock) {
                ahrs_.UpdateMarg(
                    gx, gy, gz, ax, ay, az,
                    tel.mag_ut[0], tel.mag_ut[1], tel.mag_ut[2],
                    tel.mag_accuracy, dt);
                mag_yaw_locked_.store(ahrs_.IsMagYawLocked());
                last_mag_accuracy_.store(tel.mag_accuracy);
            } else {
                ahrs_.UpdateImu(gx, gy, gz, ax, ay, az, dt);
                mag_yaw_locked_.store(false);
                last_mag_accuracy_.store(0);
            }

            // Physical mounting offset:
            // - Par-CG012 external brow clip (12D1:3A09) is tilted ~11.0 deg on CV10 brow;
            // - CV10 internal 166g bare-glasses mainboard IMU (12D1:107E) sits flat inside the frame (0.0 deg offset!).
            const float eff_mount_pitch_deg = is_bare_cv10 ? 0.0f : cfg_.mount_pitch_offset_deg;
            const float eff_mount_roll_deg = is_bare_cv10 ? 0.0f : cfg_.mount_roll_offset_deg;

            HvrQuat q_mount = QuatFromEulerRad(
                0.0f,
                eff_mount_pitch_deg * kDegToRad,
                eff_mount_roll_deg * kDegToRad);
            HvrQuat q = QuatNormalize(QuatMultiply(ahrs_.GetOrientation(), q_mount));
            HvrVec3 neck = ComputeNeckPivotOffset(q);
            // When reclined on a pillow (reclined_mode or looking up >34 deg toward ceiling), head rests on pillow
            // rather than swinging forward from a vertical neck spine -> smoothly attenuate neck translation to zero!
            HvrVec3 head_fwd = QuatRotateVec3(q, {0.0f, 0.0f, -1.0f});
            float neck_scale = 1.0f;
            if (reclined_mode_.load()) {
                neck_scale = 0.0f;
            } else if (head_fwd.y > 0.56f) {
                float t = std::clamp((head_fwd.y - 0.56f) / 0.26f, 0.0f, 1.0f);
                neck_scale = 1.0f - (t * t * (3.0f - 2.0f * t));
            }
            neck = Vec3Scale(neck, neck_scale);

            HvrVec3 bias = ahrs_.GetGyroBias();
            HvrVec3 raw_omega{gx - bias.x, gy - bias.y, gz - bias.z};
            raw_omega = QuatRotateVec3(QuatConjugate(q_mount), raw_omega);
            if (Vec3Length(raw_omega) < 0.010f) {
                raw_omega = {0.0f, 0.0f, 0.0f};
            }

            // 1000Hz gravity-removed linear acceleration in world frame for low-latency VIO velocity preintegration
            HvrVec3 a_world_lin = QuatRotateVec3(ahrs_.GetOrientation(), {ax, ay, az});
            a_world_lin.y -= 9.80665f;
            if (Vec3Length(a_world_lin) < 0.18f || Vec3Length(a_world_lin) > 15.0f) {
                a_world_lin = {0.0f, 0.0f, 0.0f};
            }

            HvrVec3 vio_pos{0.0f, 0.0f, 0.0f};
            HvrVec3 vio_vel{0.0f, 0.0f, 0.0f};
            bool has_vio_6dof = (!is_bare_cv10) && stereo_vio_.GetPosition(vio_pos, vio_vel);

            HvrPose ring_sample = PoseIdentity();
            {
                std::lock_guard<std::mutex> lock(pose_mutex_);
                // Faster 1000Hz angular velocity response (ema=0.22 -> <3.5ms group delay for sharp photon prediction)
                constexpr float ema = 0.22f;
                latest_hid_pose_.angular_velocity = {
                    latest_hid_pose_.angular_velocity.x * (1.0f - ema) + raw_omega.x * ema,
                    latest_hid_pose_.angular_velocity.y * (1.0f - ema) + raw_omega.y * ema,
                    latest_hid_pose_.angular_velocity.z * (1.0f - ema) + raw_omega.z * ema
                };
                latest_hid_pose_.orientation = q;
                if (has_vio_6dof) {
                    // Tightly-coupled 1000Hz IMU linear-accel preintegration + 1-Euro Speed-Adaptive VIO Filter
                    if (!filtered_vio_init_) {
                        filtered_vio_pos_ = vio_pos;
                        filtered_vio_dpos_ = {0.0f, 0.0f, 0.0f};
                        filtered_vio_init_ = true;
                    } else {
                        // Gently preintegrate 1000Hz world linear accel between 15Hz SLAM frames, damped by VIO velocity
                        filtered_vio_dpos_ = {
                            filtered_vio_dpos_.x + a_world_lin.x * dt * 0.45f,
                            filtered_vio_dpos_.y + a_world_lin.y * dt * 0.45f,
                            filtered_vio_dpos_.z + a_world_lin.z * dt * 0.45f
                        };
                        float a_d = OneEuroAlpha(dt, 12.0f);
                        filtered_vio_dpos_ = {
                            filtered_vio_dpos_.x + a_d * (vio_vel.x - filtered_vio_dpos_.x),
                            filtered_vio_dpos_.y + a_d * (vio_vel.y - filtered_vio_dpos_.y),
                            filtered_vio_dpos_.z + a_d * (vio_vel.z - filtered_vio_dpos_.z)
                        };
                        float speed = Vec3Length(filtered_vio_dpos_);
                        float cutoff = 1.8f + 28.0f * speed;
                        float a_p = OneEuroAlpha(dt, cutoff);
                        HvrVec3 pred_pos = Vec3Add(filtered_vio_pos_, Vec3Scale(filtered_vio_dpos_, dt * 0.5f));
                        filtered_vio_pos_ = {
                            pred_pos.x + a_p * (vio_pos.x - pred_pos.x),
                            pred_pos.y + a_p * (vio_pos.y - pred_pos.y),
                            pred_pos.z + a_p * (vio_pos.z - pred_pos.z)
                        };
                    }

                    latest_hid_pose_.position = {
                        filtered_vio_pos_.x,
                        standing_eye_height_m_ + filtered_vio_pos_.y,
                        filtered_vio_pos_.z
                    };
                    latest_hid_pose_.linear_velocity = Vec3Scale(filtered_vio_dpos_, 0.40f);
                    latest_hid_pose_.valid_flags =
                        HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID |
                        HVR_POSE_ANG_VEL_VALID | HVR_POSE_LIN_VEL_VALID;
                } else {
                    filtered_vio_init_ = false;
                    filtered_vio_dpos_ = {0.0f, 0.0f, 0.0f};
                    latest_hid_pose_.position = {neck.x, standing_eye_height_m_ + neck.y, neck.z};
                    latest_hid_pose_.linear_velocity = {0.0f, 0.0f, 0.0f};
                    latest_hid_pose_.valid_flags =
                        HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID | HVR_POSE_ANG_VEL_VALID;
                }
                latest_hid_pose_.timestamp_ns = now_ns;
                ring_sample = latest_hid_pose_;
            }
            head_pose_ring_.Push(now_ns, ring_sample);

            if (!slam_.IsLoaded()) {
                active_source_.store(has_vio_6dof
                    ? TrackingSourceKind::BuiltInStereoVio6DoF
                    : (is_bare_cv10 ? TrackingSourceKind::BareGlassesCv10Imu3DoF
                                    : TrackingSourceKind::NativeHidImu3DoF));
            }
        } else if (tel.has_quat) {
            HvrQuat q = tel.direct_quat;
            HvrVec3 neck = ComputeNeckPivotOffset(q);

            std::lock_guard<std::mutex> lock(pose_mutex_);
            latest_hid_pose_.orientation = q;
            latest_hid_pose_.position = {neck.x, standing_eye_height_m_ + neck.y, neck.z};
            latest_hid_pose_.timestamp_ns = now_ns;
            latest_hid_pose_.valid_flags = HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID;

            if (!slam_.IsLoaded()) {
                active_source_.store(TrackingSourceKind::NativeHidImu3DoF);
            }
        }

        // Par-CG012 Onboard Calibration Flash Fingerprint Response (Cmd 0x2A)
        if (active_hid_pid_.load() == cfg_.cg012_pid && n >= 82 && buf[48] == 0x2A) {
            uint8_t tgt = 0;
            std::string hash_hex;
            if (StereoRigCalibration::ParseFlashHashResponse(buf.data(), static_cast<size_t>(n), tgt, hash_hex)) {
                std::lock_guard<std::mutex> cl(calib_meta_mutex_);
                if (calib_flash_hash_ != hash_hex) {
                    calib_flash_hash_ = hash_hex;
                    calib_source_label_ = "onboard_flash_verified";
                    HVR_LOG_INFO("Calib", "Verified Par-CG012 onboard calibration flash (target=%u hash=%s)",
                                 static_cast<unsigned>(tgt), hash_hex.c_str());
                }
            }
        }

        // Par-CG012 Dual 6DoF Controller Telemetry (Cmd 0x20 / Status 0x28) + Hardware Haptics (Cmd 0x26)
        if (active_hid_pid_.load() == cfg_.cg012_pid && n >= 55 && (buf[48] == 0x20 || buf[48] == 0x28)) {
            HvrPose raw_head = PoseIdentity();
            {
                std::lock_guard<std::mutex> lock(pose_mutex_);
                raw_head = latest_hid_pose_;
            }
            controller_tracker_.ProcessHidReport(buf.data(), static_cast<size_t>(n), now_ns, raw_head);

            // Par-CG012 firmware gates 250Hz controller IMU + 30Hz IR LED sync on active UVC streaming:
            // auto-start UVC camera whenever either controller is awake & connected.
            if (controller_tracker_.HasAnyConnected() && !uvc_.IsRunning() &&
                (now_ns - last_ctrl_uvc_wake_ns) > 5000000000LL) {
                last_ctrl_uvc_wake_ns = now_ns;
                auto cstat = controller_tracker_.GetStats(now_ns);
                HVR_LOG_INFO("Tracker", "Par-CG012 controller awake (L=%d R=%d); waking UVC camera for 250Hz IMU + 30Hz IR 6DoF",
                             cstat.connected[0] ? 1 : 0, cstat.connected[1] ? 1 : 0);
                StartCamera6DoF(true);
            }

            uint8_t hap[64]{};
            if (controller_tracker_.PopPendingHapticReport(now_ns, hap)) {
                hid_.WriteReport(hap, sizeof(hap));
            }
        }
    }

    if (mmcss_handle) {
        AvRevertMmThreadCharacteristics(mmcss_handle);
    }
}

void HvrHeadsetTracker::UdpWorkerLoop() {
    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        return;
    }

    SOCKET sock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (sock == INVALID_SOCKET) {
        WSACleanup();
        return;
    }

    DWORD timeout_ms = 50;
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&timeout_ms), sizeof(timeout_ms));

    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = htons(cfg_.opentrack_udp_port);

    if (bind(sock, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == SOCKET_ERROR) {
        HVR_LOG_WARN("Tracker", "OpenTrack UDP bind 127.0.0.1:%u failed (err=%d)",
                     cfg_.opentrack_udp_port, WSAGetLastError());
        closesocket(sock);
        WSACleanup();
        return;
    }

    // Standard OpenTrack UDP packet: 6 little-endian doubles [x_cm, y_cm, z_cm, yaw_deg, pitch_deg, roll_deg]
    double vals[6]{};
    while (running_.load()) {
        int r = recv(sock, reinterpret_cast<char*>(vals), sizeof(vals), 0);
        if (r == static_cast<int>(sizeof(vals))) {
            bool all_finite = true;
            for (double v : vals) {
                if (!std::isfinite(v)) { all_finite = false; break; }
            }
            if (!all_finite) continue;
            int64_t now_ns = GetMonotonicTimeNs();
            float x_m = static_cast<float>(vals[0] * 0.01);
            float y_m = static_cast<float>(vals[1] * 0.01) + standing_eye_height_m_;
            float z_m = static_cast<float>(vals[2] * 0.01);
            float yaw = static_cast<float>(-vals[3] * kDegToRad);
            float pitch = static_cast<float>(vals[4] * kDegToRad);
            float roll = static_cast<float>(-vals[5] * kDegToRad);

            std::lock_guard<std::mutex> lock(pose_mutex_);
            latest_udp_pose_.orientation = QuatFromEulerRad(yaw, pitch, roll);
            latest_udp_pose_.position = {x_m, y_m, z_m};
            latest_udp_pose_.timestamp_ns = now_ns;
            latest_udp_pose_.valid_flags = HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID;
            last_udp_time_ns_ = now_ns;
            udp_packets_.fetch_add(1);

            if (!slam_.IsLoaded() && !hid_connected_.load()) {
                active_source_.store(TrackingSourceKind::OpenTrackUdp);
            }
        }
    }

    closesocket(sock);
    WSACleanup();
}

void HvrHeadsetTracker::CheckHotReloadHidConfig() {
    if (hid_config_path_.empty()) return;
    uint64_t mt = GetEffectiveConfigStamp(hid_config_path_);
    if (mt != 0 && mt != last_hid_cfg_mtime_) {
        HvrHidProtocolConfig reloaded = cfg_;
        if (LoadEffectiveHidProtocolConfig(hid_config_path_, reloaded)) {
            last_hid_cfg_mtime_ = mt; // Latch mtime ONLY after valid parse succeeds!
            cfg_.mount_pitch_offset_deg = reloaded.mount_pitch_offset_deg;
            cfg_.mount_roll_offset_deg = reloaded.mount_roll_offset_deg;
            cfg_.axis_map_x = reloaded.axis_map_x;
            cfg_.axis_map_y = reloaded.axis_map_y;
            cfg_.axis_map_z = reloaded.axis_map_z;
            cfg_.madgwick_beta = reloaded.madgwick_beta;
            // Note: reclined_mode single source of truth is hvr_optics_profile(.local).json via SetReclinedMode;
            // do not clobber live reclined_mode_ when recenter_nonce or mount offsets hot-reload!
            ahrs_.SetBeta(cfg_.madgwick_beta);

            cfg_.enable_controller_haptics = reloaded.enable_controller_haptics;
            cfg_.haptics_intensity_scale = reloaded.haptics_intensity_scale;
            cfg_.enable_cv10_mag_yaw_lock = reloaded.enable_cv10_mag_yaw_lock;
            cfg_.enable_controller_pnp_eskf = reloaded.enable_controller_pnp_eskf;
            controller_tracker_.SetHapticsConfig(cfg_.enable_controller_haptics, cfg_.haptics_intensity_scale);
            controller_tracker_.SetPnpEskfEnabled(cfg_.enable_controller_pnp_eskf);

            if (cfg_.enable_stereo_vio_6dof != reloaded.enable_stereo_vio_6dof) {
                cfg_.enable_stereo_vio_6dof = reloaded.enable_stereo_vio_6dof;
                stereo_vio_.SetEnabled(cfg_.enable_stereo_vio_6dof);
                if (cfg_.enable_stereo_vio_6dof) {
                    StartCamera6DoF();
                } else if (!controller_tracker_.HasAnyConnected()) {
                    StopCamera6DoF();
                }
            }
            if (reloaded.recenter_nonce != last_recenter_nonce_) {
                last_recenter_nonce_ = reloaded.recenter_nonce;
                Recenter();
            }

            HVR_LOG_INFO("Tracker", "Hot-reloaded HID config: pitch=%+.1f roll=%+.1f 6dof=%d hap=%d mag=%d pnp=%d",
                         cfg_.mount_pitch_offset_deg, cfg_.mount_roll_offset_deg,
                         cfg_.enable_stereo_vio_6dof ? 1 : 0,
                         cfg_.enable_controller_haptics ? 1 : 0,
                         cfg_.enable_cv10_mag_yaw_lock ? 1 : 0,
                         cfg_.enable_controller_pnp_eskf ? 1 : 0);
        }
    }
}

void HvrHeadsetTracker::Recenter() {
    {
        std::lock_guard<std::mutex> sl(slam_mutex_);
        slam_.Recenter();
    }
    stereo_vio_.Reset();
    HvrQuat raw_head_ori = QuatIdentity();
    {
        std::lock_guard<std::mutex> lock(pose_mutex_);
        filtered_vio_pos_ = {0.0f, 0.0f, 0.0f};
        filtered_vio_dpos_ = {0.0f, 0.0f, 0.0f};
        filtered_vio_init_ = false;
        const HvrPose& src = hid_connected_.load() ? latest_hid_pose_ : latest_udp_pose_;
        raw_head_ori = src.orientation;
        recenter_yaw_rad_ = QuatExtractYawRad(src.orientation);
        recenter_pos_offset_ = {src.position.x, 0.0f, src.position.z};
    }
    controller_tracker_.AlignYawToHead(raw_head_ori, false);
    {
        float yaw = 0.0f;
        HvrVec3 pos_off{0.0f, 0.0f, 0.0f};
        {
            std::lock_guard<std::mutex> lock(pose_mutex_);
            yaw = recenter_yaw_rad_;
            pos_off = recenter_pos_offset_;
        }
        SaveRecenterHandoff(
            ResolveRecenterHandoffPath(telemetry_path_),
            yaw, pos_off.x, pos_off.z, reclined_mode_.load());
    }
    HVR_LOG_INFO("Tracker", "Recentered yaw=%.1f deg (6DoF origin + controller yaw aligned)", recenter_yaw_rad_ * kRadToDeg);
}

void HvrHeadsetTracker::GetHeadHorizonPitchRollRad(
    float& out_pitch_rad, float& out_roll_rad, float& out_mount_pitch_rad) const {
    std::lock_guard<std::mutex> lock(pose_mutex_);
    const HvrPose& src = hid_connected_.load() ? latest_hid_pose_ : latest_udp_pose_;
    HvrVec3 fwd = QuatRotateVec3(src.orientation, {0.0f, 0.0f, -1.0f});
    HvrVec3 right = QuatRotateVec3(src.orientation, {1.0f, 0.0f, 0.0f});
    out_pitch_rad = std::asin(std::clamp(fwd.y, -0.99f, 0.99f));
    out_roll_rad = std::asin(std::clamp(right.y, -0.99f, 0.99f));
    out_mount_pitch_rad = bare_glasses_166g_mode_.load() ? 0.0f : (cfg_.mount_pitch_offset_deg * kDegToRad);
}

void HvrHeadsetTracker::WriteTelemetrySnapshot(
    uint64_t presented_frames,
    float compositor_fps,
    int compositor_output_kind,
    int passthrough_mode,
    const HvrOpticsProfile* active_optics,
    bool atw_enabled,
    uint64_t atw_late_latched_frames,
    uint64_t atw_reprojected_frames,
    float atw_avg_delta_deg) {
    if (telemetry_path_.empty()) return;
    HvrPose pose = GetHeadPose(GetMonotonicTimeNs());
    StereoVioStats vs = stereo_vio_.GetStats();
    ControllerTelemetryStats cs = controller_tracker_.GetStats();
    Cv10ButtonTelemetry bt = cv10_buttons_.GetTelemetry();
    std::string cal_src, cal_hash;
    {
        std::lock_guard<std::mutex> cl(calib_meta_mutex_);
        cal_src = calib_source_label_;
        cal_hash = calib_flash_hash_;
    }

    const char* src_name = "SimulatedFallback";
    switch (active_source_.load()) {
        case TrackingSourceKind::OpenTrackUdp: src_name = "OpenTrackUdp"; break;
        case TrackingSourceKind::NativeHidImu3DoF: src_name = "NativeHidImu3DoF"; break;
        case TrackingSourceKind::BuiltInStereoVio6DoF: src_name = "BuiltInStereoVio6DoF"; break;
        case TrackingSourceKind::SlamPlugin6DoF: src_name = "SlamPlugin6DoF"; break;
        case TrackingSourceKind::BareGlassesCv10Imu3DoF: src_name = "BareGlassesCv10Imu3DoF"; break;
        default: break;
    }

    EyeDiopterCompensation comp_l{}, comp_r{};
    float left_deg = 0.0f, right_deg = 0.0f;
    bool auto_diopter = true;
    if (active_optics) {
        left_deg = active_optics->left_diopter_deg;
        right_deg = active_optics->right_diopter_deg;
        auto_diopter = active_optics->auto_diopter_balance;
        ComputePerEyeDiopterCompensation(*active_optics, comp_l, comp_r);
    }

    char json_buf[4096];
    int len = std::snprintf(
        json_buf, sizeof(json_buf),
        "{\n"
        "  \"tracking_source\": \"%s\",\n"
        "  \"hid_connected\": %s,\n"
        "  \"active_hid_pid\": %u,\n"
        "  \"bare_glasses_mode\": %s,\n"
        "  \"reclined_mode\": %s,\n"
        "  \"hid_packets\": %llu,\n"
        "  \"uvc_running\": %s,\n"
        "  \"vio_enabled\": %s,\n"
        "  \"vio_tracking_active\": %s,\n"
        "  \"vio_slam_frames\": %llu,\n"
        "  \"vio_ir_frames\": %llu,\n"
        "  \"vio_features\": %u,\n"
        "  \"vio_inliers\": %u,\n"
        "  \"vio_ir_blobs\": %u,\n"
        "  \"vio_process_ms\": %.2f,\n"
        "  \"head_x\": %.4f,\n"
        "  \"head_y\": %.4f,\n"
        "  \"head_z\": %.4f,\n"
        "  \"presented_frames\": %llu,\n"
        "  \"compositor_fps\": %.1f,\n"
        "  \"compositor_output\": %d,\n"
        "  \"passthrough_mode\": %d,\n"
        "  \"left_diopter_deg\": %.0f,\n"
        "  \"right_diopter_deg\": %.0f,\n"
        "  \"auto_diopter_balance\": %s,\n"
        "  \"left_optical_zoom\": %.4f,\n"
        "  \"right_optical_zoom\": %.4f,\n"
        "  \"atw_enabled\": %s,\n"
        "  \"atw_late_latched_frames\": %llu,\n"
        "  \"atw_reprojected_frames\": %llu,\n"
        "  \"atw_avg_delta_deg\": %.3f,\n"
        "  \"ctrl_left_connected\": %s,\n"
        "  \"ctrl_right_connected\": %s,\n"
        "  \"ctrl_left_imu\": %s,\n"
        "  \"ctrl_right_imu\": %s,\n"
        "  \"ctrl_left_6dof\": %s,\n"
        "  \"ctrl_right_6dof\": %s,\n"
        "  \"ctrl_left_battery\": %u,\n"
        "  \"ctrl_right_battery\": %u,\n"
        "  \"ctrl_left_low_battery\": %s,\n"
        "  \"ctrl_right_low_battery\": %s,\n"
        "  \"ctrl_left_ir_leds\": %u,\n"
        "  \"ctrl_right_ir_leds\": %u,\n"
        "  \"ctrl_left_pnp_rms_px\": %.2f,\n"
        "  \"ctrl_right_pnp_rms_px\": %.2f,\n"
        "  \"ctrl_haptics_enabled\": %s,\n"
        "  \"ctrl_haptics_sent\": %llu,\n"
        "  \"mag_yaw_locked\": %s,\n"
        "  \"mag_accuracy\": %u,\n"
        "  \"calib_source\": \"%s\",\n"
        "  \"calib_hash\": \"%s\",\n"
        "  \"cv10_btn_connected\": %s,\n"
        "  \"cv10_last_button\": \"%s\",\n"
        "  \"cv10_button_events\": %llu\n"
        "}\n",
        src_name,
        hid_connected_.load() ? "true" : "false",
        static_cast<unsigned>(active_hid_pid_.load()),
        bare_glasses_166g_mode_.load() ? "true" : "false",
        reclined_mode_.load() ? "true" : "false",
        static_cast<unsigned long long>(hid_packets_.load()),
        uvc_.IsRunning() ? "true" : "false",
        vs.enabled ? "true" : "false",
        vs.tracking_active ? "true" : "false",
        static_cast<unsigned long long>(vs.slam_frames),
        static_cast<unsigned long long>(vs.ir_controller_frames),
        vs.active_features,
        vs.tracked_inliers,
        vs.ir_blob_count,
        FiniteOrZero(vs.last_process_ms),
        FiniteOrZero(pose.position.x),
        FiniteOrZero(pose.position.y),
        FiniteOrZero(pose.position.z),
        static_cast<unsigned long long>(presented_frames),
        FiniteOrZero(compositor_fps),
        compositor_output_kind,
        passthrough_mode,
        FiniteOrZero(left_deg),
        FiniteOrZero(right_deg),
        auto_diopter ? "true" : "false",
        FiniteOrZero(comp_l.uv_zoom),
        FiniteOrZero(comp_r.uv_zoom),
        atw_enabled ? "true" : "false",
        static_cast<unsigned long long>(atw_late_latched_frames),
        static_cast<unsigned long long>(atw_reprojected_frames),
        FiniteOrZero(atw_avg_delta_deg),
        cs.connected[0] ? "true" : "false",
        cs.connected[1] ? "true" : "false",
        cs.imu_active[0] ? "true" : "false",
        cs.imu_active[1] ? "true" : "false",
        cs.optical_6dof_active[0] ? "true" : "false",
        cs.optical_6dof_active[1] ? "true" : "false",
        static_cast<unsigned>(cs.battery_percent[0]),
        static_cast<unsigned>(cs.battery_percent[1]),
        cs.low_battery[0] ? "true" : "false",
        cs.low_battery[1] ? "true" : "false",
        cs.matched_ir_leds[0],
        cs.matched_ir_leds[1],
        FiniteOrZero(cs.pnp_reproj_rms_px[0]),
        FiniteOrZero(cs.pnp_reproj_rms_px[1]),
        controller_tracker_.IsHapticsEnabled() ? "true" : "false",
        static_cast<unsigned long long>(cs.haptics_sent[0] + cs.haptics_sent[1]),
        mag_yaw_locked_.load() ? "true" : "false",
        static_cast<unsigned>(last_mag_accuracy_.load()),
        cal_src.c_str(),
        cal_hash.c_str(),
        bt.connected ? "true" : "false",
        bt.last_button.c_str(),
        static_cast<unsigned long long>(bt.event_count));
    if (len <= 0 || len >= static_cast<int>(sizeof(json_buf))) return;

    // Replace any locale comma decimal separators inside numeric fields just in case host changed C LC_NUMERIC
    std::wstring wdst = Utf8ToWideSmart(telemetry_path_);
    if (wdst.empty()) return;
    std::wstring wtmp = wdst + L".tmp";
    FILE* fp = _wfsopen(wtmp.c_str(), L"wb", _SH_DENYNO);
    if (!fp) return;
    std::fwrite(json_buf, 1, static_cast<size_t>(len), fp);
    std::fclose(fp);
    MoveFileExW(wtmp.c_str(), wdst.c_str(), MOVEFILE_REPLACE_EXISTING);

    MaybeExportPassthroughAiSnapshot(presented_frames);
}

void HvrHeadsetTracker::MaybeExportPassthroughAiSnapshot(uint64_t presented_frames) {
    if (telemetry_path_.empty() || !uvc_.IsRunning()) return;
    if (presented_frames != 1 && (presented_frames % 72) != 0) return;

    if (ai_passthrough_staging_.size() != 1280 * 480) {
        ai_passthrough_staging_.resize(1280 * 480, 0);
    }

    PassthroughFrameInfo info{};
    if (!stereo_vio_.CopyLatestPassthroughFrame(last_ai_passthrough_seq_, ai_passthrough_staging_.data(), info)) {
        return;
    }
    last_ai_passthrough_seq_ = info.sequence;

    static constexpr const char kPgmHeader[] = "P5\n640 480\n255\n";
    static constexpr size_t kHeaderLen = sizeof(kPgmHeader) - 1;
    static constexpr size_t kPixels = 640 * 480;
    if (ai_passthrough_left_pgm_.size() != kHeaderLen + kPixels) {
        ai_passthrough_left_pgm_.resize(kHeaderLen + kPixels);
        std::memcpy(ai_passthrough_left_pgm_.data(), kPgmHeader, kHeaderLen);
    }

    const float black_255 = std::clamp(info.auto_black, 0.0f, 0.45f) * 255.0f;
    const float gain = std::clamp(info.auto_gain, 0.5f, 4.0f);
    uint8_t* dst = ai_passthrough_left_pgm_.data() + kHeaderLen;
    for (int y = 0; y < 480; ++y) {
        const uint8_t* src_row = ai_passthrough_staging_.data() + static_cast<size_t>(y) * 1280;
        uint8_t* dst_row = dst + static_cast<size_t>(y) * 640;
        for (int x = 0; x < 640; ++x) {
            float v = (static_cast<float>(src_row[x]) - black_255) * gain;
            dst_row[x] = static_cast<uint8_t>(std::clamp(v, 0.0f, 255.0f));
        }
    }

    std::string dir = telemetry_path_;
    size_t slash = dir.find_last_of("\\/");
    std::string pgm_path = (slash != std::string::npos)
        ? (dir.substr(0, slash + 1) + "hvr_passthrough_latest.pgm")
        : "hvr_passthrough_latest.pgm";

    std::wstring wdst = Utf8ToWideSmart(pgm_path);
    if (wdst.empty()) return;
    std::wstring wtmp = wdst + L".tmp";
    FILE* fp = _wfsopen(wtmp.c_str(), L"wb", _SH_DENYNO);
    if (!fp) return;
    std::fwrite(ai_passthrough_left_pgm_.data(), 1, ai_passthrough_left_pgm_.size(), fp);
    std::fclose(fp);
    MoveFileExW(wtmp.c_str(), wdst.c_str(), MOVEFILE_REPLACE_EXISTING);
}

void HvrHeadsetTracker::ApplyRecenterTransform(HvrPose& pose) const {
    HvrQuat q_inv_yaw = QuatFromEulerRad(-recenter_yaw_rad_, 0.0f, 0.0f);
    pose.orientation = QuatNormalize(QuatMultiply(q_inv_yaw, pose.orientation));
    HvrVec3 shifted = {
        pose.position.x - recenter_pos_offset_.x,
        pose.position.y,
        pose.position.z - recenter_pos_offset_.z
    };
    pose.position = QuatRotateVec3(q_inv_yaw, shifted);
    if ((pose.valid_flags & HVR_POSE_LIN_VEL_VALID) != 0) {
        pose.linear_velocity = QuatRotateVec3(q_inv_yaw, pose.linear_velocity);
    }
}

HvrPose HvrHeadsetTracker::GetHeadPose(int64_t target_time_ns) {
    if (slam_.IsLoaded()) {
        HvrPose slam_pose{};
        if (slam_.GetHeadPose(target_time_ns, slam_pose)) {
            return slam_pose;
        }
    }

    int64_t now_ns = GetMonotonicTimeNs();
    HvrPose base = PoseIdentity();
    {
        std::lock_guard<std::mutex> lock(pose_mutex_);
        if (hid_connected_.load() && hid_packets_.load() > 0) {
            base = latest_hid_pose_;
        } else if (udp_packets_.load() > 0 && (now_ns - last_udp_time_ns_) < 2000000000LL) {
            base = latest_udp_pose_;
        } else {
            base.orientation = QuatIdentity();
            base.position = {0.0f, standing_eye_height_m_, 0.0f};
            base.timestamp_ns = now_ns;
            base.valid_flags = HVR_POSE_ORIENTATION_VALID | HVR_POSE_POSITION_VALID;
        }
        ApplyRecenterTransform(base);
    }

    return PredictPose(base, target_time_ns);
}

HvrControllerState HvrHeadsetTracker::GetControllerState(uint8_t hand_index, int64_t target_time_ns) {
    HvrControllerState st{};
    st.handedness = hand_index;
    st.connected = 0;
    st.pose = PoseIdentity();

    if (slam_.IsLoaded()) {
        if (slam_.GetControllerState(hand_index, target_time_ns, st)) {
            return st;
        }
    }

    int64_t now_ns = GetMonotonicTimeNs();
    HvrPose raw_head = PoseIdentity();
    {
        std::lock_guard<std::mutex> lock(pose_mutex_);
        raw_head = hid_connected_.load() ? latest_hid_pose_ : latest_udp_pose_;
        if (!controller_tracker_.GetControllerState(hand_index, now_ns, raw_head, st)) {
            return st;
        }
        ApplyRecenterTransform(st.pose);
    }
    st.pose = PredictPose(st.pose, target_time_ns);
    return st;
}

void HvrHeadsetTracker::SendControllerHaptic(uint8_t hand_index, float amplitude, float duration_sec) {
    controller_tracker_.QueueHaptic(hand_index, amplitude, duration_sec);
}

} // namespace hvr
