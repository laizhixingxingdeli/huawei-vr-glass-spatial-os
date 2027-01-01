#include "hvr_config.h"
#include "hvr_logger.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <unordered_map>

namespace hvr {

namespace {

bool FileExists(const std::string& path) {
    std::wstring wp = Utf8ToWideSmart(path);
    if (wp.empty()) return false;
    DWORD attr = GetFileAttributesW(wp.c_str());
    return (attr != INVALID_FILE_ATTRIBUTES) && ((attr & FILE_ATTRIBUTE_DIRECTORY) == 0);
}

// Read UTF-8 text file with FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
// so concurrent MoveFileExW atomic replacements from Unity never hit sharing violations.
bool ReadSharedTextFile(const std::string& path, std::string& out_text) {
    out_text.clear();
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
    if (hf == INVALID_HANDLE_VALUE) {
        return false;
    }

    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(hf, &sz) || sz.QuadPart < 0 || sz.QuadPart > (8LL * 1024 * 1024)) {
        CloseHandle(hf);
        return false;
    }

    const DWORD to_read = static_cast<DWORD>(sz.QuadPart);
    out_text.resize(to_read);
    DWORD total_read = 0;
    while (total_read < to_read) {
        DWORD chunk = 0;
        if (!ReadFile(hf, out_text.data() + total_read, to_read - total_read, &chunk, nullptr)) {
            CloseHandle(hf);
            out_text.clear();
            return false;
        }
        if (chunk == 0) break;
        total_read += chunk;
    }
    CloseHandle(hf);
    out_text.resize(total_read);
    return true;
}

// Minimal flat JSON key-value parser (strings, numbers, booleans) — zero external dependencies
std::unordered_map<std::string, std::string> ParseFlatJson(const std::string& text) {
    std::unordered_map<std::string, std::string> kv;
    size_t i = 0;
    const size_t n = text.size();

    auto skip_ws = [&]() {
        while (i < n && (text[i] == ' ' || text[i] == '\t' || text[i] == '\r' || text[i] == '\n' || text[i] == ',')) {
            ++i;
        }
    };

    auto parse_string = [&]() -> std::string {
        std::string s;
        if (i >= n || text[i] != '"') return s;
        ++i;
        while (i < n && text[i] != '"') {
            if (text[i] == '\\' && i + 1 < n) {
                ++i;
                if (text[i] == 'n') s.push_back('\n');
                else if (text[i] == 't') s.push_back('\t');
                else s.push_back(text[i]);
            } else {
                s.push_back(text[i]);
            }
            ++i;
        }
        if (i < n && text[i] == '"') ++i;
        return s;
    };

    while (i < n) {
        skip_ws();
        if (i >= n) break;
        if (text[i] == '{' || text[i] == '}') {
            ++i;
            continue;
        }
        if (text[i] != '"') {
            ++i;
            continue;
        }
        std::string key = parse_string();
        skip_ws();
        if (i >= n || text[i] != ':') continue;
        ++i;
        skip_ws();
        if (i >= n) break;

        if (text[i] == '"') {
            kv[key] = parse_string();
        } else if (text[i] == '{' || text[i] == '[') {
            // Skip nested block
            char open_ch = text[i];
            char close_ch = (open_ch == '{') ? '}' : ']';
            int depth = 0;
            bool in_str = false;
            while (i < n) {
                if (in_str && text[i] == '\\' && i + 1 < n) {
                    i += 2;
                    continue;
                }
                if (text[i] == '"') in_str = !in_str;
                if (!in_str) {
                    if (text[i] == open_ch) depth++;
                    else if (text[i] == close_ch) {
                        depth--;
                        if (depth == 0) { ++i; break; }
                    }
                }
                ++i;
            }
        } else {
            size_t start = i;
            while (i < n && text[i] != ',' && text[i] != '}' && text[i] != '\r' && text[i] != '\n') {
                ++i;
            }
            std::string val = text.substr(start, i - start);
            while (!val.empty() && std::isspace(static_cast<unsigned char>(val.back()))) val.pop_back();
            kv[key] = val;
        }
    }

    return kv;
}

bool TryGetString(const std::unordered_map<std::string, std::string>& m, const char* k, std::string& out) {
    auto it = m.find(k);
    if (it == m.end()) return false;
    out = it->second;
    return true;
}

bool TryGetFloat(const std::unordered_map<std::string, std::string>& m, const char* k, float& out) {
    auto it = m.find(k);
    if (it == m.end()) return false;
    try {
        out = std::stof(it->second);
        return true;
    } catch (...) {
        return false;
    }
}

bool TryGetInt(const std::unordered_map<std::string, std::string>& m, const char* k, int& out) {
    auto it = m.find(k);
    if (it == m.end()) return false;
    try {
        out = std::stoi(it->second, nullptr, 0);
        return true;
    } catch (...) {
        return false;
    }
}

bool TryGetBool(const std::unordered_map<std::string, std::string>& m, const char* k, bool& out) {
    auto it = m.find(k);
    if (it == m.end()) return false;
    if (it->second == "true" || it->second == "1") { out = true; return true; }
    if (it->second == "false" || it->second == "0") { out = false; return true; }
    return false;
}

} // namespace

