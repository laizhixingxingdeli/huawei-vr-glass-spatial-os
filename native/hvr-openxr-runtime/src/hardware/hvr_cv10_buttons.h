#pragma once

#include "hvr_hid_transport.h"

#include <atomic>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <thread>

namespace hvr {

enum Cv10HardwareButtons : uint32_t {
    CV10_BTN_NONE     = 0u,
    CV10_BTN_VOL_UP   = 1u << 0,
    CV10_BTN_VOL_DOWN = 1u << 1,
    CV10_BTN_MODE     = 1u << 2,
    CV10_BTN_BACK     = 1u << 3
};

struct Cv10ButtonTelemetry {
    bool connected = false;
    uint16_t pid = 0;
    uint32_t held_mask = 0;
    uint64_t event_count = 0;
    std::string last_button = "none";
};

// =============================================================================
// HUAWEI VR Glass CV10 Hardware Temple Button Monitor (VID_12D1:PID_1092 / 107E)
// - Monitors UsagePage=0x000C (HID Consumer Control) non-exclusively
// - Decodes Volume+, Volume-, Mode/Play, and Recenter long-press / Vol+Vol- chord
// - Pure static report decoder for deterministic unit testing without live USB
// =============================================================================
class HvrCv10ButtonMonitor {
public:
    HvrCv10ButtonMonitor() = default;
    ~HvrCv10ButtonMonitor();

    HvrCv10ButtonMonitor(const HvrCv10ButtonMonitor&) = delete;
    HvrCv10ButtonMonitor& operator=(const HvrCv10ButtonMonitor&) = delete;

    // Decode HID Consumer Control input report (2~4 bytes) into Cv10HardwareButtons mask
    static bool DecodeConsumerControlReport(const uint8_t* data, size_t len, uint32_t& out_mask);

    bool Start(
        uint16_t usb_vid,
        std::function<void()> on_recenter_requested,
        std::function<void(const std::string&)> on_button_action = nullptr);
    void Stop();

    // Register callbacks without launching USB worker thread (for deterministic unit tests)
    void SetCallbacks(
        std::function<void()> on_recenter_requested,
        std::function<void(const std::string&)> on_button_action = nullptr);

    // Feed a decoded button mask directly (used by worker thread & unit tests)
    void ProcessButtonMask(uint32_t mask, int64_t now_ns);

    Cv10ButtonTelemetry GetTelemetry() const;

private:
    void WorkerLoop();
    bool TryOpenConsumerHid();

    uint16_t usb_vid_ = 0x12D1;
    std::function<void()> on_recenter_;
    std::function<void(const std::string&)> on_action_;

    HidTransport hid_;
    std::atomic<bool> running_{false};
    std::atomic<bool> connected_{false};
    std::atomic<uint16_t> active_pid_{0};
    std::thread worker_;

    mutable std::mutex state_mu_;
    uint32_t held_mask_ = 0;
    int64_t mode_press_ns_ = 0;
    bool mode_long_fired_ = false;
    bool chord_fired_ = false;
    uint64_t event_count_ = 0;
    std::string last_button_ = "none";
};

} // namespace hvr
