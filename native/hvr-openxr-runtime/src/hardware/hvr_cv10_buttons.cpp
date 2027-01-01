#include "hvr_cv10_buttons.h"
#include "../core/hvr_logger.h"

#include <chrono>

namespace hvr {

HvrCv10ButtonMonitor::~HvrCv10ButtonMonitor() {
    Stop();
}

bool HvrCv10ButtonMonitor::DecodeConsumerControlReport(const uint8_t* data, size_t len, uint32_t& out_mask) {
    out_mask = CV10_BTN_NONE;
    if (!data || len < 2) return false;

    // Standard Windows USB Audio/HID Consumer Control input reports:
    //   Format A (2 bytes): [report_id, bitmask] (bit0=Vol+, bit1=Vol-, bit2=Play/Mode, bit3=Back/Mute)
    //   Format B (3 bytes): [report_id, usage_lo, usage_hi] (16-bit HID Usage ID: 0x00E9=Vol+, 0x00EA=Vol-, 0x00CD=Play/Pause, 0x0224=AC Back, 0x0040=Menu)
    if (len == 2) {
        uint8_t b = data[1];
        if (b == 0xE9) { out_mask = CV10_BTN_VOL_UP; return true; }
        if (b == 0xEA) { out_mask = CV10_BTN_VOL_DOWN; return true; }
        if (b == 0xCD || b == 0x40 || b == 0xB0) { out_mask = CV10_BTN_MODE; return true; }
        if (b & 0x01u) out_mask |= CV10_BTN_VOL_UP;
        if (b & 0x02u) out_mask |= CV10_BTN_VOL_DOWN;
        if (b & 0x04u) out_mask |= CV10_BTN_MODE;
        if (b & 0x08u) out_mask |= CV10_BTN_BACK;
        return true;
    }

    uint16_t usage = static_cast<uint16_t>(data[1]) | (static_cast<uint16_t>(data[2]) << 8);
    if (usage == 0x0000) {
        out_mask = CV10_BTN_NONE;
        return true;
    }
    if (usage == 0x00E9) out_mask |= CV10_BTN_VOL_UP;
    else if (usage == 0x00EA) out_mask |= CV10_BTN_VOL_DOWN;
    else if (usage == 0x00CD || usage == 0x0040 || usage == 0x00B0 || usage == 0x00E2) out_mask |= CV10_BTN_MODE;
    else if (usage == 0x0223 || usage == 0x0224) out_mask |= CV10_BTN_BACK;
    else if ((usage & 0xFF00u) == 0u) {
        if (usage & 0x01u) out_mask |= CV10_BTN_VOL_UP;
        if (usage & 0x02u) out_mask |= CV10_BTN_VOL_DOWN;
        if (usage & 0x04u) out_mask |= CV10_BTN_MODE;
        if (usage & 0x08u) out_mask |= CV10_BTN_BACK;
    }
    return true;
}

bool HvrCv10ButtonMonitor::Start(
    uint16_t usb_vid,
    std::function<void()> on_recenter_requested,
    std::function<void(const std::string&)> on_button_action) {
    Stop();
    usb_vid_ = usb_vid;
    on_recenter_ = std::move(on_recenter_requested);
    on_action_ = std::move(on_button_action);
    running_.store(true);
    worker_ = std::thread(&HvrCv10ButtonMonitor::WorkerLoop, this);
    return true;
}

void HvrCv10ButtonMonitor::SetCallbacks(
    std::function<void()> on_recenter_requested,
    std::function<void(const std::string&)> on_button_action) {
    std::lock_guard<std::mutex> lock(state_mu_);
    on_recenter_ = std::move(on_recenter_requested);
    on_action_ = std::move(on_button_action);
}

void HvrCv10ButtonMonitor::Stop() {
    running_.store(false);
    hid_.CancelPendingIo();
    if (worker_.joinable()) worker_.join();
    hid_.Close();
    connected_.store(false);
    active_pid_.store(0);
}

bool HvrCv10ButtonMonitor::TryOpenConsumerHid() {
    // Prefer CV10 Audio/Button MCU (PID 0x1092), fallback to CV10 bare-glasses Consumer Control (PID 0x107E)
    static const uint16_t kPids[2] = {0x1092, 0x107E};
    for (uint16_t pid : kPids) {
        auto devs = HidTransport::Enumerate(usb_vid_, pid);
        for (const auto& d : devs) {
            if (d.usage_page == 0x000Cu && d.input_report_bytes >= 2 && d.input_report_bytes <= 8) {
                if (hid_.Open(d.device_path)) {
                    active_pid_.store(pid);
                    connected_.store(true);
                    HVR_LOG_INFO("Cv10Btn", "Connected CV10 temple buttons HID (VID=0x%04X PID=0x%04X In=%uB)",
                                 d.vendor_id, d.product_id, d.input_report_bytes);
                    return true;
                }
            }
        }
    }
    return false;
}

void HvrCv10ButtonMonitor::ProcessButtonMask(uint32_t mask, int64_t now_ns) {
    bool fire_recenter = false;
    std::string fire_action;

    {
        std::lock_guard<std::mutex> lock(state_mu_);
        const uint32_t prev = held_mask_;
        const uint32_t pressed = mask & ~prev;
        const uint32_t released = prev & ~mask;
        held_mask_ = mask;

        // Simultaneous Vol+ and Vol- chord triggers instant hands-free Recenter!
        const bool chord_now = ((mask & CV10_BTN_VOL_UP) != 0) && ((mask & CV10_BTN_VOL_DOWN) != 0);
        if (chord_now && !chord_fired_) {
            chord_fired_ = true;
            fire_recenter = true;
            fire_action = "recenter_chord";
            last_button_ = fire_action;
            event_count_++;
        } else if (!chord_now) {
            chord_fired_ = false;
        }

        if ((pressed & CV10_BTN_VOL_UP) && !chord_now) {
            last_button_ = "vol_up";
            event_count_++;
            fire_action = last_button_;
        } else if ((pressed & CV10_BTN_VOL_DOWN) && !chord_now) {
            last_button_ = "vol_down";
            event_count_++;
            fire_action = last_button_;
        } else if (pressed & CV10_BTN_BACK) {
            last_button_ = "back";
            event_count_++;
            fire_action = last_button_;
        }

        // Mode button: short press (<0.55s) emits mode_short; long hold (>=0.55s) triggers Recenter
        if (pressed & CV10_BTN_MODE) {
            mode_press_ns_ = now_ns;
            mode_long_fired_ = false;
        }
        if ((mask & CV10_BTN_MODE) && !mode_long_fired_ && mode_press_ns_ > 0 &&
            (now_ns - mode_press_ns_) >= 550000000LL) {
            mode_long_fired_ = true;
            fire_recenter = true;
            fire_action = "mode_long_recenter";
            last_button_ = fire_action;
            event_count_++;
        }
        if (released & CV10_BTN_MODE) {
            if (!mode_long_fired_ && mode_press_ns_ > 0) {
                last_button_ = "mode_short";
                event_count_++;
                fire_action = last_button_;
            }
            mode_press_ns_ = 0;
            mode_long_fired_ = false;
        }
    }

    if (fire_recenter && on_recenter_) {
        HVR_LOG_INFO("Cv10Btn", "CV10 temple hardware button triggered Recenter (%s)", fire_action.c_str());
        on_recenter_();
    }
    if (!fire_action.empty() && on_action_) {
        on_action_(fire_action);
    }
}

void HvrCv10ButtonMonitor::WorkerLoop() {
    uint8_t buf[16]{};
    while (running_.load()) {
        if (!hid_.IsOpen()) {
            connected_.store(false);
            if (!TryOpenConsumerHid()) {
                for (int i = 0; i < 30 && running_.load(); ++i) {
                    std::this_thread::sleep_for(std::chrono::milliseconds(100));
                }
                continue;
            }
        }

        size_t req = hid_.Info().input_report_bytes > 0 ? hid_.Info().input_report_bytes : 2u;
        if (req > sizeof(buf)) req = sizeof(buf);
        int n = hid_.ReadReport(buf, req, 80);
        if (!running_.load()) break;
        if (n < 0) {
            hid_.Close();
            connected_.store(false);
            active_pid_.store(0);
            continue;
        }

        int64_t now_ns = GetMonotonicTimeNs();
        if (n == 0) {
            // Tick long-press hold timer even when no new report arrived
            uint32_t cur = 0;
            {
                std::lock_guard<std::mutex> lock(state_mu_);
                cur = held_mask_;
            }
            if (cur & CV10_BTN_MODE) {
                ProcessButtonMask(cur, now_ns);
            }
            continue;
        }

        uint32_t mask = CV10_BTN_NONE;
        if (DecodeConsumerControlReport(buf, static_cast<size_t>(n), mask)) {
            ProcessButtonMask(mask, now_ns);
        }
    }
}

Cv10ButtonTelemetry HvrCv10ButtonMonitor::GetTelemetry() const {
    std::lock_guard<std::mutex> lock(state_mu_);
    Cv10ButtonTelemetry t{};
    t.connected = connected_.load();
    t.pid = active_pid_.load();
    t.held_mask = held_mask_;
    t.event_count = event_count_;
    t.last_button = last_button_;
    return t;
}

} // namespace hvr