std::vector<uint8_t> ParseHexBytes(const std::string& hex_str) {
    std::vector<uint8_t> out;
    std::string cleaned;
    cleaned.reserve(hex_str.size());
    for (char c : hex_str) {
        if (std::isxdigit(static_cast<unsigned char>(c))) {
            cleaned.push_back(c);
        }
    }
    for (size_t i = 0; i + 1 < cleaned.size(); i += 2) {
        char byte_str[3] = {cleaned[i], cleaned[i + 1], '\0'};
        out.push_back(static_cast<uint8_t>(std::strtoul(byte_str, nullptr, 16)));
    }
    return out;
}

std::string DeriveLocalOverridePath(const std::string& base_path) {
    if (base_path.size() <= 5) return {};
    auto ends_with_ci = [&](const char* suffix) {
        size_t slen = std::strlen(suffix);
        if (base_path.size() < slen) return false;
        size_t off = base_path.size() - slen;
        for (size_t i = 0; i < slen; ++i) {
            char a = static_cast<char>(std::tolower(static_cast<unsigned char>(base_path[off + i])));
            char b = static_cast<char>(std::tolower(static_cast<unsigned char>(suffix[i])));
            if (a != b) return false;
        }
        return true;
    };
    if (ends_with_ci(".local.json")) return {};
    if (!ends_with_ci(".json")) return {};
    return base_path.substr(0, base_path.size() - 5) + ".local.json";
}

uint64_t GetEffectiveConfigStamp(const std::string& base_path) {
    if (base_path.empty()) return 0;
    std::wstring wbase = Utf8ToWideSmart(base_path);
    if (wbase.empty()) return 0;
    WIN32_FILE_ATTRIBUTE_DATA fad_base{};
    if (!GetFileAttributesExW(wbase.c_str(), GetFileExInfoStandard, &fad_base)) {
        return 0;
    }
    if (fad_base.nFileSizeHigh == 0 && fad_base.nFileSizeLow < 24) {
        return 0; // Mid-write truncated file
    }
    uint64_t base_mt = ((static_cast<uint64_t>(fad_base.ftLastWriteTime.dwHighDateTime) << 32) |
                        fad_base.ftLastWriteTime.dwLowDateTime) ^
                       (static_cast<uint64_t>(fad_base.nFileSizeLow) * 0x9E3779B185EBCA87ULL);

    std::string local_path = DeriveLocalOverridePath(base_path);
    if (!local_path.empty()) {
        std::wstring wlocal = Utf8ToWideSmart(local_path);
        WIN32_FILE_ATTRIBUTE_DATA fad_local{};
        if (!wlocal.empty() && GetFileAttributesExW(wlocal.c_str(), GetFileExInfoStandard, &fad_local)) {
            if (fad_local.nFileSizeHigh == 0 && fad_local.nFileSizeLow < 2) {
                return 0; // Mid-write empty override file
            }
            uint64_t local_mt = ((static_cast<uint64_t>(fad_local.ftLastWriteTime.dwHighDateTime) << 32) |
                                 fad_local.ftLastWriteTime.dwLowDateTime) ^
                                (static_cast<uint64_t>(fad_local.nFileSizeLow) * 0xC2B2AE3D27D4EB4FULL);
            return base_mt ^ (local_mt * 0x9E3779B97F4A7C15ULL + 0x517CC1B727220A95ULL);
        }
    }
    return base_mt;
}

