#include "hvr_recenter_handoff.h"
#include "../core/hvr_logger.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace hvr {

namespace {

bool ReadFileSharedUtf8(const std::string& path, std::string& out) {
    out.clear();
    if (path.empty()) return false;
    std::wstring wp = Utf8ToWideSmart(path);
    if (wp.empty()) return false;

    HANDLE hf = CreateFileW(
        wp.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hf == INVALID_HANDLE_VALUE) return false;

    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(hf, &sz) || sz.QuadPart <= 0 || sz.QuadPart > 16384) {
        CloseHandle(hf);
        return false;
    }

    out.resize(static_cast<size_t>(sz.QuadPart));
    DWORD read_total = 0;
    while (read_total < static_cast<DWORD>(sz.QuadPart)) {
        DWORD chunk = 0;
        if (!ReadFile(hf, out.data() + read_total, static_cast<DWORD>(sz.QuadPart) - read_total, &chunk, nullptr) || chunk == 0) {
            CloseHandle(hf);
            out.clear();
            return false;
        }
        read_total += chunk;
    }
    CloseHandle(hf);
    return true;
}

bool ExtractJsonDouble(const std::string& json, const char* key, double& out_val) {
    std::string needle = std::string("\"") + key + "\"";
    size_t pos = json.find(needle);
    if (pos == std::string::npos) return false;
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return false;
    ++pos;
    while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t')) ++pos;
    if (pos >= json.size()) return false;
    char* endp = nullptr;
    double v = std::strtod(json.c_str() + pos, &endp);
    if (endp == json.c_str() + pos || !std::isfinite(v)) return false;
    out_val = v;
    return true;
}

bool ExtractJsonInt64(const std::string& json, const char* key, int64_t& out_val) {
    std::string needle = std::string("\"") + key + "\"";
    size_t pos = json.find(needle);
    if (pos == std::string::npos) return false;
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return false;
    ++pos;
    while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t')) ++pos;
    if (pos >= json.size()) return false;
    char* endp = nullptr;
    long long v = std::strtoll(json.c_str() + pos, &endp, 10);
    if (endp == json.c_str() + pos) return false;
    out_val = static_cast<int64_t>(v);
    return true;
}

bool ExtractJsonBool(const std::string& json, const char* key, bool& out_val) {
    std::string needle = std::string("\"") + key + "\"";
    size_t pos = json.find(needle);
    if (pos == std::string::npos) return false;
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return false;
    ++pos;
    while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t')) ++pos;
    if (json.compare(pos, 4, "true") == 0) {
        out_val = true;
        return true;
    }
    if (json.compare(pos, 5, "false") == 0) {
        out_val = false;
        return true;
    }
    return false;
}

} // namespace

int64_t GetCurrentUnixTimeMs() {
    FILETIME ft{};
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER ui{};
    ui.LowPart = ft.dwLowDateTime;
    ui.HighPart = ft.dwHighDateTime;
    // Windows FILETIME epoch (1601-01-01) -> Unix epoch (1970-01-01) offset in 100ns ticks
    constexpr uint64_t kEpochDiff100Ns = 116444736000000000ULL;
    if (ui.QuadPart < kEpochDiff100Ns) return 0;
    return static_cast<int64_t>((ui.QuadPart - kEpochDiff100Ns) / 10000ULL);
}

std::string ResolveRecenterHandoffPath(const std::string& telemetry_path) {
    std::string env_path = Logger::GetEnvString("HVR_RECENTER_HANDOFF_FILE");
    if (!env_path.empty()) return env_path;

    std::string dir;
    if (!telemetry_path.empty()) {
        size_t sep = telemetry_path.find_last_of("\\/");
        if (sep != std::string::npos) {
            dir = telemetry_path.substr(0, sep);
        }
    }
    if (dir.empty()) {
        dir = Logger::GetModuleDirectory();
    }
    return dir + "\\hvr_recenter_handoff.json";
}

