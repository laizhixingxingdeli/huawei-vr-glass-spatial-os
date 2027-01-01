#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "../src/compositor/hvr_display_discovery.h"
#include "../src/core/hvr_config.h"
#include "../src/core/hvr_logger.h"
#include "../src/hardware/hvr_controller_tracker.h"
#include "../src/hardware/hvr_hid_transport.h"
#include "../src/hardware/hvr_imu_tracker.h"
#include "../src/hardware/hvr_uvc_camera.h"

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

using namespace hvr;

namespace {

int16_t ReadI16(const uint8_t* p) {
    return static_cast<int16_t>(static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8));
}

float ReadF32(const uint8_t* p) {
    float v = 0.0f;
    std::memcpy(&v, p, sizeof(float));
    return v;
}

void PrintHex(const uint8_t* data, size_t len) {
    size_t lim = len > 64 ? 64 : len;
    for (size_t i = 0; i < lim; ++i) {
        std::printf("%02X ", data[i]);
    }
    if (len > lim) std::printf("... (%zu bytes)", len);
    std::printf("\n");
}

void AnalyzeCapturedPackets(const std::vector<std::vector<uint8_t>>& packets, double elapsed_sec) {
    if (packets.empty()) {
        std::printf("  [Analyzer] No packets captured (device may require wake/init report or is idle).\n");
        return;
    }

    size_t min_len = packets[0].size();
    for (const auto& p : packets) {
        if (p.size() < min_len) min_len = p.size();
    }

    double rate_hz = elapsed_sec > 0.01 ? (static_cast<double>(packets.size()) / elapsed_sec) : 0.0;
    std::printf("  [Analyzer] Captured %zu packets in %.2fs (~%.1f Hz), minLen=%zu bytes\n",
                packets.size(), elapsed_sec, rate_hz, min_len);

    std::printf("  [Analyzer] First 3 raw packets:\n");
    for (size_t i = 0; i < packets.size() && i < 3; ++i) {
        std::printf("    #%zu: ", i);
        PrintHex(packets[i].data(), packets[i].size());
    }

    // 1. Scan for float32 unit quaternion candidates (|q| ~ 1.0 across packets)
    std::printf("  [Analyzer] Scanning for float32 quaternion candidates (|q| in [0.95, 1.05]):\n");
    bool found_q = false;
    for (size_t off = 0; off + 16 <= min_len; off += 1) {
        int hits = 0;
        for (const auto& pkt : packets) {
            float x = ReadF32(pkt.data() + off + 0);
            float y = ReadF32(pkt.data() + off + 4);
            float z = ReadF32(pkt.data() + off + 8);
            float w = ReadF32(pkt.data() + off + 12);
            float n = std::sqrt(x * x + y * y + z * z + w * w);
            if (std::isfinite(n) && n >= 0.95f && n <= 1.05f) {
                hits++;
            }
        }
        if (hits >= static_cast<int>(packets.size() * 9 / 10)) {
            const auto& p0 = packets[0];
            std::printf("    -> Candidate quat_float32 at offset %zu: (%.4f, %.4f, %.4f, %.4f)\n",
                        off, ReadF32(p0.data() + off), ReadF32(p0.data() + off + 4),
                        ReadF32(p0.data() + off + 8), ReadF32(p0.data() + off + 12));
            found_q = true;
        }
    }
    if (!found_q) std::printf("    (none)\n");

    // 2. Scan for int16 accelerometer (1g magnitude in typical 2g/4g/8g/16g LSB ranges: 1800..17000)
    std::printf("  [Analyzer] Scanning for int16 3-axis accelerometer (1g) & stationary gyro candidates:\n");
    for (size_t off = 0; off + 6 <= min_len; off += 1) {
        double mean_mag = 0.0;
        double min_mag = 1e9, max_mag = 0.0;
        for (const auto& pkt : packets) {
            double x = ReadI16(pkt.data() + off + 0);
            double y = ReadI16(pkt.data() + off + 2);
            double z = ReadI16(pkt.data() + off + 4);
            double m = std::sqrt(x * x + y * y + z * z);
            mean_mag += m;
            if (m < min_mag) min_mag = m;
            if (m > max_mag) max_mag = m;
        }
        mean_mag /= static_cast<double>(packets.size());
        double spread = max_mag - min_mag;
        if (mean_mag > 1800.0 && mean_mag < 18000.0 && spread < mean_mag * 0.15) {
            const auto& p0 = packets[0];
            std::printf("    -> Candidate accel_int16 at offset %zu: avg|a|=%.1f LSB (raw=[%d, %d, %d])\n",
                        off, mean_mag, ReadI16(p0.data() + off), ReadI16(p0.data() + off + 2), ReadI16(p0.data() + off + 4));
        }
    }
}