bool LoadEffectiveOpticsProfile(const std::string& base_path, HvrOpticsProfile& p) {
    bool ok = LoadOpticsProfile(base_path, p);
    std::string local_path = DeriveLocalOverridePath(base_path);
    if (!local_path.empty() && FileExists(local_path)) {
        ok = LoadOpticsProfile(local_path, p) || ok;
    }
    return ok;
}

bool LoadEffectiveHidProtocolConfig(const std::string& base_path, HvrHidProtocolConfig& c) {
    bool ok = LoadHidProtocolConfig(base_path, c);
    std::string local_path = DeriveLocalOverridePath(base_path);
    if (!local_path.empty() && FileExists(local_path)) {
        ok = LoadHidProtocolConfig(local_path, c) || ok;
    }
    return ok;
}

std::string ResolveConfigFile(const char* env_override_var, const std::string& filename) {
    std::string env_path = Logger::GetEnvString(env_override_var);
    if (!env_path.empty() && FileExists(env_path)) {
        return env_path;
    }

    std::string mod_dir = Logger::GetModuleDirectory();
    std::string candidates[] = {
        mod_dir + "\\" + filename,
        mod_dir + "\\config\\" + filename,
        mod_dir + "\\..\\config\\" + filename,
        "c:\\program1\\VR\\native\\hvr-openxr-runtime\\config\\" + filename
    };

    for (const auto& c : candidates) {
        if (FileExists(c)) {
            return c;
        }
    }
    return {};
}

