#pragma once

#include "../../include/hvr_driver_abi.h"
#include "../core/hvr_config.h"
#include "../core/hvr_math.h"
#include "hvr_controller_tracker.h"
#include "hvr_cv10_buttons.h"
#include "hvr_factory_calibration.h"
#include "hvr_hid_transport.h"
#include "hvr_slam_plugin.h"
#include "hvr_stereo_vio.h"
#include "hvr_uvc_camera.h"

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>

namespace hvr {

enum class TrackingSourceKind : int {
    SimulatedFallback = 0,
    OpenTrackUdp = 1,
    NativeHidImu3DoF = 2,
    BuiltInStereoVio6DoF = 3,
    SlamPlugin6DoF = 4,
    BareGlassesCv10Imu3DoF = 5
};

struct DecodedHidTelemetry {
    bool has_imu = false;
    bool has_quat = false;
    bool is_bare_cv10_107e = false;
    uint8_t mag_accuracy = 0;
    float mag_ut[3]{0.0f, 0.0f, 0.0f};
    HvrImuSample imu{};
    HvrQuat direct_quat{0.0f, 0.0f, 0.0f, 1.0f};
};

// Unified Self-Owned Headset & Controller Tracker:
// Priority: 6DoF SLAM Plugin -> Native USB HID 1000Hz IMU (12D1:1092 / 12D1:3A09) -> OpenTrack UDP 4242 -> Fallback
class HvrHeadsetTracker {
public:
    HvrHeadsetTracker() = default;
    ~HvrHeadsetTracker();

    HvrHeadsetTracker(const HvrHeadsetTracker&) = delete;
    HvrHeadsetTracker& operator=(const HvrHeadsetTracker&) = delete;

    bool Start(const HvrHidProtocolConfig& hid_cfg, float standing_eye_height_m);
    void StartCamera6DoF(bool force_for_passthrough = false);
    void StopCamera6DoF();
    void Stop();

    HvrPose GetHeadPose(int64_t target_time_ns);
    HvrControllerState GetControllerState(uint8_t hand_index, int64_t target_time_ns);
    void SendControllerHaptic(uint8_t hand_index, float amplitude, float duration_sec);
    ControllerTelemetryStats GetControllerStats() const { return controller_tracker_.GetStats(); }
    void GetHeadHorizonPitchRollRad(float& out_pitch_rad, float& out_roll_rad, float& out_mount_pitch_rad) const;
    bool CopyLatestPassthroughFrame(uint64_t last_seq, uint8_t* dst_1280x480, PassthroughFrameInfo& out_info) const {
        return stereo_vio_.CopyLatestPassthroughFrame(last_seq, dst_1280x480, out_info);
    }
    void Recenter();
    void SetReclinedMode(bool reclined) { reclined_mode_.store(reclined); }
    bool IsReclinedMode() const { return reclined_mode_.load(); }
    bool IsBareGlassesMode() const { return bare_glasses_166g_mode_.load(); }
    uint16_t ActiveHidProductId() const { return active_hid_pid_.load(); }
    void WriteTelemetrySnapshot(
        uint64_t presented_frames,
        float compositor_fps,
        int compositor_output_kind,
        int passthrough_mode = 0,
        const HvrOpticsProfile* active_optics = nullptr,
        bool atw_enabled = true,
        uint64_t atw_late_latched_frames = 0,
        uint64_t atw_reprojected_frames = 0,
        float atw_avg_delta_deg = 0.0f);

    TrackingSourceKind ActiveSource() const { return active_source_.load(); }
    uint64_t HidPacketCount() const { return hid_packets_.load(); }
    uint64_t UdpPacketCount() const { return udp_packets_.load(); }
    bool IsHidConnected() const { return hid_connected_.load(); }
    bool IsUvcRunning() const { return uvc_.IsRunning(); }
    StereoVioStats GetVioStats() const { return stereo_vio_.GetStats(); }

    // Declarative HID report decoder (unit-testable directly)
    static bool DecodeHidReport(
        const uint8_t* data,
        size_t len,
        int64_t timestamp_ns,
        const HvrHidProtocolConfig& cfg,
        DecodedHidTelemetry& out);

private:
    void HidWorkerLoop();
    void UdpWorkerLoop();
    bool TryOpenPreferredHid();
    bool IsCg012HidPresent() const;
    static void SendCv10BareGlassesWakeSequence(HidTransport& transport);
    void ApplyRecenterTransform(HvrPose& pose) const;
    void CheckHotReloadHidConfig();

    HvrHidProtocolConfig cfg_{};
    std::string hid_config_path_;
    uint64_t last_hid_cfg_mtime_ = 0;
    float standing_eye_height_m_ = 1.25f;

    HidTransport hid_;
    UvcStereoCamera uvc_;
    SlamPluginHost slam_;
    StereoRigCalibration rig_calib_{};
    PoseRingBuffer head_pose_ring_;
    StereoVioTracker stereo_vio_;
    HvrControllerTracker controller_tracker_;
    HvrCv10ButtonMonitor cv10_buttons_;
    MadgwickAhrs ahrs_;

    std::atomic<bool> mag_yaw_locked_{false};
    std::atomic<uint8_t> last_mag_accuracy_{0};
    mutable std::mutex calib_meta_mutex_;
    std::string calib_source_label_ = "default_kb4";
    std::string calib_flash_hash_;

    std::string telemetry_path_;
    int last_recenter_nonce_ = 0;
    uint64_t last_ai_passthrough_seq_ = 0;
    std::vector<uint8_t> ai_passthrough_staging_;
    std::vector<uint8_t> ai_passthrough_left_pgm_;

    void MaybeExportPassthroughAiSnapshot(uint64_t presented_frames);

    std::atomic<bool> running_{false};
    std::atomic<bool> hid_connected_{false};
    std::atomic<bool> bare_glasses_166g_mode_{false};
    std::atomic<bool> reclined_mode_{false};
    std::atomic<uint16_t> active_hid_pid_{0};
    std::atomic<uint64_t> hid_packets_{0};
    std::atomic<uint64_t> udp_packets_{0};
    std::atomic<TrackingSourceKind> active_source_{TrackingSourceKind::SimulatedFallback};

    std::thread hid_thread_;
    std::thread udp_thread_;

    mutable std::mutex camera_mutex_;
    mutable std::mutex slam_mutex_;
    mutable std::mutex pose_mutex_;
    HvrPose latest_hid_pose_ = PoseIdentity();
    HvrPose latest_udp_pose_ = PoseIdentity();
    int64_t last_udp_time_ns_ = 0;
    float recenter_yaw_rad_ = 0.0f;
    HvrVec3 recenter_pos_offset_{0.0f, 0.0f, 0.0f};
    HvrVec3 filtered_vio_pos_{0.0f, 0.0f, 0.0f};
    HvrVec3 filtered_vio_dpos_{0.0f, 0.0f, 0.0f};
    bool filtered_vio_init_ = false;
};

} // namespace hvr