void ProbeDisplays() {
    std::printf("\n============================================================\n");
    std::printf(" 1. Display / EDID / DirectMode Probe (Target: HWV0003)\n");
    std::printf("============================================================\n");

    auto dc = DisplayDiscovery::ProbeDisplayCoreDirectMode();
    std::printf("  WinRT DisplayCore: %s\n", dc.summary.c_str());

    auto displays = DisplayDiscovery::EnumerateDisplays("HWV", 3, "HUAWEIAV03");
    if (displays.empty()) {
        std::printf("  No display targets found.\n");
        return;
    }

    for (size_t i = 0; i < displays.size(); ++i) {
        const auto& d = displays[i];
        std::printf("  [%zu] %s | EDID=%s%04X | GDI=%s | %dx%d @ %.1fHz | Pos=(%d,%d) | Desktop=%s%s\n",
                    i,
                    d.friendly_name.empty() ? "(unnamed)" : d.friendly_name.c_str(),
                    d.edid_manufacturer.empty() ? "UNK" : d.edid_manufacturer.c_str(),
                    d.edid_product_code,
                    d.gdi_device_name.empty() ? "(detached)" : d.gdi_device_name.c_str(),
                    d.width, d.height, d.refresh_rate_hz,
                    d.left, d.top,
                    d.is_attached_to_desktop ? "Yes" : "No",
                    d.is_huawei_vr_glass ? "  <-- [HUAWEI VR GLASS MATCH]" : "");
    }
}