bool LoadOpticsProfile(const std::string& path, HvrOpticsProfile& p) {
    std::string raw_json;
    if (!ReadSharedTextFile(path, raw_json)) return false;
    auto m = ParseFlatJson(raw_json);
    if (m.empty()) return false;

    TryGetString(m, "device_name", p.device_name);
    TryGetString(m, "edid_manufacturer", p.edid_manufacturer);
    TryGetString(m, "edid_friendly_name", p.edid_friendly_name);
    TryGetString(m, "compositor_mode", p.compositor_mode);

    int tmp = 0;
    if (TryGetInt(m, "edid_product_code", tmp)) p.edid_product_code = static_cast<uint16_t>(tmp);
    if (TryGetInt(m, "panel_width", tmp)) p.panel_width = static_cast<uint32_t>(tmp);
    if (TryGetInt(m, "panel_height", tmp)) p.panel_height = static_cast<uint32_t>(tmp);
    if (TryGetInt(m, "recommended_eye_width", tmp)) p.recommended_eye_width = static_cast<uint32_t>(tmp);
    if (TryGetInt(m, "recommended_eye_height", tmp)) p.recommended_eye_height = static_cast<uint32_t>(tmp);
    if (TryGetInt(m, "max_eye_width", tmp)) p.max_eye_width = static_cast<uint32_t>(tmp);
    if (TryGetInt(m, "max_eye_height", tmp)) p.max_eye_height = static_cast<uint32_t>(tmp);
    if (TryGetInt(m, "preview_width", tmp)) p.preview_width = static_cast<uint32_t>(tmp);
    if (TryGetInt(m, "preview_height", tmp)) p.preview_height = static_cast<uint32_t>(tmp);

    TryGetFloat(m, "refresh_rate_hz", p.refresh_rate_hz);
    TryGetFloat(m, "ipd_meters", p.ipd_meters);
    TryGetFloat(m, "eye_relief_meters", p.eye_relief_meters);
    TryGetFloat(m, "seconds_from_vsync_to_photons", p.seconds_from_vsync_to_photons);
    TryGetFloat(m, "fov_left_deg", p.fov_left_deg);
    TryGetFloat(m, "fov_right_deg", p.fov_right_deg);
    TryGetFloat(m, "fov_up_deg", p.fov_up_deg);
    TryGetFloat(m, "fov_down_deg", p.fov_down_deg);
    TryGetBool(m, "distortion_enabled", p.distortion_enabled);
    TryGetBool(m, "swap_eyes", p.swap_eyes);
    TryGetInt(m, "left_eye_rotation_deg", p.left_eye_rotation_deg);
    TryGetInt(m, "right_eye_rotation_deg", p.right_eye_rotation_deg);
    TryGetBool(m, "flip_x", p.flip_x);
    TryGetBool(m, "flip_y", p.flip_y);
    TryGetFloat(m, "lens_center_offset_x", p.lens_center_offset_x);
    TryGetFloat(m, "lens_center_offset_y", p.lens_center_offset_y);
    TryGetFloat(m, "lens_center_offset_y_diff", p.lens_center_offset_y_diff);
    TryGetFloat(m, "distortion_scale", p.distortion_scale);
    TryGetFloat(m, "k1_red", p.k1_red);
    TryGetFloat(m, "k2_red", p.k2_red);
    TryGetFloat(m, "k3_red", p.k3_red);
    TryGetFloat(m, "k1_green", p.k1_green);
    TryGetFloat(m, "k2_green", p.k2_green);
    TryGetFloat(m, "k3_green", p.k3_green);
    TryGetFloat(m, "k1_blue", p.k1_blue);
    TryGetFloat(m, "k2_blue", p.k2_blue);
    TryGetFloat(m, "k3_blue", p.k3_blue);
    TryGetFloat(m, "vignette_start_radius", p.vignette_start_radius);
    TryGetFloat(m, "vignette_end_radius", p.vignette_end_radius);
    TryGetFloat(m, "sharpness", p.sharpness);
    TryGetFloat(m, "brightness", p.brightness);
    TryGetFloat(m, "contrast", p.contrast);
    TryGetFloat(m, "gamma", p.gamma);
    TryGetInt(m, "passthrough_mode", p.passthrough_mode);
    TryGetInt(m, "passthrough_camera_mode", p.passthrough_camera_mode);
    TryGetFloat(m, "passthrough_opacity", p.passthrough_opacity);
    TryGetInt(m, "passthrough_tint", p.passthrough_tint);
    TryGetFloat(m, "left_diopter_deg", p.left_diopter_deg);
    TryGetFloat(m, "right_diopter_deg", p.right_diopter_deg);
    TryGetBool(m, "auto_diopter_balance", p.auto_diopter_balance);
    TryGetFloat(m, "left_eye_scale_trim", p.left_eye_scale_trim);
    TryGetFloat(m, "right_eye_scale_trim", p.right_eye_scale_trim);
    TryGetBool(m, "reclined_mode", p.reclined_mode);
    TryGetFloat(m, "standing_eye_height_meters", p.standing_eye_height_meters);

    p.lens_center_offset_y_diff = std::clamp(p.lens_center_offset_y_diff, -0.08f, 0.08f);
    p.left_diopter_deg = std::clamp(p.left_diopter_deg, 0.0f, 700.0f);
    p.right_diopter_deg = std::clamp(p.right_diopter_deg, 0.0f, 700.0f);
    p.left_eye_scale_trim = std::clamp(p.left_eye_scale_trim, -0.06f, 0.06f);
    p.right_eye_scale_trim = std::clamp(p.right_eye_scale_trim, -0.06f, 0.06f);

    std::string env_mode = Logger::GetEnvString("HVR_COMPOSITOR_MODE");
    if (!env_mode.empty()) {
        p.compositor_mode = env_mode;
    }

    HVR_LOG_INFO("Config", "Loaded optics profile '%s' (%s %ux%u@%.1fHz, mode=%s)",
                 path.c_str(), p.device_name.c_str(), p.panel_width, p.panel_height,
                 p.refresh_rate_hz, p.compositor_mode.c_str());
    return true;
}

