#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>

#define XR_USE_PLATFORM_WIN32
#define XR_USE_GRAPHICS_API_D3D11
#include <openxr/openxr.h>
#include <openxr/openxr_platform.h>
#include <openxr/openxr_loader_negotiation.h>

#include "../compositor/hvr_d3d11_compositor.h"
#include "../core/hvr_config.h"
#include "../core/hvr_logger.h"
#include "../core/hvr_math.h"
#include "../hardware/hvr_imu_tracker.h"

#include <atomic>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

namespace hvr {

struct OpenXrInstance;
struct OpenXrSession;
struct OpenXrActionSet;
struct OpenXrAction;
struct OpenXrSpace;
struct OpenXrSwapchain;

struct OpenXrEventItem {
    XrEventDataBuffer buffer{};
};

struct OpenXrAction {
    OpenXrActionSet* action_set = nullptr;
    XrActionType type = XR_ACTION_TYPE_BOOLEAN_INPUT;
    std::string name;
    std::string localized_name;
    std::vector<XrPath> subaction_paths;
};

struct OpenXrActionSet {
    OpenXrInstance* instance = nullptr;
    std::string name;
    std::string localized_name;
    uint32_t priority = 0;
    std::vector<OpenXrAction*> actions;
};

struct OpenXrSpace {
    OpenXrSession* session = nullptr;
    bool is_action_space = false;
    XrReferenceSpaceType ref_type = XR_REFERENCE_SPACE_TYPE_LOCAL;
    OpenXrAction* action = nullptr;
    XrPath subaction_path = XR_NULL_PATH;
    HvrPose pose_in_space = PoseIdentity();
};

struct OpenXrSwapchain {
    OpenXrSession* session = nullptr;
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t array_size = 1;
    uint32_t sample_count = 1;
    DXGI_FORMAT requested_format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
    XrSwapchainUsageFlags usage_flags = 0;

    std::vector<ID3D11Texture2D*> images;
    uint32_t next_acquire_index = 0;
    int32_t acquired_index = -1;
    int32_t last_released_index = -1;
};

struct ActionBindingEntry {
    XrAction action = XR_NULL_HANDLE;
    XrPath binding_path = XR_NULL_PATH;
};

struct OpenXrSession {
    OpenXrInstance* instance = nullptr;
    ID3D11Device* d3d11_device = nullptr;
    XrSessionState state = XR_SESSION_STATE_UNKNOWN;
    bool running = false;
    bool frame_begun = false;
    int64_t last_predicted_display_time = 0;

    std::unique_ptr<D3D11StereoCompositor> compositor;
    std::vector<OpenXrActionSet*> attached_action_sets;
    std::vector<OpenXrSpace*> spaces;
    std::vector<OpenXrSwapchain*> swapchains;
    HvrControllerState cached_controllers[2]{};
    HvrControllerState prev_controllers[2]{};
    bool has_synced_actions = false;
    int64_t last_sync_time_ns = 0;
    std::vector<uint8_t> passthrough_staging_buf;
    uint64_t passthrough_last_seq = 0;
};

struct OpenXrInstance {
    std::mutex mutex;
    HvrOpticsProfile optics{};
    HvrHidProtocolConfig hid_cfg{};
    HvrHeadsetTracker tracker;

    std::string app_name;
    bool d3d11_enabled = false;
    bool win32_qpc_enabled = false;
    bool depth_layer_enabled = false;

    std::unordered_map<std::string, XrPath> str_to_path;
    std::unordered_map<XrPath, std::string> path_to_str;
    uint64_t next_path_id = 1;

    std::deque<OpenXrEventItem> events;
    std::unordered_map<XrPath, std::vector<ActionBindingEntry>> suggested_bindings;
    XrPath active_profile_left = XR_NULL_PATH;
    XrPath active_profile_right = XR_NULL_PATH;

    OpenXrSession* active_session = nullptr;
    std::vector<OpenXrSession*> sessions;
    std::vector<OpenXrActionSet*> action_sets;

    XrPath InternPath(const std::string& s) {
        auto it = str_to_path.find(s);
        if (it != str_to_path.end()) return it->second;
        XrPath id = static_cast<XrPath>(next_path_id++);
        str_to_path[s] = id;
        path_to_str[id] = s;
        return id;
    }

    std::string LookupPath(XrPath p) const {
        auto it = path_to_str.find(p);
        return (it != path_to_str.end()) ? it->second : std::string{};
    }

    void PushSessionStateEvent(XrSession session, XrSessionState new_state) {
        OpenXrEventItem item{};
        auto* ev = reinterpret_cast<XrEventDataSessionStateChanged*>(&item.buffer);
        ev->type = XR_TYPE_EVENT_DATA_SESSION_STATE_CHANGED;
        ev->next = nullptr;
        ev->session = session;
        ev->state = new_state;
        ev->time = static_cast<XrTime>(GetMonotonicTimeNs());
        events.push_back(item);
    }

    void PushInteractionProfileChangedEvent(XrSession session) {
        OpenXrEventItem item{};
        auto* ev = reinterpret_cast<XrEventDataInteractionProfileChanged*>(&item.buffer);
        ev->type = XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED;
        ev->next = nullptr;
        ev->session = session;
        events.push_back(item);
    }
};

} // namespace hvr