void ProbeHidDevices(bool list_all_vendors, int sniff_seconds) {
    std::printf("\n============================================================\n");
    std::printf(" 2. USB HID Sensor Probe (Target: VID_12D1 / CV10 107E Bare IMU / CG012 3A09)\n");
    std::printf("============================================================\n");

    uint16_t vid_filter = list_all_vendors ? 0 : 0x12D1;
    auto devs = HidTransport::Enumerate(vid_filter, 0);
    if (devs.empty()) {
        std::printf("  No matching USB HID devices currently connected (VID=0x%04X).\n", vid_filter);
        std::printf("  Tip: Plug in HUAWEI VR Glass (12D1:107E) or Par-CG012 (12D1:3A09) and re-run with --all --sniff 5.\n");
        return;
    }

    for (size_t i = 0; i < devs.size(); ++i) {
        const auto& d = devs[i];
        const char* tag = "";
        if (d.vendor_id == 0x12D1 && d.product_id == 0x107E && d.input_report_bytes == 60) tag = " [CV10 166g BARE-GLASSES 1kHz IMU]";
        else if (d.vendor_id == 0x12D1 && d.product_id == 0x107E) tag = " [CV10 AUX HID]";
        else if (d.vendor_id == 0x12D1 && d.product_id == 0x1092) tag = " [CV10 AUDIO/BTN]";
        else if (d.vendor_id == 0x12D1 && d.product_id == 0x3A09) tag = " [Par-CG012 6DoF]";

        std::printf("  [%zu] VID=0x%04X PID=0x%04X UsagePage=0x%04X Usage=0x%04X In=%u Out=%u Feat=%u Name='%s'%s\n",
                    i, d.vendor_id, d.product_id, d.usage_page, d.usage,
                    d.input_report_bytes, d.output_report_bytes, d.feature_report_bytes,
                    d.product_name.c_str(), tag);
        std::printf("      Path: %s\n", d.device_path.c_str());

        if (sniff_seconds > 0 && d.vendor_id == 0x12D1 && d.input_report_bytes >= 16) {
            std::printf("  [Sniff] Opening device for %d seconds...\n", sniff_seconds);
            HidTransport ht;
            if (ht.Open(d.device_path)) {
                if (d.product_id == 0x107E && d.feature_report_bytes >= 128) {
                    std::vector<uint8_t> f1(d.feature_report_bytes, 0), f2(d.feature_report_bytes, 0);
                    f1[0] = 0x04; f1[1] = 0x02; f1[2] = 0x0E; f1[3] = 0x01;
                    f2[0] = 0x04; f2[1] = 0x02; f2[2] = 0x05; f2[3] = 0x02;
                    ht.SetFeature(f1.data(), f1.size());
                    ht.SetFeature(f2.data(), f2.size());
                }
                std::vector<std::vector<uint8_t>> captured;
                std::vector<uint8_t> buf(d.input_report_bytes);
                int64_t t0 = GetMonotonicTimeNs();
                int64_t deadline = t0 + static_cast<int64_t>(sniff_seconds) * 1000000000LL;
                while (GetMonotonicTimeNs() < deadline) {
                    int n = ht.ReadReport(buf.data(), buf.size(), 100);
                    if (n > 0) {
                        captured.emplace_back(buf.begin(), buf.begin() + n);
                    } else if (n < 0) {
                        break;
                    }
                }
                double elapsed = static_cast<double>(GetMonotonicTimeNs() - t0) * 1e-9;
                AnalyzeCapturedPackets(captured, elapsed);
                ht.Close();
            } else {
                std::printf("  [Sniff] Failed to open HID handle (ensure HwPCVRAssistant / SteamVR are closed).\n");
            }
        }
    }
}

void ProbeUvcCameras(int stream_seconds) {
    std::printf("\n============================================================\n");
    std::printf(" 3. UVC Stereo Camera Probe (Target: Par-CG012 12D1:3A09)\n");
    std::printf("============================================================\n");

    auto cams = UvcStereoCamera::EnumerateCameras("");
    if (cams.empty()) {
        std::printf("  No UVC cameras detected.\n");
        return;
    }

    std::string cg012_link;
    for (size_t i = 0; i < cams.size(); ++i) {
        const auto& c = cams[i];
        bool is_cg012 = (c.friendly_name.find("CG012") != std::string::npos ||
                         c.symbolic_link.find("3a09") != std::string::npos ||
                         c.symbolic_link.find("3A09") != std::string::npos);
        if (is_cg012 && cg012_link.empty()) cg012_link = c.symbolic_link;
        std::printf("  [%zu] %s%s\n", i, c.friendly_name.c_str(), is_cg012 ? "  <-- [Par-CG012 6DoF CAMERA]" : "");
        std::printf("      Link: %s\n", c.symbolic_link.c_str());
        size_t shown = 0;
        for (const auto& f : c.formats) {
            if (shown++ >= 8) {
                std::printf("      ... (%zu total modes)\n", c.formats.size());
                break;
            }
            double fps = f.fps_den > 0 ? static_cast<double>(f.fps_num) / f.fps_den : 0.0;
            std::printf("      Mode: %ux%u @ %.1f fps (%s)\n", f.width, f.height, fps, f.subtype_name.c_str());
        }
    }

    if (stream_seconds > 0 && !cg012_link.empty()) {
        std::printf("\n  [UVC Stream Test] Capturing Par-CG012 for %d second(s)...\n", stream_seconds);
        UvcStereoCamera cam;
        uint32_t last_w = 0, last_h = 0, last_stride = 0;
        cam.Start(cg012_link, [&](const HvrStereoFrameView& f) {
            last_w = f.width;
            last_h = f.height;
            last_stride = f.stride_bytes;
        });
        Sleep(static_cast<DWORD>(stream_seconds * 1000));
        uint64_t frames = cam.FramesCaptured();
        bool still_running = cam.IsRunning();
        cam.Stop();
        std::printf("  [UVC Stream Test] captured=%llu frames (%.1f fps), running=%d, %ux%u stride=%u\n",
                    static_cast<unsigned long long>(frames),
                    static_cast<double>(frames) / stream_seconds,
                    still_running ? 1 : 0, last_w, last_h, last_stride);
    }
}

