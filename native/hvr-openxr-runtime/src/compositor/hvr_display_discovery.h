#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace hvr {

struct DiscoveredDisplay {
    std::string gdi_device_name;    // e.g. "\\\\.\\DISPLAY2"
    std::string friendly_name;      // e.g. "HUAWEIAV03"
    std::string edid_manufacturer;  // e.g. "HWV"
    uint16_t edid_product_code = 0; // e.g. 3
    int32_t left = 0;
    int32_t top = 0;
    int32_t width = 0;
    int32_t height = 0;
    float refresh_rate_hz = 0.0f;
    bool is_attached_to_desktop = false;
    bool is_head_mounted = false;
    bool is_huawei_vr_glass = false;
    uint32_t adapter_luid_low = 0;
    int32_t adapter_luid_high = 0;
    uint32_t target_id = 0;
};

struct DisplayCoreProbeResult {
    bool api_available = false;
    uint32_t total_targets = 0;
    uint32_t specialized_hmd_targets = 0;
    bool found_huawei_target = false;
    std::string summary;
};

class DisplayDiscovery {
public:
    // Enumerate all connected display targets via Win32 DisplayConfig + EDID + GDI geometry
    static std::vector<DiscoveredDisplay> EnumerateDisplays(
        const std::string& target_edid_mfg = "HWV",
        uint16_t target_edid_pid = 3,
        const std::string& target_friendly = "HUAWEIAV03");

    // Find best matching HUAWEI VR Glass display (returns true if found)
    static bool FindHuaweiVrDisplay(
        DiscoveredDisplay& out_display,
        const std::string& target_edid_mfg = "HWV",
        uint16_t target_edid_pid = 3,
        const std::string& target_friendly = "HUAWEIAV03");

    // Probe Windows.Devices.Display.Core (WinRT DirectMode specialized display targets)
    static DisplayCoreProbeResult ProbeDisplayCoreDirectMode();

    // Decode 2-byte big-endian EDID manufacturer ID into 3-letter PNP code (e.g. 0xF622 -> "HWV")
    static std::string DecodeEdidManufacturer(uint16_t raw_edid_mfg_id);
};

} // namespace hvr
