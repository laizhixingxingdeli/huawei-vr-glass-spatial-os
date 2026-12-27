#pragma once

#include "../../include/hvr_driver_abi.h"

#include <string>

namespace hvr {

// Dynamic loader for optional self-owned / open-source 6DoF VIO/SLAM DLL plugins (e.g. Basalt VIO)
class SlamPluginHost {
public:
    SlamPluginHost() = default;
    ~SlamPluginHost();

    SlamPluginHost(const SlamPluginHost&) = delete;
    SlamPluginHost& operator=(const SlamPluginHost&) = delete;

    bool Load(const std::string& dll_path, const std::string& calibration_json_path);
    void Unload();
    bool IsLoaded() const { return vtable_ != nullptr && handle_ != nullptr; }
    std::string PluginName() const;

    void PushImu(const HvrImuSample& sample);
    void PushStereoFrame(const HvrStereoFrameView& frame);
    bool GetHeadPose(int64_t target_time_ns, HvrPose& out_pose);
    bool GetControllerState(uint8_t hand_index, int64_t target_time_ns, HvrControllerState& out_state);
    void Recenter();

private:
    void* module_ = nullptr;
    const HvrSlamPluginVTable* vtable_ = nullptr;
    void* handle_ = nullptr;
};

} // namespace hvr
