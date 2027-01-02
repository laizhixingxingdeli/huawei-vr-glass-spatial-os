#pragma once

#include <cstdint>
#include <string>

namespace hvr {

struct HvrRecenterHandoffState {
    float recenter_yaw_rad = 0.0f;
    float pos_offset_x = 0.0f;
    float pos_offset_z = 0.0f;
    bool reclined_mode = false;
    int64_t saved_unix_ms = 0;
};

int64_t GetCurrentUnixTimeMs();

std::string ResolveRecenterHandoffPath(const std::string& telemetry_path);

bool SaveRecenterHandoff(
    const std::string& path,
    float recenter_yaw_rad,
    float pos_offset_x,
    float pos_offset_z,
    bool reclined_mode,
    int64_t override_unix_ms = 0);

bool LoadRecenterHandoffIfFresh(
    const std::string& path,
    int64_t max_age_ms,
    HvrRecenterHandoffState& out_state,
    int64_t* out_age_ms = nullptr);

} // namespace hvr
