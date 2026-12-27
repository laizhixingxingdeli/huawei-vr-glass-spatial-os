#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "hvr_display_discovery.h"
#include "../core/hvr_logger.h"

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <cstring>

namespace hvr {

namespace {

std::string WideToUtf8Disp(const wchar_t* wstr) {
    if (!wstr || wstr[0] == L'\0') return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 1) return {};
    std::string out(static_cast<size_t>(needed - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wstr, -1, out.data(), needed, nullptr, nullptr);
    return out;
}

std::string ToUpperAscii(std::string s) {
    for (char& c : s) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    return s;
}

} // namespace

std::string DisplayDiscovery::DecodeEdidManufacturer(uint16_t raw_edid_mfg_id) {
    // Windows DISPLAYCONFIG stores raw EDID bytes 8-9 in little-endian WORD,
    // so byte-swap to big-endian 15-bit 5-5-5 compressed ASCII (1='A' .. 26='Z').
    uint16_t be = static_cast<uint16_t>(((raw_edid_mfg_id & 0x00FFu) << 8) | ((raw_edid_mfg_id & 0xFF00u) >> 8));
    char c1 = static_cast<char>(((be >> 10) & 0x1Fu) + 'A' - 1);
    char c2 = static_cast<char>(((be >> 5) & 0x1Fu) + 'A' - 1);
    char c3 = static_cast<char>((be & 0x1Fu) + 'A' - 1);
    auto valid = [](char c) { return c >= 'A' && c <= 'Z'; };
    if (!valid(c1) || !valid(c2) || !valid(c3)) {
        return "UNK";
    }
    return std::string{c1, c2, c3};
}

std::vector<DiscoveredDisplay> DisplayDiscovery::EnumerateDisplays(
    const std::string& target_edid_mfg,
    uint16_t target_edid_pid,
    const std::string& target_friendly) {
    std::vector<DiscoveredDisplay> out;

    UINT32 num_paths = 0;
    UINT32 num_modes = 0;
    const UINT32 flags = QDC_ALL_PATHS;
    if (GetDisplayConfigBufferSizes(flags, &num_paths, &num_modes) != ERROR_SUCCESS || num_paths == 0) {
        return out;
    }

    std::vector<DISPLAYCONFIG_PATH_INFO> paths(num_paths);
    std::vector<DISPLAYCONFIG_MODE_INFO> modes(num_modes);
    if (QueryDisplayConfig(flags, &num_paths, paths.data(), &num_modes, modes.data(), nullptr) != ERROR_SUCCESS) {
        return out;
    }

    const std::string want_mfg = ToUpperAscii(target_edid_mfg);
    const std::string want_friendly = ToUpperAscii(target_friendly);

    for (UINT32 i = 0; i < num_paths; ++i) {
        const auto& path = paths[i];
        if (!path.targetInfo.targetAvailable) {
            continue;
        }

        // Deduplicate by (adapterId, targetId) — prefer active paths first
        bool already_seen = false;
        for (auto& existing : out) {
            if (existing.adapter_luid_low == path.targetInfo.adapterId.LowPart &&
                existing.adapter_luid_high == path.targetInfo.adapterId.HighPart &&
                existing.target_id == path.targetInfo.id) {
                already_seen = true;
                break;
            }
        }
        if (already_seen) continue;

        DISPLAYCONFIG_TARGET_DEVICE_NAME target_name{};
        target_name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
        target_name.header.size = sizeof(target_name);
        target_name.header.adapterId = path.targetInfo.adapterId;
        target_name.header.id = path.targetInfo.id;

        DiscoveredDisplay d{};
        d.adapter_luid_low = path.targetInfo.adapterId.LowPart;
        d.adapter_luid_high = path.targetInfo.adapterId.HighPart;
        d.target_id = path.targetInfo.id;
        d.is_attached_to_desktop = (path.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0;

        if (DisplayConfigGetDeviceInfo(&target_name.header) == ERROR_SUCCESS) {
            d.friendly_name = WideToUtf8Disp(target_name.monitorFriendlyDeviceName);
            if (target_name.flags.edidIdsValid) {
                d.edid_manufacturer = DecodeEdidManufacturer(target_name.edidManufactureId);
                d.edid_product_code = target_name.edidProductCodeId;
            }
        }

        // Query source GDI name & desktop geometry if attached
        DISPLAYCONFIG_SOURCE_DEVICE_NAME src_name{};
        src_name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
        src_name.header.size = sizeof(src_name);
        src_name.header.adapterId = path.sourceInfo.adapterId;
        src_name.header.id = path.sourceInfo.id;
        if (DisplayConfigGetDeviceInfo(&src_name.header) == ERROR_SUCCESS) {
            d.gdi_device_name = WideToUtf8Disp(src_name.viewGdiDeviceName);
        }

        if (d.is_attached_to_desktop && !d.gdi_device_name.empty()) {
            DEVMODEA dm{};
            dm.dmSize = sizeof(dm);
            if (EnumDisplaySettingsA(d.gdi_device_name.c_str(), ENUM_CURRENT_SETTINGS, &dm)) {
                d.left = dm.dmPosition.x;
                d.top = dm.dmPosition.y;
                d.width = static_cast<int32_t>(dm.dmPelsWidth);
                d.height = static_cast<int32_t>(dm.dmPelsHeight);
                d.refresh_rate_hz = static_cast<float>(dm.dmDisplayFrequency);
            }
        } else if (path.targetInfo.refreshRate.Denominator > 0) {
            d.refresh_rate_hz = static_cast<float>(path.targetInfo.refreshRate.Numerator) /
                                static_cast<float>(path.targetInfo.refreshRate.Denominator);
        }

        std::string u_mfg = ToUpperAscii(d.edid_manufacturer);
        std::string u_name = ToUpperAscii(d.friendly_name);
        bool mfg_match = (!want_mfg.empty() && u_mfg == want_mfg);
        bool pid_match = (target_edid_pid == 0 || d.edid_product_code == target_edid_pid);
        bool name_match = (!want_friendly.empty() && u_name.find(want_friendly) != std::string::npos);

        d.is_huawei_vr_glass = (mfg_match && pid_match) || name_match || (u_mfg == "HWV");
        d.is_head_mounted = d.is_huawei_vr_glass && !d.is_attached_to_desktop;
        out.push_back(std::move(d));
    }

    return out;
}

bool DisplayDiscovery::FindHuaweiVrDisplay(
    DiscoveredDisplay& out_display,
    const std::string& target_edid_mfg,
    uint16_t target_edid_pid,
    const std::string& target_friendly) {
    auto list = EnumerateDisplays(target_edid_mfg, target_edid_pid, target_friendly);
    // Prefer an active desktop-attached HWV display first (for immediate DXGI flip-model scanout)
    for (const auto& d : list) {
        if (d.is_huawei_vr_glass && d.is_attached_to_desktop && d.width > 0 && d.height > 0) {
            out_display = d;
            return true;
        }
    }
    // Otherwise return any available HWV target (e.g. Direct Mode specialized display)
    for (const auto& d : list) {
        if (d.is_huawei_vr_glass) {
            out_display = d;
            return true;
        }
    }
    return false;
}

DisplayCoreProbeResult DisplayDiscovery::ProbeDisplayCoreDirectMode() {
    DisplayCoreProbeResult res{};
    // Check whether Windows.Devices.Display.Core runtime DLL is present on this OS build
    HMODULE mod = LoadLibraryA("Windows.Devices.Display.Core.dll");
    if (mod) {
        res.api_available = true;
        FreeLibrary(mod);
    } else {
        // On Windows 10 2004+, DisplayCore is hosted inside Windows.Devices.Display.dll / OneCore
        HMODULE mod2 = LoadLibraryA("Windows.Devices.Display.dll");
        if (mod2) {
            res.api_available = true;
            FreeLibrary(mod2);
        }
    }

    auto displays = EnumerateDisplays();
    res.total_targets = static_cast<uint32_t>(displays.size());
    for (const auto& d : displays) {
        if (d.is_huawei_vr_glass) {
            res.found_huawei_target = true;
            if (!d.is_attached_to_desktop) {
                res.specialized_hmd_targets++;
            }
        }
    }

    char buf[256];
    snprintf(buf, sizeof(buf),
             "DisplayCore=%s, TotalTargets=%u, SpecializedHmdTargets=%u, HuaweiTargetFound=%s",
             res.api_available ? "Available" : "Unavailable",
             res.total_targets,
             res.specialized_hmd_targets,
             res.found_huawei_target ? "Yes" : "No");
    res.summary = buf;
    return res;
}

} // namespace hvr