bool LoadHidProtocolConfig(const std::string& path, HvrHidProtocolConfig& c) {
    std::string raw_json;
    if (!ReadSharedTextFile(path, raw_json)) return false;
    auto m = ParseFlatJson(raw_json);
    if (m.empty()) return false;

    int tmp = 0;
    if (TryGetInt(m, "usb_vid", tmp)) c.usb_vid = static_cast<uint16_t>(tmp);
    if (TryGetInt(m, "cv10_pid", tmp)) c.cv10_pid = static_cast<uint16_t>(tmp);
    if (TryGetInt(m, "cg012_pid", tmp)) c.cg012_pid = static_cast<uint16_t>(tmp);
    if (TryGetInt(m, "opentrack_udp_port", tmp)) c.opentrack_udp_port = static_cast<uint16_t>(tmp);

    TryGetString(m, "preferred_device", c.preferred_device);
    TryGetString(m, "packet_mode", c.packet_mode);
    TryGetInt(m, "report_id_filter", c.report_id_filter);
    TryGetInt(m, "min_report_bytes", c.min_report_bytes);
    TryGetFloat(m, "imu_sample_rate_hz", c.imu_sample_rate_hz);
    TryGetInt(m, "gyro_offset_bytes", c.gyro_offset_bytes);
    TryGetInt(m, "accel_offset_bytes", c.accel_offset_bytes);
    TryGetInt(m, "quat_offset_bytes", c.quat_offset_bytes);
    TryGetBool(m, "quat_is_float32", c.quat_is_float32);
    TryGetFloat(m, "gyro_scale_rad_per_lsb", c.gyro_scale_rad_per_lsb);
    TryGetFloat(m, "accel_scale_m_s2_per_lsb", c.accel_scale_m_s2_per_lsb);
    TryGetInt(m, "axis_map_x", c.axis_map_x);
    TryGetInt(m, "axis_map_y", c.axis_map_y);
    TryGetInt(m, "axis_map_z", c.axis_map_z);
    TryGetFloat(m, "mount_pitch_offset_deg", c.mount_pitch_offset_deg);
    TryGetFloat(m, "mount_roll_offset_deg", c.mount_roll_offset_deg);
    TryGetBool(m, "enable_stereo_vio_6dof", c.enable_stereo_vio_6dof);
    TryGetBool(m, "reclined_mode", c.reclined_mode);
    TryGetInt(m, "recenter_nonce", c.recenter_nonce);
    TryGetBool(m, "enable_controller_haptics", c.enable_controller_haptics);
    TryGetFloat(m, "haptics_intensity_scale", c.haptics_intensity_scale);
    c.haptics_intensity_scale = std::clamp(c.haptics_intensity_scale, 0.10f, 1.0f);
    TryGetBool(m, "enable_cv10_mag_yaw_lock", c.enable_cv10_mag_yaw_lock);
    TryGetBool(m, "enable_controller_pnp_eskf", c.enable_controller_pnp_eskf);
    TryGetFloat(m, "madgwick_beta", c.madgwick_beta);
    TryGetBool(m, "auto_gyro_bias_calibration", c.auto_gyro_bias_calibration);
    TryGetBool(m, "enable_opentrack_udp", c.enable_opentrack_udp);
    TryGetBool(m, "enable_keyboard_sim_fallback", c.enable_keyboard_sim_fallback);
    TryGetString(m, "slam_plugin_dll", c.slam_plugin_dll);

    std::string hex;
    if (TryGetString(m, "wake_feature_report_hex", hex)) {
        c.wake_feature_report = hex.empty() ? std::vector<uint8_t>{} : ParseHexBytes(hex);
    }
    if (TryGetString(m, "wake_output_report_hex", hex)) {
        c.wake_output_report = hex.empty() ? std::vector<uint8_t>{} : ParseHexBytes(hex);
    }

    HVR_LOG_INFO("Config", "Loaded HID protocol config '%s' (VID=0x%04X CV10=0x%04X CG012=0x%04X mode=%s)",
                 path.c_str(), c.usb_vid, c.cv10_pid, c.cg012_pid, c.packet_mode.c_str());
    return true;
}