void ProbeControllersLive(int duration_seconds, bool test_haptic) {
    std::printf("\n============================================================\n");
    std::printf(" 4. Live Par-CG012 Dual 6DoF Controller & Optical IR Probe\n");
    std::printf("============================================================\n");

    HvrHidProtocolConfig cfg{};
    std::string cfg_path = ResolveConfigFile("HVR_HID_PROTOCOL", "hvr_hid_protocol.json");
    LoadEffectiveHidProtocolConfig(cfg_path, cfg);
    if (test_haptic) {
        cfg.enable_controller_haptics = true;
    }

    HvrHeadsetTracker tracker;
    tracker.Start(cfg, 1.25f);
    tracker.StartCamera6DoF(true);

    std::printf("  Streaming Par-CG012 HID (1kHz) + UVC IR (30Hz) for %d second(s)...\n", duration_seconds);
    bool haptic_fired = false;
    int64_t t0 = GetMonotonicTimeNs();
    int64_t deadline = t0 + static_cast<int64_t>(duration_seconds) * 1000000000LL;
    int tick = 0;
    while (GetMonotonicTimeNs() < deadline) {
        Sleep(250);
        tick++;
        int64_t now = GetMonotonicTimeNs();
        auto cs = tracker.GetControllerStats();
        auto vs = tracker.GetVioStats();
        HvrControllerState stL = tracker.GetControllerState(0, now);
        HvrControllerState stR = tracker.GetControllerState(1, now);

        if (test_haptic && !haptic_fired && tick >= 6 && (stL.connected || stR.connected)) {
            haptic_fired = true;
            std::printf("  [Haptic] Sending 80ms test vibration pulse to connected controller(s)...\n");
            if (stL.connected) tracker.SendControllerHaptic(0, 0.6f, 0.08f);
            if (stR.connected) tracker.SendControllerHaptic(1, 0.6f, 0.08f);
        }

        if ((tick % 2) == 0) {
            std::printf("  [t=%.1fs] HID=%llu UVC_IR=%llu Blobs(L=%u,R=%u) MaxPx(%u,%u) | "
                        "L[conn=%d imu=%d 6dof=%d leds=%u rms=%.1fpx bat=%u%%%s trig=%.2f grip=%.2f joy=(%+.2f,%+.2f) btn=0x%02X pos=(%+.2f,%+.2f,%+.2f)] | "
                        "R[conn=%d imu=%d 6dof=%d leds=%u rms=%.1fpx bat=%u%%%s trig=%.2f grip=%.2f joy=(%+.2f,%+.2f) btn=0x%02X pos=(%+.2f,%+.2f,%+.2f)]\n",
                        static_cast<double>(now - t0) * 1e-9,
                        static_cast<unsigned long long>(tracker.HidPacketCount()),
                        static_cast<unsigned long long>(vs.ir_controller_frames),
                        cs.ir_blobs_left_cam, cs.ir_blobs_right_cam,
                        static_cast<unsigned>(cs.ir_max_luma_left_cam), static_cast<unsigned>(cs.ir_max_luma_right_cam),
                        stL.connected, cs.imu_active[0] ? 1 : 0, cs.optical_6dof_active[0] ? 1 : 0,
                        cs.matched_ir_leds[0], cs.pnp_reproj_rms_px[0], stL.battery_percent, cs.low_battery[0] ? "(LOW)" : "",
                        stL.trigger, stL.grip,
                        stL.thumbstick_x, stL.thumbstick_y, stL.buttons_mask,
                        stL.pose.position.x, stL.pose.position.y, stL.pose.position.z,
                        stR.connected, cs.imu_active[1] ? 1 : 0, cs.optical_6dof_active[1] ? 1 : 0,
                        cs.matched_ir_leds[1], cs.pnp_reproj_rms_px[1], stR.battery_percent, cs.low_battery[1] ? "(LOW)" : "",
                        stR.trigger, stR.grip,
                        stR.thumbstick_x, stR.thumbstick_y, stR.buttons_mask,
                        stR.pose.position.x, stR.pose.position.y, stR.pose.position.z);
        }
    }

    auto final_cs = tracker.GetControllerStats();
    std::printf("  [Summary] L: conn=%d imuPkts=%llu 6dof=%d haptics=%llu | R: conn=%d imuPkts=%llu 6dof=%d haptics=%llu | IRFrames=%llu\n",
                final_cs.connected[0] ? 1 : 0, static_cast<unsigned long long>(final_cs.imu_packets[0]),
                final_cs.optical_6dof_active[0] ? 1 : 0, static_cast<unsigned long long>(final_cs.haptics_sent[0]),
                final_cs.connected[1] ? 1 : 0, static_cast<unsigned long long>(final_cs.imu_packets[1]),
                final_cs.optical_6dof_active[1] ? 1 : 0, static_cast<unsigned long long>(final_cs.haptics_sent[1]),
                static_cast<unsigned long long>(final_cs.ir_frames_processed));
    tracker.Stop();
}

} // namespace

