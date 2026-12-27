#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "hvr_slam_plugin.h"
#include "../core/hvr_logger.h"

namespace hvr {

SlamPluginHost::~SlamPluginHost() {
    Unload();
}

bool SlamPluginHost::Load(const std::string& dll_path, const std::string& calibration_json_path) {
    Unload();
    if (dll_path.empty()) return false;

    HMODULE mod = LoadLibraryA(dll_path.c_str());
    if (!mod) {
        HVR_LOG_WARN("SLAM", "Failed to LoadLibrary('%s'), err=%lu", dll_path.c_str(), GetLastError());
        return false;
    }

    auto getter = reinterpret_cast<PFN_hvr_slam_plugin_get_vtable>(
        GetProcAddress(mod, "hvr_slam_plugin_get_vtable"));
    if (!getter) {
        HVR_LOG_ERROR("SLAM", "Plugin '%s' does not export hvr_slam_plugin_get_vtable", dll_path.c_str());
        FreeLibrary(mod);
        return false;
    }

    const HvrSlamPluginVTable* vt = getter();
    if (!vt || vt->abi_version != HVR_DRIVER_ABI_VERSION || !vt->create || !vt->destroy) {
        HVR_LOG_ERROR("SLAM", "Plugin '%s' has incompatible ABI version", dll_path.c_str());
        FreeLibrary(mod);
        return false;
    }

    void* h = vt->create(calibration_json_path.empty() ? nullptr : calibration_json_path.c_str());
    if (!h) {
        HVR_LOG_ERROR("SLAM", "Plugin '%s' create() returned null", dll_path.c_str());
        FreeLibrary(mod);
        return false;
    }

    module_ = mod;
    vtable_ = vt;
    handle_ = h;
    HVR_LOG_INFO("SLAM", "Loaded 6DoF SLAM plugin '%s' (%s)",
                 vt->plugin_name ? vt->plugin_name : "unnamed", dll_path.c_str());
    return true;
}

void SlamPluginHost::Unload() {
    if (vtable_ && handle_ && vtable_->destroy) {
        vtable_->destroy(handle_);
    }
    handle_ = nullptr;
    vtable_ = nullptr;
    if (module_) {
        FreeLibrary(static_cast<HMODULE>(module_));
        module_ = nullptr;
    }
}

std::string SlamPluginHost::PluginName() const {
    if (!vtable_ || !vtable_->plugin_name) return {};
    return vtable_->plugin_name;
}

void SlamPluginHost::PushImu(const HvrImuSample& sample) {
    if (vtable_ && handle_ && vtable_->push_imu) {
        vtable_->push_imu(handle_, &sample);
    }
}

void SlamPluginHost::PushStereoFrame(const HvrStereoFrameView& frame) {
    if (vtable_ && handle_ && vtable_->push_stereo_frame) {
        vtable_->push_stereo_frame(handle_, &frame);
    }
}

bool SlamPluginHost::GetHeadPose(int64_t target_time_ns, HvrPose& out_pose) {
    if (vtable_ && handle_ && vtable_->get_head_pose) {
        return vtable_->get_head_pose(handle_, target_time_ns, &out_pose) != 0;
    }
    return false;
}

bool SlamPluginHost::GetControllerState(uint8_t hand_index, int64_t target_time_ns, HvrControllerState& out_state) {
    if (vtable_ && handle_ && vtable_->get_controller_state) {
        return vtable_->get_controller_state(handle_, hand_index, target_time_ns, &out_state) != 0;
    }
    return false;
}

void SlamPluginHost::Recenter() {
    if (vtable_ && handle_ && vtable_->recenter) {
        vtable_->recenter(handle_);
    }
}

} // namespace hvr