void ComputePerEyeDiopterCompensation(
    const HvrOpticsProfile& profile,
    EyeDiopterCompensation& out_left,
    EyeDiopterCompensation& out_right) {
    // CV10 Pancake folded lens effective focal length f0 = 23.5 mm (0.0235 m) & nodal eye relief de = 14.5 mm (0.0145 m).
    // Exact ABCD ray-transfer chief-ray angular magnification at myopia setting |D| = deg / 100.0 (0.00D ~ 7.00D):
    //   M(|D|) = (1 + f0 * |D|) / (1 + de * |D|)
    constexpr float kPancakeEflMeters = 0.0235f;
    constexpr float kNodalEyeReliefMeters = 0.0145f;
    constexpr float kFixedMechanicalIpdMeters = 0.0630f;

    const float deg_l = std::clamp(profile.left_diopter_deg, 0.0f, 700.0f);
    const float deg_r = std::clamp(profile.right_diopter_deg, 0.0f, 700.0f);
    const float dl = deg_l * 0.01f;
    const float dr = deg_r * 0.01f;

    const float mag_l = (1.0f + kPancakeEflMeters * dl) / (1.0f + kNodalEyeReliefMeters * dl);
    const float mag_r = (1.0f + kPancakeEflMeters * dr) / (1.0f + kNodalEyeReliefMeters * dr);
    const float mag_ref = std::min(mag_l, mag_r);
    const float d_ref = std::min(dl, dr);

    out_left.optical_magnification = mag_l;
    out_right.optical_magnification = mag_r;

    const float trim_l = 1.0f + std::clamp(profile.left_eye_scale_trim, -0.06f, 0.06f);
    const float trim_r = 1.0f + std::clamp(profile.right_eye_scale_trim, -0.06f, 0.06f);

    if (profile.auto_diopter_balance) {
        // UV zoom > 1.0 samples slightly wider UV per panel pixel -> shrinks panel image by mag_ref / mag_eye,
        // canceling physical pancake over-magnification so Left & Right retinal images have identical angular size.
        out_left.uv_zoom = std::clamp((mag_l / mag_ref) * trim_l, 0.92f, 1.12f);
        out_right.uv_zoom = std::clamp((mag_r / mag_ref) * trim_r, 0.92f, 1.12f);

        // Transverse R/B chromatic dispersion shift across focus barrel travel (~0.038% per 100 deg)
        out_left.lca_red_mul = 1.0f - 0.00038f * dl;
        out_left.lca_blue_mul = 1.0f + 0.00038f * dl;
        out_right.lca_red_mul = 1.0f - 0.00038f * dr;
        out_right.lca_blue_mul = 1.0f + 0.00038f * dr;

        // Prentice's rule differential horizontal phoria compensation when user IPD != 63.0 mm mechanical lens pitch
        const float half_ipd_delta = (std::clamp(profile.ipd_meters, 0.052f, 0.076f) - kFixedMechanicalIpdMeters) * 0.5f;
        out_left.prism_center_dx = std::clamp(-half_ipd_delta * (dl - d_ref), -0.025f, 0.025f);
        out_right.prism_center_dx = std::clamp(half_ipd_delta * (dr - d_ref), -0.025f, 0.025f);

        // Subtle off-nominal conjugate MTF micro-sharpening (+1.4% CAS per 100 deg)
        const float base_sharp = std::clamp(profile.sharpness, 0.0f, 1.0f);
        out_left.effective_sharpness = std::clamp(base_sharp + 0.014f * dl, 0.0f, 1.0f);
        out_right.effective_sharpness = std::clamp(base_sharp + 0.014f * dr, 0.0f, 1.0f);
    } else {
        out_left.uv_zoom = std::clamp(trim_l, 0.92f, 1.12f);
        out_right.uv_zoom = std::clamp(trim_r, 0.92f, 1.12f);
        out_left.lca_red_mul = 1.0f;
        out_left.lca_blue_mul = 1.0f;
        out_right.lca_red_mul = 1.0f;
        out_right.lca_blue_mul = 1.0f;
        out_left.prism_center_dx = 0.0f;
        out_right.prism_center_dx = 0.0f;
        out_left.effective_sharpness = std::clamp(profile.sharpness, 0.0f, 1.0f);
        out_right.effective_sharpness = std::clamp(profile.sharpness, 0.0f, 1.0f);
    }
}

} // namespace hvr