int main(int argc, char** argv) {
    bool do_display = false, do_hid = false, do_uvc = false, all_vendors = false;
    bool test_haptic = false;
    int sniff_sec = 0;
    int uvc_stream_sec = 0;
    int ctrl_sec = 0;

    for (int i = 1; i < argc; ++i) {
        std::string a = argv[i];
        if (a == "--all") { do_display = do_hid = do_uvc = true; }
        else if (a == "--display") { do_display = true; }
        else if (a == "--hid") { do_hid = true; }
        else if (a == "--uvc") { do_uvc = true; }
        else if (a == "--all-hid") { do_hid = true; all_vendors = true; }
        else if (a == "--sniff" && i + 1 < argc) { sniff_sec = std::atoi(argv[++i]); do_hid = true; }
        else if (a == "--uvc-stream" && i + 1 < argc) { uvc_stream_sec = std::atoi(argv[++i]); do_uvc = true; }
        else if (a == "--controllers" && i + 1 < argc) { ctrl_sec = std::atoi(argv[++i]); }
        else if (a == "--haptic") { test_haptic = true; if (ctrl_sec <= 0) ctrl_sec = 3; }
        else if (a == "--help" || a == "-h") {
            std::printf("Usage: hvr-hw-probe.exe [--all] [--display] [--hid] [--all-hid] [--uvc] [--sniff <sec>] [--uvc-stream <sec>] [--controllers <sec>] [--haptic]\n");
            return 0;
        }
    }

    if (!do_display && !do_hid && !do_uvc && ctrl_sec <= 0) {
        do_display = do_hid = do_uvc = true;
    }

    std::printf("HUAWEI VR Glass Self-Owned Hardware Probe Utility (No SteamVR / No HwPCVRAssistant)\n");
    if (do_display) ProbeDisplays();
    if (do_hid) ProbeHidDevices(all_vendors, sniff_sec);
    if (do_uvc) ProbeUvcCameras(uvc_stream_sec);
    if (ctrl_sec > 0) ProbeControllersLive(ctrl_sec, test_haptic);
    std::printf("\nDone.\n");
    return 0;
}