bool SaveRecenterHandoff(
    const std::string& path,
    float recenter_yaw_rad,
    float pos_offset_x,
    float pos_offset_z,
    bool reclined_mode,
    int64_t override_unix_ms) {
    if (path.empty()) return false;
    if (!std::isfinite(recenter_yaw_rad) || !std::isfinite(pos_offset_x) || !std::isfinite(pos_offset_z)) {
        return false;
    }

    const int64_t now_ms = (override_unix_ms > 0) ? override_unix_ms : GetCurrentUnixTimeMs();
    char buf[384]{};
    int n = std::snprintf(
        buf,
        sizeof(buf),
        "{\n"
        "  \"timestamp_unix_ms\": %lld,\n"
        "  \"recenter_yaw_rad\": %.6f,\n"
        "  \"pos_offset_x\": %.6f,\n"
        "  \"pos_offset_z\": %.6f,\n"
        "  \"reclined_mode\": %s\n"
        "}\n",
        static_cast<long long>(now_ms),
        static_cast<double>(recenter_yaw_rad),
        static_cast<double>(pos_offset_x),
        static_cast<double>(pos_offset_z),
        reclined_mode ? "true" : "false");
    if (n <= 0 || static_cast<size_t>(n) >= sizeof(buf)) return false;

    const std::string tmp_path = path + ".tmp." + std::to_string(GetCurrentProcessId());
    std::wstring wtmp = Utf8ToWideSmart(tmp_path);
    std::wstring wdst = Utf8ToWideSmart(path);
    if (wtmp.empty() || wdst.empty()) return false;

    HANDLE hf = CreateFileW(
        wtmp.c_str(),
        GENERIC_WRITE,
        FILE_SHARE_READ,
        nullptr,
        CREATE_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hf == INVALID_HANDLE_VALUE) return false;

    DWORD written = 0;
    BOOL ok = WriteFile(hf, buf, static_cast<DWORD>(n), &written, nullptr);
    CloseHandle(hf);
    if (!ok || written != static_cast<DWORD>(n)) {
        DeleteFileW(wtmp.c_str());
        return false;
    }

    if (!MoveFileExW(wtmp.c_str(), wdst.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        DeleteFileW(wtmp.c_str());
        return false;
    }
    return true;
}

bool LoadRecenterHandoffIfFresh(
    const std::string& path,
    int64_t max_age_ms,
    HvrRecenterHandoffState& out_state,
    int64_t* out_age_ms) {
    out_state = HvrRecenterHandoffState{};
    if (out_age_ms) *out_age_ms = -1;
    if (path.empty() || max_age_ms <= 0) return false;

    std::string raw;
    if (!ReadFileSharedUtf8(path, raw)) return false;

    int64_t saved_ms = 0;
    double yaw = 0.0, px = 0.0, pz = 0.0;
    bool reclined = false;
    if (!ExtractJsonInt64(raw, "timestamp_unix_ms", saved_ms) ||
        !ExtractJsonDouble(raw, "recenter_yaw_rad", yaw) ||
        !ExtractJsonDouble(raw, "pos_offset_x", px) ||
        !ExtractJsonDouble(raw, "pos_offset_z", pz)) {
        return false;
    }
    ExtractJsonBool(raw, "reclined_mode", reclined);

    const int64_t now_ms = GetCurrentUnixTimeMs();
    const int64_t age_ms = now_ms - saved_ms;
    if (out_age_ms) *out_age_ms = age_ms;
    if (age_ms < 0 || age_ms > max_age_ms) {
        return false;
    }

    // Sanity bounds (yaw within +/- 2*pi, position offset within +/- 50m)
    if (std::fabs(yaw) > 6.30 || std::fabs(px) > 50.0 || std::fabs(pz) > 50.0) {
        return false;
    }

    out_state.recenter_yaw_rad = static_cast<float>(yaw);
    out_state.pos_offset_x = static_cast<float>(px);
    out_state.pos_offset_z = static_cast<float>(pz);
    out_state.reclined_mode = reclined;
    out_state.saved_unix_ms = saved_ms;
    return true;
}

} // namespace hvr
