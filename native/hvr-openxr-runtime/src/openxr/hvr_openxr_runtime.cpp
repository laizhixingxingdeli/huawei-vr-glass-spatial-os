#include "hvr_openxr_state.h"
#include "../compositor/hvr_display_discovery.h"
#include "../core/hvr_logger.h"

#include <dxgi1_4.h>

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>

using namespace hvr;

namespace {

constexpr XrSystemId kHuaweiVrGlassSystemId = 1;
constexpr uint32_t kSwapchainImageCount = 3;

inline XrQuaternionf ToXrQuat(const HvrQuat& q) {
    return {q.x, q.y, q.z, q.w};
}

inline XrVector3f ToXrVec3(const HvrVec3& v) {
    return {v.x, v.y, v.z};
}

inline HvrPose FromXrPose(const XrPosef& p) {
    HvrPose out = PoseIdentity();
    out.orientation = QuatNormalize({p.orientation.x, p.orientation.y, p.orientation.z, p.orientation.w});
    out.position = {p.position.x, p.position.y, p.position.z};
    return out;
}

inline XrPosef ToXrPose(const HvrPose& p) {
    XrPosef out{};
    out.orientation = ToXrQuat(p.orientation);
    out.position = ToXrVec3(p.position);
    return out;
}

DXGI_FORMAT ToTypelessFormat(DXGI_FORMAT fmt) {
    switch (fmt) {
        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
            return DXGI_FORMAT_R8G8B8A8_TYPELESS;
        case DXGI_FORMAT_B8G8R8A8_UNORM:
        case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
            return DXGI_FORMAT_B8G8R8A8_TYPELESS;
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
            return DXGI_FORMAT_R16G16B16A16_TYPELESS;
        case DXGI_FORMAT_D24_UNORM_S8_UINT:
            return DXGI_FORMAT_R24G8_TYPELESS;
        case DXGI_FORMAT_D32_FLOAT:
            return DXGI_FORMAT_R32_TYPELESS;
        case DXGI_FORMAT_D32_FLOAT_S8X24_UINT:
            return DXGI_FORMAT_R32G8X24_TYPELESS;
        case DXGI_FORMAT_D16_UNORM:
            return DXGI_FORMAT_R16_TYPELESS;
        default:
            return fmt;
    }
}

bool IsDepthFormat(DXGI_FORMAT fmt) {
    switch (fmt) {
        case DXGI_FORMAT_D16_UNORM:
        case DXGI_FORMAT_D24_UNORM_S8_UINT:
        case DXGI_FORMAT_D32_FLOAT:
        case DXGI_FORMAT_D32_FLOAT_S8X24_UINT:
            return true;
        default:
            return false;
    }
}

struct ResolvedActionBinding {
    int hand = 1; // 0 = left, 1 = right
    XrPath binding_path = XR_NULL_PATH;
    std::string path_str;
};

int GetInteractionProfilePriority(const std::string& profile_str) {
    if (profile_str == "/interaction_profiles/oculus/touch_controller") return 100;
    if (profile_str == "/interaction_profiles/htc/vive_controller") return 80;
    if (profile_str == "/interaction_profiles/khr/simple_controller") return 60;
    return 40;
}

// Caller holds inst->mutex
XrPath SelectBestProfileForHandLocked(OpenXrInstance* inst, int hand) {
    if (!inst) return XR_NULL_PATH;
    const char* prefix = (hand == 0) ? "/user/hand/left" : "/user/hand/right";
    const size_t prefix_len = std::strlen(prefix);

    XrPath best_profile = XR_NULL_PATH;
    int best_prio = -1;
    for (const auto& kv : inst->suggested_bindings) {
        bool has_hand_binding = false;
        for (const auto& entry : kv.second) {
            std::string bstr = inst->LookupPath(entry.binding_path);
            if (bstr.compare(0, prefix_len, prefix) == 0) {
                has_hand_binding = true;
                break;
            }
        }
        if (!has_hand_binding) continue;
        int prio = GetInteractionProfilePriority(inst->LookupPath(kv.first));
        if (prio > best_prio) {
            best_prio = prio;
            best_profile = kv.first;
        }
    }
    return best_profile;
}

// Update active left/right interaction profiles based on live controller connection state
// and emit XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED whenever either hand changes.
void RefreshActiveInteractionProfiles(OpenXrSession* sess, bool left_connected, bool right_connected) {
    if (!sess || !sess->instance) return;
    auto* inst = sess->instance;
    std::lock_guard<std::mutex> lock(inst->mutex);
    if (sess->attached_action_sets.empty() && inst->suggested_bindings.empty()) {
        return;
    }

    XrPath new_left = left_connected ? SelectBestProfileForHandLocked(inst, 0) : XR_NULL_PATH;
    XrPath new_right = right_connected ? SelectBestProfileForHandLocked(inst, 1) : XR_NULL_PATH;

    if (new_left != inst->active_profile_left || new_right != inst->active_profile_right) {
        inst->active_profile_left = new_left;
        inst->active_profile_right = new_right;
        inst->PushInteractionProfileChangedEvent(reinterpret_cast<XrSession>(sess));
        HVR_LOG_INFO("OpenXR", "InteractionProfileChanged: L='%s' R='%s'",
                     new_left ? inst->LookupPath(new_left).c_str() : "(none)",
                     new_right ? inst->LookupPath(new_right).c_str() : "(none)");
    }
}

void CollectResolvedBindings(
    OpenXrInstance* inst,
    XrAction action,
    XrPath subaction_filter,
    std::vector<ResolvedActionBinding>& out) {
    out.clear();
    if (!inst || !action) return;

    std::lock_guard<std::mutex> lock(inst->mutex);
    std::string sub_str = (subaction_filter != XR_NULL_PATH) ? inst->LookupPath(subaction_filter) : std::string{};
    bool want_hand[2] = {true, true};
    if (!sub_str.empty()) {
        want_hand[0] = (sub_str.find("left") != std::string::npos);
        want_hand[1] = (sub_str.find("right") != std::string::npos);
    }

    for (int h = 0; h < 2; ++h) {
        if (!want_hand[h]) continue;
        XrPath prof = (h == 0) ? inst->active_profile_left : inst->active_profile_right;
        if (prof == XR_NULL_PATH) {
            prof = SelectBestProfileForHandLocked(inst, h);
        }
        if (prof == XR_NULL_PATH) continue;

        auto it = inst->suggested_bindings.find(prof);
        if (it == inst->suggested_bindings.end()) continue;

        const char* prefix = (h == 0) ? "/user/hand/left" : "/user/hand/right";
        const size_t prefix_len = std::strlen(prefix);
        for (const auto& entry : it->second) {
            if (entry.action != action) continue;
            std::string bstr = inst->LookupPath(entry.binding_path);
            if (bstr.compare(0, prefix_len, prefix) == 0) {
                out.push_back({h, entry.binding_path, std::move(bstr)});
            }
        }
    }
}

bool EvalBooleanBinding(const HvrControllerState& ctrl, const std::string& path_str) {
    if (!ctrl.connected) return false;
    if (path_str.find("/input/x/") != std::string::npos ||
        path_str.find("/input/a/") != std::string::npos) {
        return (ctrl.buttons_mask & HVR_BTN_PRIMARY) != 0;
    }
    if (path_str.find("/input/y/") != std::string::npos ||
        path_str.find("/input/b/") != std::string::npos) {
        return (ctrl.buttons_mask & HVR_BTN_SECONDARY) != 0;
    }
    if (path_str.find("/input/menu/") != std::string::npos ||
        path_str.find("/input/system/") != std::string::npos) {
        return (ctrl.buttons_mask & HVR_BTN_MENU) != 0;
    }
    if (path_str.find("/input/thumbstick/click") != std::string::npos ||
        path_str.find("/input/trackpad/click") != std::string::npos) {
        return (ctrl.buttons_mask & HVR_BTN_THUMB_CLICK) != 0;
    }
    if (path_str.find("/input/thumbstick/touch") != std::string::npos ||
        path_str.find("/input/trackpad/touch") != std::string::npos) {
        float m2 = ctrl.thumbstick_x * ctrl.thumbstick_x + ctrl.thumbstick_y * ctrl.thumbstick_y;
        return ((ctrl.buttons_mask & HVR_BTN_THUMB_CLICK) != 0) || (m2 > 0.04f);
    }
    if (path_str.find("/input/trigger/touch") != std::string::npos) {
        return (ctrl.trigger > 0.08f) || ((ctrl.buttons_mask & HVR_BTN_TRIG_CLICK) != 0);
    }
    if (path_str.find("/input/trigger/") != std::string::npos ||
        path_str.find("/input/select/") != std::string::npos) {
        return (ctrl.trigger > 0.55f) || ((ctrl.buttons_mask & HVR_BTN_TRIG_CLICK) != 0);
    }
    if (path_str.find("/input/squeeze/") != std::string::npos) {
        return (ctrl.grip > 0.55f) || ((ctrl.buttons_mask & HVR_BTN_GRIP_CLICK) != 0);
    }
    return false;
}

float EvalFloatBinding(const HvrControllerState& ctrl, const std::string& path_str) {
    if (!ctrl.connected) return 0.0f;
    if (path_str.find("/input/squeeze/") != std::string::npos) return ctrl.grip;
    if (path_str.find("/input/trigger/") != std::string::npos) return ctrl.trigger;
    if (path_str.find("/input/thumbstick/x") != std::string::npos ||
        path_str.find("/input/trackpad/x") != std::string::npos) return ctrl.thumbstick_x;
    if (path_str.find("/input/thumbstick/y") != std::string::npos ||
        path_str.find("/input/trackpad/y") != std::string::npos) return ctrl.thumbstick_y;
    return EvalBooleanBinding(ctrl, path_str) ? 1.0f : 0.0f;
}

XrVector2f EvalVector2fBinding(const HvrControllerState& ctrl, const std::string& path_str) {
    if (!ctrl.connected) return {0.0f, 0.0f};
    if (path_str.find("/input/thumbstick") != std::string::npos ||
        path_str.find("/input/trackpad") != std::string::npos) {
        return {ctrl.thumbstick_x, ctrl.thumbstick_y};
    }
    return {0.0f, 0.0f};
}

// Compute pose of a Space in Stage world coordinates (+Y=0 at floor, head at standing_eye_height)
HvrPose ComputeSpaceInStage(OpenXrSpace* space, int64_t time_ns, bool& out_valid) {
    out_valid = true;
    if (!space || !space->session || !space->session->instance) {
        out_valid = false;
        return PoseIdentity();
    }
    auto* inst = space->session->instance;
    const float eye_h = inst->optics.standing_eye_height_meters;

    HvrPose base = PoseIdentity();
    if (!space->is_action_space) {
        switch (space->ref_type) {
            case XR_REFERENCE_SPACE_TYPE_STAGE:
                base = PoseIdentity();
                break;
            case XR_REFERENCE_SPACE_TYPE_LOCAL:
                base = PoseIdentity();
                base.position = {0.0f, eye_h, 0.0f};
                break;
            case XR_REFERENCE_SPACE_TYPE_LOCAL_FLOOR_EXT:
                base = PoseIdentity();
                break;
            case XR_REFERENCE_SPACE_TYPE_VIEW:
                base = inst->tracker.GetHeadPose(time_ns);
                break;
            default:
                base = PoseIdentity();
                break;
        }
    } else {
        int hand = -1;
        bool is_aim_pose = false;
        std::vector<ResolvedActionBinding> bindings;
        CollectResolvedBindings(inst, reinterpret_cast<XrAction>(space->action), space->subaction_path, bindings);
        for (const auto& b : bindings) {
            HvrControllerState c = inst->tracker.GetControllerState(static_cast<uint8_t>(b.hand), time_ns);
            if (c.connected) {
                hand = b.hand;
                is_aim_pose = (b.path_str.find("/input/aim/pose") != std::string::npos);
                break;
            }
            if (hand < 0) {
                hand = b.hand;
                is_aim_pose = (b.path_str.find("/input/aim/pose") != std::string::npos);
            }
        }
        if (hand < 0) {
            std::string sub = inst->LookupPath(space->subaction_path);
            if (sub.find("left") != std::string::npos) hand = 0;
            else if (sub.find("right") != std::string::npos) hand = 1;
            else if (space->action && space->action->name.find("left") != std::string::npos) hand = 0;
            else hand = 1;
            if (space->action && space->action->name.find("aim") != std::string::npos) {
                is_aim_pose = true;
            }
        }

        HvrControllerState ctrl = inst->tracker.GetControllerState(static_cast<uint8_t>(hand), time_ns);
        if (!ctrl.connected) {
            out_valid = false;
            return PoseIdentity();
        }
        base = ctrl.pose;
        if (is_aim_pose) {
            HvrPose aim_offset = PoseIdentity();
            aim_offset.position = {0.0f, 0.015f, -0.055f};
            aim_offset.orientation = QuatFromEulerRad(0.0f, -15.0f * kDegToRad, 0.0f);
            base = PoseMultiply(base, aim_offset);
            base.linear_velocity = ctrl.pose.linear_velocity;
            base.angular_velocity = ctrl.pose.angular_velocity;
            base.valid_flags = ctrl.pose.valid_flags;
        }
    }

    HvrPose result = PoseMultiply(base, space->pose_in_space);
    result.linear_velocity = base.linear_velocity;
    result.angular_velocity = base.angular_velocity;
    result.valid_flags = base.valid_flags;
    return result;
}

// Supported extensions
const XrExtensionProperties kSupportedExtensions[] = {
    {XR_TYPE_EXTENSION_PROPERTIES, nullptr, XR_KHR_D3D11_ENABLE_EXTENSION_NAME, XR_KHR_D3D11_enable_SPEC_VERSION},
    {XR_TYPE_EXTENSION_PROPERTIES, nullptr, XR_KHR_WIN32_CONVERT_PERFORMANCE_COUNTER_TIME_EXTENSION_NAME, XR_KHR_win32_convert_performance_counter_time_SPEC_VERSION},
    {XR_TYPE_EXTENSION_PROPERTIES, nullptr, XR_KHR_COMPOSITION_LAYER_DEPTH_EXTENSION_NAME, XR_KHR_composition_layer_depth_SPEC_VERSION}
};

// =============================================================================
// OpenXR 1.0 API Implementations
// =============================================================================

XrResult XRAPI_CALL hvr_xrEnumerateApiLayerProperties(
    uint32_t propertyCapacityInput, uint32_t* propertyCountOutput, XrApiLayerProperties* /*properties*/) {
    if (!propertyCountOutput) return XR_ERROR_VALIDATION_FAILURE;
    *propertyCountOutput = 0;
    (void)propertyCapacityInput;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateInstanceExtensionProperties(
    const char* layerName, uint32_t propertyCapacityInput,
    uint32_t* propertyCountOutput, XrExtensionProperties* properties) {
    if (layerName && layerName[0] != '\0') return XR_ERROR_API_LAYER_NOT_PRESENT;
    if (!propertyCountOutput) return XR_ERROR_VALIDATION_FAILURE;

    constexpr uint32_t count = static_cast<uint32_t>(sizeof(kSupportedExtensions) / sizeof(kSupportedExtensions[0]));
    *propertyCountOutput = count;
    if (propertyCapacityInput == 0) return XR_SUCCESS;
    if (propertyCapacityInput < count) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!properties) return XR_ERROR_VALIDATION_FAILURE;

    for (uint32_t i = 0; i < count; ++i) {
        properties[i] = kSupportedExtensions[i];
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrCreateInstance(const XrInstanceCreateInfo* createInfo, XrInstance* instance) {
    if (!createInfo || !instance || createInfo->type != XR_TYPE_INSTANCE_CREATE_INFO) {
        return XR_ERROR_VALIDATION_FAILURE;
    }

    std::string log_path = Logger::GetEnvString("HVR_LOG_FILE");
    if (log_path.empty()) {
        log_path = Logger::GetModuleDirectory() + "\\hvr_openxr_runtime.log";
    }
    Logger::Init(log_path, false);

    auto* inst = new OpenXrInstance();
    inst->app_name = createInfo->applicationInfo.applicationName;

    // Validate requested extensions
    for (uint32_t i = 0; i < createInfo->enabledExtensionCount; ++i) {
        const char* ext = createInfo->enabledExtensionNames[i];
        if (!ext) continue;
        if (std::strcmp(ext, XR_KHR_D3D11_ENABLE_EXTENSION_NAME) == 0) {
            inst->d3d11_enabled = true;
        } else if (std::strcmp(ext, XR_KHR_WIN32_CONVERT_PERFORMANCE_COUNTER_TIME_EXTENSION_NAME) == 0) {
            inst->win32_qpc_enabled = true;
        } else if (std::strcmp(ext, XR_KHR_COMPOSITION_LAYER_DEPTH_EXTENSION_NAME) == 0) {
            inst->depth_layer_enabled = true;
        } else {
            HVR_LOG_ERROR("OpenXR", "Requested unsupported extension: %s", ext);
            delete inst;
            Logger::Shutdown();
            return XR_ERROR_EXTENSION_NOT_PRESENT;
        }
    }

    std::string optics_path = ResolveConfigFile("HVR_OPTICS_PROFILE", "hvr_optics_profile.json");
    LoadEffectiveOpticsProfile(optics_path, inst->optics);

    std::string hid_path = ResolveConfigFile("HVR_HID_PROTOCOL", "hvr_hid_protocol.json");
    LoadEffectiveHidProtocolConfig(hid_path, inst->hid_cfg);
    inst->hid_cfg.reclined_mode = inst->optics.reclined_mode;

    inst->tracker.Start(inst->hid_cfg, inst->optics.standing_eye_height_meters);

    // Pre-intern common paths
    inst->InternPath("/user/hand/left");
    inst->InternPath("/user/hand/right");
    inst->InternPath("/interaction_profiles/khr/simple_controller");
    inst->InternPath("/interaction_profiles/oculus/touch_controller");
    inst->InternPath("/interaction_profiles/htc/vive_controller");

    *instance = reinterpret_cast<XrInstance>(inst);
    HVR_LOG_INFO("OpenXR", "xrCreateInstance OK | App='%s' | Runtime='HvrGlass Direct OpenXR Runtime 1.0' | No SteamVR / No HwPCVRAssistant",
                 inst->app_name.c_str());
    return XR_SUCCESS;
}

void ReleaseSwapchainResources(OpenXrSwapchain* sc) {
    if (!sc) return;
    for (auto* t : sc->images) {
        if (t) {
            if (sc->session && sc->session->compositor) {
                sc->session->compositor->InvalidateTextureCache(t);
            }
            t->Release();
        }
    }
    sc->images.clear();
}

// Caller holds inst->mutex
void DestroyActionSetLocked(OpenXrInstance* inst, OpenXrActionSet* as) {
    if (!as) return;
    if (inst) {
        for (auto* sess : inst->sessions) {
            if (!sess) continue;
            auto& att = sess->attached_action_sets;
            att.erase(std::remove(att.begin(), att.end(), as), att.end());
            for (auto* sp : sess->spaces) {
                if (sp && sp->action && sp->action->action_set == as) {
                    sp->action = nullptr;
                }
            }
        }
        for (auto& kv : inst->suggested_bindings) {
            auto& vec = kv.second;
            vec.erase(
                std::remove_if(vec.begin(), vec.end(), [as](const ActionBindingEntry& e) {
                    auto* a = reinterpret_cast<OpenXrAction*>(e.action);
                    return a && a->action_set == as;
                }),
                vec.end());
        }
        auto& sets = inst->action_sets;
        sets.erase(std::remove(sets.begin(), sets.end(), as), sets.end());
    }
    for (auto* act : as->actions) {
        delete act;
    }
    as->actions.clear();
    delete as;
}

void DestroySessionInternal(OpenXrSession* sess) {
    if (!sess) return;
    auto* inst = sess->instance;
    std::vector<OpenXrSwapchain*> owned_swapchains;
    std::vector<OpenXrSpace*> owned_spaces;
    if (inst) {
        inst->tracker.StopCamera6DoF();
        std::lock_guard<std::mutex> lock(inst->mutex);
        if (inst->active_session == sess) inst->active_session = nullptr;
        auto& slist = inst->sessions;
        slist.erase(std::remove(slist.begin(), slist.end(), sess), slist.end());
        owned_swapchains.swap(sess->swapchains);
        owned_spaces.swap(sess->spaces);
    } else {
        owned_swapchains.swap(sess->swapchains);
        owned_spaces.swap(sess->spaces);
    }

    for (auto* sc : owned_swapchains) {
        ReleaseSwapchainResources(sc);
        delete sc;
    }
    for (auto* sp : owned_spaces) {
        delete sp;
    }

    if (sess->compositor) {
        HVR_LOG_INFO("OpenXR", "xrDestroySession (presentedFrames=%llu)",
                     static_cast<unsigned long long>(sess->compositor->PresentedFrameCount()));
        sess->compositor->Shutdown();
    }
    if (sess->d3d11_device) {
        sess->d3d11_device->Release();
        sess->d3d11_device = nullptr;
    }
    delete sess;
}

XrResult XRAPI_CALL hvr_xrDestroyInstance(XrInstance instance) {
    if (!instance) return XR_ERROR_HANDLE_INVALID;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);
    HVR_LOG_INFO("OpenXR", "xrDestroyInstance (HID pkts=%llu, UDP pkts=%llu)",
                 static_cast<unsigned long long>(inst->tracker.HidPacketCount()),
                 static_cast<unsigned long long>(inst->tracker.UdpPacketCount()));

    // Cascade-clean any surviving sessions (and their swapchains/spaces) and action sets
    std::vector<OpenXrSession*> remaining_sessions;
    {
        std::lock_guard<std::mutex> lock(inst->mutex);
        remaining_sessions = inst->sessions;
    }
    for (auto* sess : remaining_sessions) {
        DestroySessionInternal(sess);
    }
    {
        std::lock_guard<std::mutex> lock(inst->mutex);
        while (!inst->action_sets.empty()) {
            DestroyActionSetLocked(inst, inst->action_sets.back());
        }
    }

    inst->tracker.Stop();
    delete inst;
    Logger::Shutdown();
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetInstanceProperties(XrInstance instance, XrInstanceProperties* props) {
    if (!instance || !props) return XR_ERROR_VALIDATION_FAILURE;
    props->type = XR_TYPE_INSTANCE_PROPERTIES;
    props->next = nullptr;
    props->runtimeVersion = XR_MAKE_VERSION(1, 0, 0);
    snprintf(props->runtimeName, sizeof(props->runtimeName), "HvrGlass Direct OpenXR Runtime");
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrPollEvent(XrInstance instance, XrEventDataBuffer* eventData) {
    if (!instance || !eventData) return XR_ERROR_VALIDATION_FAILURE;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);
    std::lock_guard<std::mutex> lock(inst->mutex);
    if (inst->events.empty()) {
        return XR_EVENT_UNAVAILABLE;
    }
    *eventData = inst->events.front().buffer;
    inst->events.pop_front();
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrResultToString(XrInstance /*instance*/, XrResult value, char buffer[XR_MAX_RESULT_STRING_SIZE]) {
    if (!buffer) return XR_ERROR_VALIDATION_FAILURE;
    switch (value) {
        case XR_SUCCESS: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_SUCCESS"); break;
        case XR_EVENT_UNAVAILABLE: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_EVENT_UNAVAILABLE"); break;
        case XR_ERROR_VALIDATION_FAILURE: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_ERROR_VALIDATION_FAILURE"); break;
        case XR_ERROR_FUNCTION_UNSUPPORTED: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_ERROR_FUNCTION_UNSUPPORTED"); break;
        case XR_ERROR_HANDLE_INVALID: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_ERROR_HANDLE_INVALID"); break;
        case XR_ERROR_SYSTEM_INVALID: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_ERROR_SYSTEM_INVALID"); break;
        case XR_ERROR_SESSION_NOT_RUNNING: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_ERROR_SESSION_NOT_RUNNING"); break;
        default: snprintf(buffer, XR_MAX_RESULT_STRING_SIZE, "XR_RESULT_%d", static_cast<int>(value)); break;
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrStructureTypeToString(XrInstance /*instance*/, XrStructureType value, char buffer[XR_MAX_STRUCTURE_NAME_SIZE]) {
    if (!buffer) return XR_ERROR_VALIDATION_FAILURE;
    snprintf(buffer, XR_MAX_STRUCTURE_NAME_SIZE, "XR_TYPE_%d", static_cast<int>(value));
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrStringToPath(XrInstance instance, const char* pathString, XrPath* path) {
    if (!instance || !pathString || !path || pathString[0] != '/') return XR_ERROR_PATH_FORMAT_INVALID;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);
    std::lock_guard<std::mutex> lock(inst->mutex);
    *path = inst->InternPath(pathString);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrPathToString(
    XrInstance instance, XrPath path, uint32_t bufferCapacityInput,
    uint32_t* bufferCountOutput, char* buffer) {
    if (!instance || !bufferCountOutput) return XR_ERROR_VALIDATION_FAILURE;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);
    std::lock_guard<std::mutex> lock(inst->mutex);
    std::string s = inst->LookupPath(path);
    if (s.empty()) return XR_ERROR_PATH_INVALID;
    uint32_t needed = static_cast<uint32_t>(s.size() + 1);
    *bufferCountOutput = needed;
    if (bufferCapacityInput == 0) return XR_SUCCESS;
    if (bufferCapacityInput < needed) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!buffer) return XR_ERROR_VALIDATION_FAILURE;
    std::memcpy(buffer, s.c_str(), needed);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetSystem(XrInstance instance, const XrSystemGetInfo* getInfo, XrSystemId* systemId) {
    if (!instance || !getInfo || !systemId) return XR_ERROR_VALIDATION_FAILURE;
    if (getInfo->formFactor != XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY) {
        return XR_ERROR_FORM_FACTOR_UNSUPPORTED;
    }
    *systemId = kHuaweiVrGlassSystemId;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetSystemProperties(XrInstance instance, XrSystemId systemId, XrSystemProperties* props) {
    if (!instance || systemId != kHuaweiVrGlassSystemId || !props) return XR_ERROR_SYSTEM_INVALID;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);
    props->systemId = kHuaweiVrGlassSystemId;
    props->vendorId = inst->hid_cfg.usb_vid;
    snprintf(props->systemName, sizeof(props->systemName), "%s", inst->optics.device_name.c_str());
    props->graphicsProperties.maxSwapchainImageWidth = inst->optics.max_eye_width;
    props->graphicsProperties.maxSwapchainImageHeight = inst->optics.max_eye_height;
    props->graphicsProperties.maxLayerCount = 16;
    props->trackingProperties.orientationTracking = XR_TRUE;
    props->trackingProperties.positionTracking = XR_TRUE;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateViewConfigurations(
    XrInstance instance, XrSystemId systemId, uint32_t cap, uint32_t* countOut, XrViewConfigurationType* types) {
    if (!instance || systemId != kHuaweiVrGlassSystemId || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    *countOut = 1;
    if (cap == 0) return XR_SUCCESS;
    if (!types) return XR_ERROR_VALIDATION_FAILURE;
    types[0] = XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetViewConfigurationProperties(
    XrInstance instance, XrSystemId systemId, XrViewConfigurationType viewConfigType, XrViewConfigurationProperties* props) {
    if (!instance || systemId != kHuaweiVrGlassSystemId || !props) return XR_ERROR_VALIDATION_FAILURE;
    if (viewConfigType != XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO) return XR_ERROR_VIEW_CONFIGURATION_TYPE_UNSUPPORTED;
    props->viewConfigurationType = XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO;
    props->fovMutable = XR_FALSE;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateViewConfigurationViews(
    XrInstance instance, XrSystemId systemId, XrViewConfigurationType viewConfigType,
    uint32_t cap, uint32_t* countOut, XrViewConfigurationView* views) {
    if (!instance || systemId != kHuaweiVrGlassSystemId || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    if (viewConfigType != XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO) return XR_ERROR_VIEW_CONFIGURATION_TYPE_UNSUPPORTED;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);

    *countOut = 2;
    if (cap == 0) return XR_SUCCESS;
    if (cap < 2) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!views) return XR_ERROR_VALIDATION_FAILURE;

    for (int i = 0; i < 2; ++i) {
        views[i].type = XR_TYPE_VIEW_CONFIGURATION_VIEW;
        views[i].next = nullptr;
        views[i].recommendedImageRectWidth = inst->optics.recommended_eye_width;
        views[i].maxImageRectWidth = inst->optics.max_eye_width;
        views[i].recommendedImageRectHeight = inst->optics.recommended_eye_height;
        views[i].maxImageRectHeight = inst->optics.max_eye_height;
        // Standard PCVR OpenXR (SteamVR / Meta Link): keep swapchain 1x so Unity performs its own 4x hardware MSAA resolve cleanly
        views[i].recommendedSwapchainSampleCount = 1;
        views[i].maxSwapchainSampleCount = 1;
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateEnvironmentBlendModes(
    XrInstance instance, XrSystemId systemId, XrViewConfigurationType viewConfigType,
    uint32_t cap, uint32_t* countOut, XrEnvironmentBlendMode* modes) {
    if (!instance || systemId != kHuaweiVrGlassSystemId || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    if (viewConfigType != XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO) return XR_ERROR_VIEW_CONFIGURATION_TYPE_UNSUPPORTED;
    *countOut = 1;
    if (cap == 0) return XR_SUCCESS;
    if (!modes) return XR_ERROR_VALIDATION_FAILURE;
    modes[0] = XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetD3D11GraphicsRequirementsKHR(
    XrInstance instance, XrSystemId systemId, XrGraphicsRequirementsD3D11KHR* reqs) {
    if (!instance || systemId != kHuaweiVrGlassSystemId || !reqs) return XR_ERROR_VALIDATION_FAILURE;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);

    reqs->type = XR_TYPE_GRAPHICS_REQUIREMENTS_D3D11_KHR;
    reqs->next = nullptr;
    reqs->minFeatureLevel = D3D_FEATURE_LEVEL_11_0;
    reqs->adapterLuid = {0, 0};

    // Prefer the GPU adapter driving HWV0003 if attached; otherwise pick highest-VRAM hardware DXGI adapter (e.g. RTX 4070 SUPER)
    DiscoveredDisplay hmd{};
    if (DisplayDiscovery::FindHuaweiVrDisplay(
            hmd, inst->optics.edid_manufacturer, inst->optics.edid_product_code, inst->optics.edid_friendly_name) &&
        (hmd.adapter_luid_low != 0 || hmd.adapter_luid_high != 0)) {
        reqs->adapterLuid.LowPart = hmd.adapter_luid_low;
        reqs->adapterLuid.HighPart = hmd.adapter_luid_high;
        HVR_LOG_INFO("OpenXR", "D3D11 graphics requirement bound to HMD adapter LUID (%u:%d)",
                     reqs->adapterLuid.LowPart, reqs->adapterLuid.HighPart);
        return XR_SUCCESS;
    }

    IDXGIFactory1* factory = nullptr;
    if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))) && factory) {
        IDXGIAdapter1* adapter = nullptr;
        SIZE_T best_vram = 0;
        for (UINT idx = 0; factory->EnumAdapters1(idx, &adapter) != DXGI_ERROR_NOT_FOUND; ++idx) {
            DXGI_ADAPTER_DESC1 desc{};
            adapter->GetDesc1(&desc);
            if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0 && desc.DedicatedVideoMemory >= best_vram) {
                best_vram = desc.DedicatedVideoMemory;
                reqs->adapterLuid = desc.AdapterLuid;
            }
            adapter->Release();
        }
        factory->Release();
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrConvertWin32PerformanceCounterToTimeKHR(
    XrInstance instance, const LARGE_INTEGER* performanceCounter, XrTime* time) {
    if (!instance || !performanceCounter || !time) return XR_ERROR_VALIDATION_FAILURE;
    *time = static_cast<XrTime>(QpcTicksToNs(performanceCounter->QuadPart));
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrConvertTimeToWin32PerformanceCounterKHR(
    XrInstance instance, XrTime time, LARGE_INTEGER* performanceCounter) {
    if (!instance || !performanceCounter) return XR_ERROR_VALIDATION_FAILURE;
    performanceCounter->QuadPart = NsToQpcTicks(static_cast<int64_t>(time));
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrCreateSession(XrInstance instance, const XrSessionCreateInfo* createInfo, XrSession* session) {
    if (!instance || !createInfo || !session || createInfo->systemId != kHuaweiVrGlassSystemId) {
        return XR_ERROR_VALIDATION_FAILURE;
    }
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);

    ID3D11Device* d3d_dev = nullptr;
    const XrBaseInStructure* next = reinterpret_cast<const XrBaseInStructure*>(createInfo->next);
    while (next) {
        if (next->type == XR_TYPE_GRAPHICS_BINDING_D3D11_KHR) {
            const auto* binding = reinterpret_cast<const XrGraphicsBindingD3D11KHR*>(next);
            d3d_dev = binding->device;
            break;
        }
        next = next->next;
    }
    if (!d3d_dev) {
        HVR_LOG_ERROR("OpenXR", "xrCreateSession missing XrGraphicsBindingD3D11KHR");
        return XR_ERROR_GRAPHICS_DEVICE_INVALID;
    }

    auto* sess = new OpenXrSession();
    sess->instance = inst;
    sess->d3d11_device = d3d_dev;
    sess->d3d11_device->AddRef();
    sess->compositor = std::make_unique<D3D11StereoCompositor>();

    if (!sess->compositor->Initialize(d3d_dev, inst->optics)) {
        HVR_LOG_ERROR("OpenXR", "Failed to initialize D3D11StereoCompositor");
        sess->d3d11_device->Release();
        delete sess;
        return XR_ERROR_RUNTIME_FAILURE;
    }

    XrSession handle = reinterpret_cast<XrSession>(sess);
    {
        std::lock_guard<std::mutex> lock(inst->mutex);
        inst->active_session = sess;
        inst->sessions.push_back(sess);
        sess->state = XR_SESSION_STATE_READY;
        inst->PushSessionStateEvent(handle, XR_SESSION_STATE_IDLE);
        inst->PushSessionStateEvent(handle, XR_SESSION_STATE_READY);
    }

    // Start Par-CG012 stereo 6DoF camera ONLY when a real XR session is created (skip probe instances)
    inst->tracker.StartCamera6DoF();

    *session = handle;
    HVR_LOG_INFO("OpenXR", "xrCreateSession OK (output=%d, %ux%u)",
                 static_cast<int>(sess->compositor->OutputKind()),
                 sess->compositor->OutputWidth(), sess->compositor->OutputHeight());
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrDestroySession(XrSession session) {
    if (!session) return XR_ERROR_HANDLE_INVALID;
    DestroySessionInternal(reinterpret_cast<OpenXrSession*>(session));
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrBeginSession(XrSession session, const XrSessionBeginInfo* beginInfo) {
    if (!session || !beginInfo) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    {
        std::lock_guard<std::mutex> lock(inst->mutex);
        sess->running = true;
        sess->state = XR_SESSION_STATE_FOCUSED;
        inst->PushSessionStateEvent(session, XR_SESSION_STATE_SYNCHRONIZED);
        inst->PushSessionStateEvent(session, XR_SESSION_STATE_VISIBLE);
        inst->PushSessionStateEvent(session, XR_SESSION_STATE_FOCUSED);
    }
    int64_t now = GetMonotonicTimeNs();
    sess->cached_controllers[0] = inst->tracker.GetControllerState(0, now);
    sess->cached_controllers[1] = inst->tracker.GetControllerState(1, now);
    RefreshActiveInteractionProfiles(sess, sess->cached_controllers[0].connected != 0, sess->cached_controllers[1].connected != 0);
    HVR_LOG_INFO("OpenXR", "xrBeginSession OK -> FOCUSED");
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEndSession(XrSession session) {
    if (!session) return XR_ERROR_HANDLE_INVALID;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    std::lock_guard<std::mutex> lock(inst->mutex);
    bool was_stopping = (sess->state == XR_SESSION_STATE_STOPPING);
    sess->running = false;
    sess->state = was_stopping ? XR_SESSION_STATE_EXITING : XR_SESSION_STATE_IDLE;
    inst->PushSessionStateEvent(session, XR_SESSION_STATE_IDLE);
    if (was_stopping) {
        inst->PushSessionStateEvent(session, XR_SESSION_STATE_EXITING);
    }
    HVR_LOG_INFO("OpenXR", "xrEndSession OK (was_stopping=%d)", was_stopping ? 1 : 0);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrRequestExitSession(XrSession session) {
    if (!session) return XR_ERROR_HANDLE_INVALID;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    std::lock_guard<std::mutex> lock(inst->mutex);
    sess->state = XR_SESSION_STATE_STOPPING;
    inst->PushSessionStateEvent(session, XR_SESSION_STATE_VISIBLE);
    inst->PushSessionStateEvent(session, XR_SESSION_STATE_SYNCHRONIZED);
    inst->PushSessionStateEvent(session, XR_SESSION_STATE_STOPPING);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateReferenceSpaces(
    XrSession session, uint32_t cap, uint32_t* countOut, XrReferenceSpaceType* spaces) {
    if (!session || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    static const XrReferenceSpaceType kSpaces[] = {
        XR_REFERENCE_SPACE_TYPE_VIEW,
        XR_REFERENCE_SPACE_TYPE_LOCAL,
        XR_REFERENCE_SPACE_TYPE_STAGE
    };
    *countOut = 3;
    if (cap == 0) return XR_SUCCESS;
    if (cap < 3) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!spaces) return XR_ERROR_VALIDATION_FAILURE;
    for (int i = 0; i < 3; ++i) spaces[i] = kSpaces[i];
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrCreateReferenceSpace(
    XrSession session, const XrReferenceSpaceCreateInfo* createInfo, XrSpace* space) {
    if (!session || !createInfo || !space) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* sp = new OpenXrSpace();
    sp->session = sess;
    sp->is_action_space = false;
    sp->ref_type = createInfo->referenceSpaceType;
    sp->pose_in_space = FromXrPose(createInfo->poseInReferenceSpace);
    if (sess->instance) {
        std::lock_guard<std::mutex> lock(sess->instance->mutex);
        sess->spaces.push_back(sp);
    }
    *space = reinterpret_cast<XrSpace>(sp);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetReferenceSpaceBoundsRect(
    XrSession session, XrReferenceSpaceType referenceSpaceType, XrExtent2Df* bounds) {
    if (!session || !bounds) return XR_ERROR_VALIDATION_FAILURE;
    if (referenceSpaceType == XR_REFERENCE_SPACE_TYPE_STAGE) {
        bounds->width = 2.0f;
        bounds->height = 2.0f;
        return XR_SUCCESS;
    }
    bounds->width = 0.0f;
    bounds->height = 0.0f;
    return XR_SPACE_BOUNDS_UNAVAILABLE;
}

XrResult XRAPI_CALL hvr_xrDestroySpace(XrSpace space) {
    if (!space) return XR_ERROR_HANDLE_INVALID;
    auto* sp = reinterpret_cast<OpenXrSpace*>(space);
    if (sp->session && sp->session->instance) {
        std::lock_guard<std::mutex> lock(sp->session->instance->mutex);
        auto& vec = sp->session->spaces;
        vec.erase(std::remove(vec.begin(), vec.end(), sp), vec.end());
    }
    delete sp;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrLocateSpace(XrSpace space, XrSpace baseSpace, XrTime time, XrSpaceLocation* location) {
    if (!space || !baseSpace || !location) return XR_ERROR_VALIDATION_FAILURE;
    auto* sp = reinterpret_cast<OpenXrSpace*>(space);
    auto* base = reinterpret_cast<OpenXrSpace*>(baseSpace);

    bool sp_valid = false, base_valid = false;
    HvrPose sp_stage = ComputeSpaceInStage(sp, static_cast<int64_t>(time), sp_valid);
    HvrPose base_stage = ComputeSpaceInStage(base, static_cast<int64_t>(time), base_valid);

    if (!sp_valid || !base_valid) {
        location->locationFlags = 0;
        location->pose = ToXrPose(PoseIdentity());
        for (auto* next = reinterpret_cast<XrBaseOutStructure*>(location->next); next != nullptr; next = next->next) {
            if (next->type == XR_TYPE_SPACE_VELOCITY) {
                auto* vel = reinterpret_cast<XrSpaceVelocity*>(next);
                vel->velocityFlags = 0;
                vel->linearVelocity = {0.0f, 0.0f, 0.0f};
                vel->angularVelocity = {0.0f, 0.0f, 0.0f};
            }
        }
        return XR_SUCCESS;
    }

    HvrPose inv_base = PoseInverse(base_stage);
    HvrPose rel = PoseMultiply(inv_base, sp_stage);
    location->pose = ToXrPose(rel);
    location->locationFlags =
        XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
        XR_SPACE_LOCATION_POSITION_VALID_BIT |
        XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT |
        XR_SPACE_LOCATION_POSITION_TRACKED_BIT;

    for (auto* next = reinterpret_cast<XrBaseOutStructure*>(location->next); next != nullptr; next = next->next) {
        if (next->type == XR_TYPE_SPACE_VELOCITY) {
            auto* vel = reinterpret_cast<XrSpaceVelocity*>(next);
            vel->velocityFlags = 0;
            vel->linearVelocity = {0.0f, 0.0f, 0.0f};
            vel->angularVelocity = {0.0f, 0.0f, 0.0f};
            if ((sp_stage.valid_flags & HVR_POSE_LIN_VEL_VALID) != 0) {
                HvrVec3 lv = QuatRotateVec3(inv_base.orientation, sp_stage.linear_velocity);
                vel->linearVelocity = {lv.x, lv.y, lv.z};
                vel->velocityFlags |= XR_SPACE_VELOCITY_LINEAR_VALID_BIT;
            }
            if ((sp_stage.valid_flags & HVR_POSE_ANG_VEL_VALID) != 0) {
                HvrVec3 av_stage = QuatRotateVec3(sp_stage.orientation, sp_stage.angular_velocity);
                HvrVec3 av = QuatRotateVec3(inv_base.orientation, av_stage);
                vel->angularVelocity = {av.x, av.y, av.z};
                vel->velocityFlags |= XR_SPACE_VELOCITY_ANGULAR_VALID_BIT;
            }
        }
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrLocateViews(
    XrSession session, const XrViewLocateInfo* locateInfo, XrViewState* viewState,
    uint32_t viewCapacityInput, uint32_t* viewCountOutput, XrView* views) {
    if (!session || !locateInfo || !viewState || !viewCountOutput) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;

    *viewCountOutput = 2;
    viewState->viewStateFlags =
        XR_VIEW_STATE_ORIENTATION_VALID_BIT |
        XR_VIEW_STATE_POSITION_VALID_BIT |
        XR_VIEW_STATE_ORIENTATION_TRACKED_BIT |
        XR_VIEW_STATE_POSITION_TRACKED_BIT;

    if (viewCapacityInput == 0) return XR_SUCCESS;
    if (viewCapacityInput < 2) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!views) return XR_ERROR_VALIDATION_FAILURE;

    auto* base_space = reinterpret_cast<OpenXrSpace*>(locateInfo->space);
    bool base_valid = false;
    HvrPose base_stage = ComputeSpaceInStage(base_space, static_cast<int64_t>(locateInfo->displayTime), base_valid);
    HvrPose head_stage = inst->tracker.GetHeadPose(static_cast<int64_t>(locateInfo->displayTime));
    HvrPose head_in_base = PoseMultiply(PoseInverse(base_stage), head_stage);

    const float half_ipd = inst->optics.ipd_meters * 0.5f;
    const float fov_l = -inst->optics.fov_left_deg * kDegToRad;
    const float fov_r =  inst->optics.fov_right_deg * kDegToRad;
    const float fov_u =  inst->optics.fov_up_deg * kDegToRad;
    const float fov_d = -inst->optics.fov_down_deg * kDegToRad;

    for (int i = 0; i < 2; ++i) {
        HvrPose eye_local = PoseIdentity();
        eye_local.position.x = (i == 0) ? -half_ipd : half_ipd;
        HvrPose eye_pose = PoseMultiply(head_in_base, eye_local);

        views[i].type = XR_TYPE_VIEW;
        views[i].next = nullptr;
        views[i].pose = ToXrPose(eye_pose);
        views[i].fov.angleLeft = fov_l;
        views[i].fov.angleRight = fov_r;
        views[i].fov.angleUp = fov_u;
        views[i].fov.angleDown = fov_d;
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateSwapchainFormats(
    XrSession session, uint32_t cap, uint32_t* countOut, int64_t* formats) {
    if (!session || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    static const int64_t kFormats[] = {
        DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,
        DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT_B8G8R8A8_UNORM_SRGB,
        DXGI_FORMAT_B8G8R8A8_UNORM,
        DXGI_FORMAT_R16G16B16A16_FLOAT,
        DXGI_FORMAT_D24_UNORM_S8_UINT,
        DXGI_FORMAT_D32_FLOAT,
        DXGI_FORMAT_D32_FLOAT_S8X24_UINT,
        DXGI_FORMAT_D16_UNORM
    };
    constexpr uint32_t n = static_cast<uint32_t>(sizeof(kFormats) / sizeof(kFormats[0]));
    *countOut = n;
    if (cap == 0) return XR_SUCCESS;
    if (cap < n) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!formats) return XR_ERROR_VALIDATION_FAILURE;
    for (uint32_t i = 0; i < n; ++i) formats[i] = kFormats[i];
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrCreateSwapchain(
    XrSession session, const XrSwapchainCreateInfo* createInfo, XrSwapchain* swapchain) {
    if (!session || !createInfo || !swapchain) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);

    auto* sc = new OpenXrSwapchain();
    sc->session = sess;
    sc->width = createInfo->width;
    sc->height = createInfo->height;
    sc->array_size = std::max<uint32_t>(1u, createInfo->arraySize);
    sc->requested_format = static_cast<DXGI_FORMAT>(createInfo->format);
    const DXGI_FORMAT typeless_fmt = ToTypelessFormat(sc->requested_format);
    const DXGI_FORMAT check_fmt = IsDepthFormat(sc->requested_format)
        ? sc->requested_format
        : ((sc->requested_format == DXGI_FORMAT_UNKNOWN) ? DXGI_FORMAT_R8G8B8A8_UNORM : sc->requested_format);
    uint32_t req_samples = std::max<uint32_t>(1u, createInfo->sampleCount);
    uint32_t candidate_samples = (req_samples >= 8u) ? 8u : ((req_samples >= 4u) ? 4u : ((req_samples >= 2u) ? 2u : 1u));
    while (candidate_samples > 1u) {
        UINT qlevels = 0;
        if (SUCCEEDED(sess->d3d11_device->CheckMultisampleQualityLevels(check_fmt, candidate_samples, &qlevels)) && qlevels > 0) {
            break;
        }
        candidate_samples >>= 1u;
    }
    sc->sample_count = candidate_samples;
    sc->usage_flags = createInfo->usageFlags;

    const bool is_depth = IsDepthFormat(sc->requested_format) ||
                          ((createInfo->usageFlags & XR_SWAPCHAIN_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT) != 0);

    UINT bind_flags = D3D11_BIND_SHADER_RESOURCE;
    if (is_depth) {
        bind_flags |= D3D11_BIND_DEPTH_STENCIL;
    } else {
        bind_flags |= D3D11_BIND_RENDER_TARGET;
    }
    if (sc->sample_count == 1u && (createInfo->usageFlags & XR_SWAPCHAIN_USAGE_UNORDERED_ACCESS_BIT)) {
        bind_flags |= D3D11_BIND_UNORDERED_ACCESS;
    }

    D3D11_TEXTURE2D_DESC td{};
    td.Width = sc->width;
    td.Height = sc->height;
    td.MipLevels = (sc->sample_count > 1u) ? 1u : std::max<uint32_t>(1u, createInfo->mipCount);
    td.ArraySize = sc->array_size;
    td.Format = typeless_fmt;
    td.SampleDesc.Count = sc->sample_count;
    td.SampleDesc.Quality = 0;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = bind_flags;

    uint32_t img_count = (createInfo->createFlags & XR_SWAPCHAIN_CREATE_STATIC_IMAGE_BIT) ? 1u : kSwapchainImageCount;
    sc->images.reserve(img_count);
    for (uint32_t i = 0; i < img_count; ++i) {
        ID3D11Texture2D* tex = nullptr;
        HRESULT hr = sess->d3d11_device->CreateTexture2D(&td, nullptr, &tex);
        if (FAILED(hr) || !tex) {
            HVR_LOG_ERROR("OpenXR", "CreateTexture2D failed (%ux%u arr=%u fmt=%d hr=0x%08X)",
                          sc->width, sc->height, sc->array_size, static_cast<int>(sc->requested_format), hr);
            for (auto* t : sc->images) t->Release();
            delete sc;
            return XR_ERROR_RUNTIME_FAILURE;
        }
        sc->images.push_back(tex);
    }

    if (sess->instance) {
        std::lock_guard<std::mutex> lock(sess->instance->mutex);
        sess->swapchains.push_back(sc);
    }
    *swapchain = reinterpret_cast<XrSwapchain>(sc);
    HVR_LOG_INFO("OpenXR", "xrCreateSwapchain OK (%ux%u, array=%u, fmt=%d, images=%u)",
                 sc->width, sc->height, sc->array_size, static_cast<int>(sc->requested_format), img_count);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrDestroySwapchain(XrSwapchain swapchain) {
    if (!swapchain) return XR_ERROR_HANDLE_INVALID;
    auto* sc = reinterpret_cast<OpenXrSwapchain*>(swapchain);
    if (sc->session && sc->session->instance) {
        std::lock_guard<std::mutex> lock(sc->session->instance->mutex);
        auto& vec = sc->session->swapchains;
        vec.erase(std::remove(vec.begin(), vec.end(), sc), vec.end());
    }
    ReleaseSwapchainResources(sc);
    delete sc;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateSwapchainImages(
    XrSwapchain swapchain, uint32_t cap, uint32_t* countOut, XrSwapchainImageBaseHeader* images) {
    if (!swapchain || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    auto* sc = reinterpret_cast<OpenXrSwapchain*>(swapchain);
    uint32_t n = static_cast<uint32_t>(sc->images.size());
    *countOut = n;
    if (cap == 0) return XR_SUCCESS;
    if (cap < n) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!images) return XR_ERROR_VALIDATION_FAILURE;

    auto* d3d_imgs = reinterpret_cast<XrSwapchainImageD3D11KHR*>(images);
    for (uint32_t i = 0; i < n; ++i) {
        d3d_imgs[i].type = XR_TYPE_SWAPCHAIN_IMAGE_D3D11_KHR;
        d3d_imgs[i].next = nullptr;
        d3d_imgs[i].texture = sc->images[i];
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrAcquireSwapchainImage(
    XrSwapchain swapchain, const XrSwapchainImageAcquireInfo* /*acquireInfo*/, uint32_t* index) {
    if (!swapchain || !index) return XR_ERROR_VALIDATION_FAILURE;
    auto* sc = reinterpret_cast<OpenXrSwapchain*>(swapchain);
    if (sc->images.empty()) return XR_ERROR_RUNTIME_FAILURE;
    uint32_t idx = sc->next_acquire_index % static_cast<uint32_t>(sc->images.size());
    sc->next_acquire_index = (idx + 1) % static_cast<uint32_t>(sc->images.size());
    sc->acquired_index = static_cast<int32_t>(idx);
    *index = idx;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrWaitSwapchainImage(XrSwapchain swapchain, const XrSwapchainImageWaitInfo* /*waitInfo*/) {
    if (!swapchain) return XR_ERROR_HANDLE_INVALID;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrReleaseSwapchainImage(XrSwapchain swapchain, const XrSwapchainImageReleaseInfo* /*releaseInfo*/) {
    if (!swapchain) return XR_ERROR_HANDLE_INVALID;
    auto* sc = reinterpret_cast<OpenXrSwapchain*>(swapchain);
    if (sc->acquired_index >= 0) {
        sc->last_released_index = sc->acquired_index;
        sc->acquired_index = -1;
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrWaitFrame(XrSession session, const XrFrameWaitInfo* /*waitInfo*/, XrFrameState* frameState) {
    if (!session || !frameState) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    int64_t period_ns = 11111111LL;

    // Missed-VSync Async Timewarp catch-up: if Unity hitched (>1.65 frame periods since last present),
    // immediately reproject the last GPU snapshot with fresh 1kHz IMU rotation before waiting!
    if (sess->compositor && sess->running) {
        int64_t now_ns = GetMonotonicTimeNs();
        if (sess->compositor->ShouldReprojectMissedFrame(now_ns, period_ns)) {
            HvrPose late_head = sess->instance->tracker.GetHeadPose(now_ns + 4500000LL);
            sess->compositor->ReprojectLastFrame(late_head.orientation);
        }
    }

    int64_t disp_time = sess->compositor
        ? sess->compositor->WaitNextFrame(period_ns)
        : (GetMonotonicTimeNs() + period_ns);

    sess->last_predicted_display_time = disp_time;
    frameState->type = XR_TYPE_FRAME_STATE;
    frameState->next = nullptr;
    frameState->predictedDisplayTime = static_cast<XrTime>(disp_time);
    frameState->predictedDisplayPeriod = static_cast<XrDuration>(period_ns);
    frameState->shouldRender = sess->running ? XR_TRUE : XR_FALSE;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrBeginFrame(XrSession session, const XrFrameBeginInfo* /*beginInfo*/) {
    if (!session) return XR_ERROR_HANDLE_INVALID;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    sess->frame_begun = true;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEndFrame(XrSession session, const XrFrameEndInfo* endInfo) {
    if (!session || !endInfo) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    sess->frame_begun = false;

    CompositorEyeSubmit eyes[2]{};
    for (uint32_t l = 0; l < endInfo->layerCount; ++l) {
        const XrCompositionLayerBaseHeader* layer = endInfo->layers[l];
        if (!layer || layer->type != XR_TYPE_COMPOSITION_LAYER_PROJECTION) continue;

        const auto* proj = reinterpret_cast<const XrCompositionLayerProjection*>(layer);
        auto* layer_space = reinterpret_cast<OpenXrSpace*>(proj->space);
        bool space_valid = false;
        HvrPose space_in_stage = ComputeSpaceInStage(layer_space, static_cast<int64_t>(endInfo->displayTime), space_valid);

        uint32_t nviews = std::min<uint32_t>(proj->viewCount, 2u);
        for (uint32_t v = 0; v < nviews; ++v) {
            const auto& view = proj->views[v];
            auto* sc = reinterpret_cast<OpenXrSwapchain*>(view.subImage.swapchain);
            if (!sc || sc->images.empty()) continue;
            int32_t img_idx = (sc->last_released_index >= 0) ? sc->last_released_index : 0;
            eyes[v].texture = sc->images[static_cast<size_t>(img_idx)];
            eyes[v].array_index = view.subImage.imageArrayIndex;
            eyes[v].tex_width = sc->width;
            eyes[v].tex_height = sc->height;
            eyes[v].array_size = sc->array_size;
            eyes[v].rect_x = view.subImage.imageRect.offset.x;
            eyes[v].rect_y = view.subImage.imageRect.offset.y;
            eyes[v].rect_w = view.subImage.imageRect.extent.width;
            eyes[v].rect_h = view.subImage.imageRect.extent.height;
            eyes[v].valid = true;

            HvrQuat view_q{view.pose.orientation.x, view.pose.orientation.y, view.pose.orientation.z, view.pose.orientation.w};
            float qlen2 = view_q.x * view_q.x + view_q.y * view_q.y + view_q.z * view_q.z + view_q.w * view_q.w;
            if (qlen2 > 0.25f) {
                HvrQuat norm_q = QuatNormalize(view_q);
                eyes[v].render_orientation = space_valid ? QuatNormalize(QuatMultiply(space_in_stage.orientation, norm_q)) : norm_q;
                eyes[v].has_render_orientation = true;
            }
        }
        break; // Primary projection layer submitted
    }

    if (sess->compositor) {
        int pt_mode = sess->compositor->ActivePassthroughMode();
        if (pt_mode > 0) {
            if (!sess->instance->tracker.IsUvcRunning()) {
                sess->instance->tracker.StartCamera6DoF(true);
            }
            float hp = 0.0f, hr = 0.0f, mp = 0.0f;
            sess->instance->tracker.GetHeadHorizonPitchRollRad(hp, hr, mp);
            sess->compositor->SetHeadHorizonPose(hp, hr, mp);

            if (sess->passthrough_staging_buf.size() != 1280 * 480) {
                sess->passthrough_staging_buf.resize(1280 * 480, 0);
            }
            PassthroughFrameInfo pt_info{};
            if (sess->instance->tracker.CopyLatestPassthroughFrame(
                    sess->passthrough_last_seq, sess->passthrough_staging_buf.data(), pt_info)) {
                sess->passthrough_last_seq = pt_info.sequence;
                sess->compositor->UpdatePassthroughFrame(
                    sess->passthrough_staging_buf.data(), pt_info.sequence, pt_info.auto_black, pt_info.auto_gain);
            }
        }

        // Late-Latching: sample freshest 1kHz IMU orientation predicted to mid-scanout (+4.5ms) right before GPU draw!
        int64_t scanout_pred_ns = GetMonotonicTimeNs() + 4500000LL;
        HvrPose late_head = sess->instance->tracker.GetHeadPose(scanout_pred_ns);

        if (eyes[0].valid || eyes[1].valid) {
            sess->compositor->SubmitAndPresent(eyes[0], eyes[1], &late_head.orientation);
        } else {
            // Empty layer during scene transition/load: reproject last frame smoothly with 3DoF ATW instead of flashing black!
            sess->compositor->ReprojectLastFrame(late_head.orientation);
        }
        if (sess->compositor->ConsumeOpticsReloaded()) {
            HvrOpticsProfile active_opt = sess->compositor->ActiveOptics();
            sess->instance->optics.ipd_meters = active_opt.ipd_meters;
            sess->instance->optics.fov_left_deg = active_opt.fov_left_deg;
            sess->instance->optics.fov_right_deg = active_opt.fov_right_deg;
            sess->instance->optics.fov_up_deg = active_opt.fov_up_deg;
            sess->instance->optics.fov_down_deg = active_opt.fov_down_deg;
            sess->instance->optics.standing_eye_height_meters = active_opt.standing_eye_height_meters;
            sess->instance->optics.left_diopter_deg = active_opt.left_diopter_deg;
            sess->instance->optics.right_diopter_deg = active_opt.right_diopter_deg;
            sess->instance->optics.auto_diopter_balance = active_opt.auto_diopter_balance;
            sess->instance->optics.left_eye_scale_trim = active_opt.left_eye_scale_trim;
            sess->instance->optics.right_eye_scale_trim = active_opt.right_eye_scale_trim;
            sess->instance->optics.reclined_mode = active_opt.reclined_mode;
            sess->instance->tracker.SetReclinedMode(active_opt.reclined_mode);
        }
        uint64_t fc = sess->compositor->PresentedFrameCount();
        if (fc == 1 || (fc % 18) == 0) {
            HvrOpticsProfile snap_opt = sess->compositor->ActiveOptics();
            AtwStats atw = sess->compositor->GetAtwStats();
            sess->instance->tracker.WriteTelemetrySnapshot(
                fc, sess->compositor->MeasuredCompositorFps(),
                static_cast<int>(sess->compositor->OutputKind()),
                sess->compositor->ActivePassthroughMode(),
                &snap_opt,
                atw.enabled,
                atw.late_latched_frames,
                atw.reprojected_missed_frames,
                atw.avg_delta_deg);
        }
    }
    return XR_SUCCESS;
}

// =============================================================================
// Actions & Interaction Profiles (Controllers + 3DoF/6DoF Input)
// =============================================================================

XrResult XRAPI_CALL hvr_xrCreateActionSet(
    XrInstance instance, const XrActionSetCreateInfo* createInfo, XrActionSet* actionSet) {
    if (!instance || !createInfo || !actionSet) return XR_ERROR_VALIDATION_FAILURE;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);
    auto* as = new OpenXrActionSet();
    as->instance = inst;
    as->name = createInfo->actionSetName;
    as->localized_name = createInfo->localizedActionSetName;
    as->priority = createInfo->priority;
    {
        std::lock_guard<std::mutex> lock(inst->mutex);
        inst->action_sets.push_back(as);
    }
    *actionSet = reinterpret_cast<XrActionSet>(as);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrDestroyActionSet(XrActionSet actionSet) {
    if (!actionSet) return XR_ERROR_HANDLE_INVALID;
    auto* as = reinterpret_cast<OpenXrActionSet*>(actionSet);
    if (as->instance) {
        std::lock_guard<std::mutex> lock(as->instance->mutex);
        DestroyActionSetLocked(as->instance, as);
    } else {
        DestroyActionSetLocked(nullptr, as);
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrCreateAction(
    XrActionSet actionSet, const XrActionCreateInfo* createInfo, XrAction* action) {
    if (!actionSet || !createInfo || !action) return XR_ERROR_VALIDATION_FAILURE;
    auto* as = reinterpret_cast<OpenXrActionSet*>(actionSet);
    auto* act = new OpenXrAction();
    act->action_set = as;
    act->type = createInfo->actionType;
    act->name = createInfo->actionName;
    act->localized_name = createInfo->localizedActionName;
    for (uint32_t i = 0; i < createInfo->countSubactionPaths; ++i) {
        act->subaction_paths.push_back(createInfo->subactionPaths[i]);
    }
    if (as->instance) {
        std::lock_guard<std::mutex> lock(as->instance->mutex);
        as->actions.push_back(act);
    } else {
        as->actions.push_back(act);
    }
    *action = reinterpret_cast<XrAction>(act);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrDestroyAction(XrAction action) {
    if (!action) return XR_ERROR_HANDLE_INVALID;
    auto* act = reinterpret_cast<OpenXrAction*>(action);
    OpenXrInstance* inst = act->action_set ? act->action_set->instance : nullptr;
    if (inst) {
        std::lock_guard<std::mutex> lock(inst->mutex);
        auto& vec = act->action_set->actions;
        vec.erase(std::remove(vec.begin(), vec.end(), act), vec.end());
        for (auto* sess : inst->sessions) {
            if (!sess) continue;
            for (auto* sp : sess->spaces) {
                if (sp && sp->action == act) sp->action = nullptr;
            }
        }
    } else if (act->action_set) {
        auto& vec = act->action_set->actions;
        vec.erase(std::remove(vec.begin(), vec.end(), act), vec.end());
    }
    delete act;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrSuggestInteractionProfileBindings(
    XrInstance instance, const XrInteractionProfileSuggestedBinding* suggestedBindings) {
    if (!instance || !suggestedBindings) return XR_ERROR_VALIDATION_FAILURE;
    auto* inst = reinterpret_cast<OpenXrInstance*>(instance);
    std::lock_guard<std::mutex> lock(inst->mutex);

    auto& vec = inst->suggested_bindings[suggestedBindings->interactionProfile];
    vec.clear();
    for (uint32_t i = 0; i < suggestedBindings->countSuggestedBindings; ++i) {
        vec.push_back({
            suggestedBindings->suggestedBindings[i].action,
            suggestedBindings->suggestedBindings[i].binding
        });
    }
    HVR_LOG_INFO("OpenXR", "xrSuggestInteractionProfileBindings '%s' (%u bindings)",
                 inst->LookupPath(suggestedBindings->interactionProfile).c_str(),
                 suggestedBindings->countSuggestedBindings);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrAttachSessionActionSets(
    XrSession session, const XrSessionActionSetsAttachInfo* attachInfo) {
    if (!session || !attachInfo) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    {
        std::lock_guard<std::mutex> lock(inst->mutex);
        sess->attached_action_sets.clear();
        for (uint32_t i = 0; i < attachInfo->countActionSets; ++i) {
            sess->attached_action_sets.push_back(reinterpret_cast<OpenXrActionSet*>(attachInfo->actionSets[i]));
        }
    }
    int64_t now = GetMonotonicTimeNs();
    sess->cached_controllers[0] = inst->tracker.GetControllerState(0, now);
    sess->cached_controllers[1] = inst->tracker.GetControllerState(1, now);
    RefreshActiveInteractionProfiles(sess, sess->cached_controllers[0].connected != 0, sess->cached_controllers[1].connected != 0);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetCurrentInteractionProfile(
    XrSession session, XrPath topLevelUserPath, XrInteractionProfileState* state) {
    if (!session || !state) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    std::lock_guard<std::mutex> lock(inst->mutex);
    std::string p = inst->LookupPath(topLevelUserPath);
    state->type = XR_TYPE_INTERACTION_PROFILE_STATE;
    state->next = nullptr;
    if (p.find("left") != std::string::npos) {
        state->interactionProfile = inst->active_profile_left;
    } else if (p.find("right") != std::string::npos) {
        state->interactionProfile = inst->active_profile_right;
    } else {
        state->interactionProfile = XR_NULL_PATH;
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrCreateActionSpace(
    XrSession session, const XrActionSpaceCreateInfo* createInfo, XrSpace* space) {
    if (!session || !createInfo || !space) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* sp = new OpenXrSpace();
    sp->session = sess;
    sp->is_action_space = true;
    sp->action = reinterpret_cast<OpenXrAction*>(createInfo->action);
    sp->subaction_path = createInfo->subactionPath;
    sp->pose_in_space = FromXrPose(createInfo->poseInActionSpace);
    if (sess->instance) {
        std::lock_guard<std::mutex> lock(sess->instance->mutex);
        sess->spaces.push_back(sp);
    }
    *space = reinterpret_cast<XrSpace>(sp);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrSyncActions(XrSession session, const XrActionsSyncInfo* /*syncInfo*/) {
    if (!session) return XR_ERROR_HANDLE_INVALID;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    int64_t now = GetMonotonicTimeNs();
    sess->prev_controllers[0] = sess->cached_controllers[0];
    sess->prev_controllers[1] = sess->cached_controllers[1];
    sess->cached_controllers[0] = sess->instance->tracker.GetControllerState(0, now);
    sess->cached_controllers[1] = sess->instance->tracker.GetControllerState(1, now);
    sess->last_sync_time_ns = now;
    sess->has_synced_actions = true;
    RefreshActiveInteractionProfiles(sess, sess->cached_controllers[0].connected != 0, sess->cached_controllers[1].connected != 0);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetActionStateBoolean(
    XrSession session, const XrActionStateGetInfo* getInfo, XrActionStateBoolean* state) {
    if (!session || !getInfo || !state) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    auto* act = reinterpret_cast<OpenXrAction*>(getInfo->action);

    state->type = XR_TYPE_ACTION_STATE_BOOLEAN;
    state->next = nullptr;
    state->isActive = XR_FALSE;
    state->changedSinceLastSync = XR_FALSE;
    state->lastChangeTime = 0;
    state->currentState = XR_FALSE;

    std::vector<ResolvedActionBinding> bindings;
    CollectResolvedBindings(inst, getInfo->action, getInfo->subactionPath, bindings);

    bool any_active = false;
    bool cur_val = false;
    bool prev_val = false;
    for (const auto& b : bindings) {
        const auto& cur_ctrl = sess->cached_controllers[b.hand];
        const auto& prev_ctrl = sess->prev_controllers[b.hand];
        if (cur_ctrl.connected) {
            any_active = true;
            cur_val = cur_val || EvalBooleanBinding(cur_ctrl, b.path_str);
        }
        if (sess->has_synced_actions && prev_ctrl.connected) {
            prev_val = prev_val || EvalBooleanBinding(prev_ctrl, b.path_str);
        }
    }

    // Name-based fallback if app did not suggest bindings for this action
    if (bindings.empty() && act) {
        int hand = (inst->LookupPath(getInfo->subactionPath).find("left") != std::string::npos) ? 0 : 1;
        const auto& ctrl = sess->cached_controllers[hand];
        if (ctrl.connected) {
            any_active = true;
            if (act->name.find("trigger") != std::string::npos || act->name.find("select") != std::string::npos) {
                cur_val = (ctrl.trigger > 0.55f || (ctrl.buttons_mask & HVR_BTN_TRIG_CLICK));
            } else if (act->name.find("grip") != std::string::npos || act->name.find("squeeze") != std::string::npos) {
                cur_val = (ctrl.grip > 0.55f || (ctrl.buttons_mask & HVR_BTN_GRIP_CLICK));
            } else if (act->name.find("menu") != std::string::npos || act->name.find("system") != std::string::npos) {
                cur_val = (ctrl.buttons_mask & HVR_BTN_MENU) != 0;
            } else if (act->name.find("primary") != std::string::npos) {
                cur_val = (ctrl.buttons_mask & HVR_BTN_PRIMARY) != 0;
            } else if (act->name.find("secondary") != std::string::npos) {
                cur_val = (ctrl.buttons_mask & HVR_BTN_SECONDARY) != 0;
            } else if (act->name.find("thumb") != std::string::npos || act->name.find("stick") != std::string::npos) {
                cur_val = (ctrl.buttons_mask & HVR_BTN_THUMB_CLICK) != 0;
            }
        }
    }

    state->isActive = any_active ? XR_TRUE : XR_FALSE;
    state->currentState = cur_val ? XR_TRUE : XR_FALSE;
    if (any_active && sess->has_synced_actions && cur_val != prev_val) {
        state->changedSinceLastSync = XR_TRUE;
        state->lastChangeTime = static_cast<XrTime>(sess->last_sync_time_ns);
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetActionStateFloat(
    XrSession session, const XrActionStateGetInfo* getInfo, XrActionStateFloat* state) {
    if (!session || !getInfo || !state) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    auto* act = reinterpret_cast<OpenXrAction*>(getInfo->action);

    state->type = XR_TYPE_ACTION_STATE_FLOAT;
    state->next = nullptr;
    state->isActive = XR_FALSE;
    state->changedSinceLastSync = XR_FALSE;
    state->lastChangeTime = 0;
    state->currentState = 0.0f;

    std::vector<ResolvedActionBinding> bindings;
    CollectResolvedBindings(inst, getInfo->action, getInfo->subactionPath, bindings);

    bool any_active = false;
    float cur_val = 0.0f;
    float prev_val = 0.0f;
    for (const auto& b : bindings) {
        const auto& cur_ctrl = sess->cached_controllers[b.hand];
        const auto& prev_ctrl = sess->prev_controllers[b.hand];
        if (cur_ctrl.connected) {
            any_active = true;
            float v = EvalFloatBinding(cur_ctrl, b.path_str);
            if (std::fabs(v) >= std::fabs(cur_val)) cur_val = v;
        }
        if (sess->has_synced_actions && prev_ctrl.connected) {
            float pv = EvalFloatBinding(prev_ctrl, b.path_str);
            if (std::fabs(pv) >= std::fabs(prev_val)) prev_val = pv;
        }
    }

    if (bindings.empty() && act) {
        int hand = (inst->LookupPath(getInfo->subactionPath).find("left") != std::string::npos) ? 0 : 1;
        const auto& ctrl = sess->cached_controllers[hand];
        if (ctrl.connected) {
            any_active = true;
            cur_val = (act->name.find("grip") != std::string::npos || act->name.find("squeeze") != std::string::npos)
                ? ctrl.grip
                : ctrl.trigger;
        }
    }

    state->isActive = any_active ? XR_TRUE : XR_FALSE;
    state->currentState = cur_val;
    if (any_active && sess->has_synced_actions && std::fabs(cur_val - prev_val) > 1e-4f) {
        state->changedSinceLastSync = XR_TRUE;
        state->lastChangeTime = static_cast<XrTime>(sess->last_sync_time_ns);
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetActionStateVector2f(
    XrSession session, const XrActionStateGetInfo* getInfo, XrActionStateVector2f* state) {
    if (!session || !getInfo || !state) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;

    state->type = XR_TYPE_ACTION_STATE_VECTOR2F;
    state->next = nullptr;
    state->isActive = XR_FALSE;
    state->changedSinceLastSync = XR_FALSE;
    state->lastChangeTime = 0;
    state->currentState = {0.0f, 0.0f};

    std::vector<ResolvedActionBinding> bindings;
    CollectResolvedBindings(inst, getInfo->action, getInfo->subactionPath, bindings);

    bool any_active = false;
    XrVector2f cur_val{0.0f, 0.0f};
    XrVector2f prev_val{0.0f, 0.0f};
    float best_m2 = -1.0f;
    float best_pm2 = -1.0f;
    for (const auto& b : bindings) {
        const auto& cur_ctrl = sess->cached_controllers[b.hand];
        const auto& prev_ctrl = sess->prev_controllers[b.hand];
        if (cur_ctrl.connected) {
            any_active = true;
            XrVector2f v = EvalVector2fBinding(cur_ctrl, b.path_str);
            float m2 = v.x * v.x + v.y * v.y;
            if (m2 > best_m2) { best_m2 = m2; cur_val = v; }
        }
        if (sess->has_synced_actions && prev_ctrl.connected) {
            XrVector2f pv = EvalVector2fBinding(prev_ctrl, b.path_str);
            float pm2 = pv.x * pv.x + pv.y * pv.y;
            if (pm2 > best_pm2) { best_pm2 = pm2; prev_val = pv; }
        }
    }

    if (bindings.empty()) {
        int hand = (inst->LookupPath(getInfo->subactionPath).find("left") != std::string::npos) ? 0 : 1;
        const auto& ctrl = sess->cached_controllers[hand];
        if (ctrl.connected) {
            any_active = true;
            cur_val = {ctrl.thumbstick_x, ctrl.thumbstick_y};
        }
    }

    state->isActive = any_active ? XR_TRUE : XR_FALSE;
    state->currentState = cur_val;
    if (any_active && sess->has_synced_actions &&
        (std::fabs(cur_val.x - prev_val.x) > 1e-4f || std::fabs(cur_val.y - prev_val.y) > 1e-4f)) {
        state->changedSinceLastSync = XR_TRUE;
        state->lastChangeTime = static_cast<XrTime>(sess->last_sync_time_ns);
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetActionStatePose(
    XrSession session, const XrActionStateGetInfo* getInfo, XrActionStatePose* state) {
    if (!session || !getInfo || !state) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    state->type = XR_TYPE_ACTION_STATE_POSE;
    state->next = nullptr;
    state->isActive = XR_FALSE;

    std::vector<ResolvedActionBinding> bindings;
    CollectResolvedBindings(inst, getInfo->action, getInfo->subactionPath, bindings);
    for (const auto& b : bindings) {
        if (sess->cached_controllers[b.hand].connected) {
            state->isActive = XR_TRUE;
            return XR_SUCCESS;
        }
    }
    if (bindings.empty()) {
        int hand = (inst->LookupPath(getInfo->subactionPath).find("left") != std::string::npos) ? 0 : 1;
        state->isActive = sess->cached_controllers[hand].connected ? XR_TRUE : XR_FALSE;
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrEnumerateBoundSourcesForAction(
    XrSession session, const XrBoundSourcesForActionEnumerateInfo* info,
    uint32_t cap, uint32_t* countOut, XrPath* sources) {
    if (!session || !info || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;

    std::vector<ResolvedActionBinding> bindings;
    CollectResolvedBindings(inst, info->action, XR_NULL_PATH, bindings);

    // Only report sources whose top-level hand profile is currently active
    std::vector<XrPath> active_paths;
    {
        std::lock_guard<std::mutex> lock(inst->mutex);
        for (const auto& b : bindings) {
            XrPath prof = (b.hand == 0) ? inst->active_profile_left : inst->active_profile_right;
            if (prof != XR_NULL_PATH) {
                active_paths.push_back(b.binding_path);
            }
        }
    }

    uint32_t n = static_cast<uint32_t>(active_paths.size());
    *countOut = n;
    if (cap == 0) return XR_SUCCESS;
    if (cap < n) return XR_ERROR_SIZE_INSUFFICIENT;
    if (n > 0 && !sources) return XR_ERROR_VALIDATION_FAILURE;
    for (uint32_t i = 0; i < n; ++i) {
        sources[i] = active_paths[i];
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrGetInputSourceLocalizedName(
    XrSession session, const XrInputSourceLocalizedNameGetInfo* info,
    uint32_t cap, uint32_t* countOut, char* buffer) {
    if (!session || !countOut) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;
    std::string label = "HUAWEI VR Glass 6DoF Controller";
    if (info && info->sourcePath != XR_NULL_PATH) {
        std::string p;
        {
            std::lock_guard<std::mutex> lock(inst->mutex);
            p = inst->LookupPath(info->sourcePath);
        }
        bool is_left = (p.find("/user/hand/left") != std::string::npos);
        bool is_right = (p.find("/user/hand/right") != std::string::npos);
        std::string hand_label = is_left ? "Left Controller" : (is_right ? "Right Controller" : "Controller");
        std::string comp;
        if (p.find("/trigger") != std::string::npos) comp = "Trigger";
        else if (p.find("/squeeze") != std::string::npos) comp = "Grip";
        else if (p.find("/thumbstick") != std::string::npos) comp = "Thumbstick";
        else if (p.find("/x/") != std::string::npos) comp = "X Button";
        else if (p.find("/y/") != std::string::npos) comp = "Y Button";
        else if (p.find("/a/") != std::string::npos) comp = "A Button";
        else if (p.find("/b/") != std::string::npos) comp = "B Button";
        else if (p.find("/menu/") != std::string::npos || p.find("/system/") != std::string::npos) comp = "Menu";
        else if (p.find("/grip/pose") != std::string::npos) comp = "Grip Pose";
        else if (p.find("/aim/pose") != std::string::npos) comp = "Aim Pose";
        else if (p.find("/haptic") != std::string::npos) comp = "Haptic";

        label = "HUAWEI " + hand_label;
        if (!comp.empty()) label += " " + comp;
    }

    uint32_t needed = static_cast<uint32_t>(label.size() + 1);
    *countOut = needed;
    if (cap == 0) return XR_SUCCESS;
    if (cap < needed) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!buffer) return XR_ERROR_VALIDATION_FAILURE;
    std::memcpy(buffer, label.c_str(), needed);
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrApplyHapticFeedback(
    XrSession session, const XrHapticActionInfo* info, const XrHapticBaseHeader* feedback) {
    if (!session || !info || !feedback) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;

    float amplitude = 0.5f;
    float duration_sec = 0.04f;
    if (feedback->type == XR_TYPE_HAPTIC_VIBRATION) {
        const auto* vib = reinterpret_cast<const XrHapticVibration*>(feedback);
        amplitude = std::clamp(vib->amplitude, 0.0f, 1.0f);
        if (vib->duration == XR_MIN_HAPTIC_DURATION || vib->duration <= 0) {
            duration_sec = 0.04f;
        } else {
            duration_sec = std::clamp(static_cast<float>(static_cast<double>(vib->duration) * 1e-9), 0.01f, 5.0f);
        }
    }

    std::vector<ResolvedActionBinding> bindings;
    CollectResolvedBindings(inst, info->action, info->subactionPath, bindings);
    bool sent[2] = {false, false};
    for (const auto& b : bindings) {
        if (!sent[b.hand]) {
            sent[b.hand] = true;
            inst->tracker.SendControllerHaptic(static_cast<uint8_t>(b.hand), amplitude, duration_sec);
        }
    }
    if (!sent[0] && !sent[1]) {
        std::string sub;
        {
            std::lock_guard<std::mutex> lock(inst->mutex);
            sub = inst->LookupPath(info->subactionPath);
        }
        int hand = (sub.find("left") != std::string::npos) ? 0 : 1;
        inst->tracker.SendControllerHaptic(static_cast<uint8_t>(hand), amplitude, duration_sec);
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL hvr_xrStopHapticFeedback(XrSession session, const XrHapticActionInfo* info) {
    if (!session || !info) return XR_ERROR_VALIDATION_FAILURE;
    auto* sess = reinterpret_cast<OpenXrSession*>(session);
    auto* inst = sess->instance;

    std::vector<ResolvedActionBinding> bindings;
    CollectResolvedBindings(inst, info->action, info->subactionPath, bindings);
    bool sent[2] = {false, false};
    for (const auto& b : bindings) {
        if (!sent[b.hand]) {
            sent[b.hand] = true;
            inst->tracker.SendControllerHaptic(static_cast<uint8_t>(b.hand), 0.0f, 0.0f);
        }
    }
    if (!sent[0] && !sent[1]) {
        std::string sub;
        {
            std::lock_guard<std::mutex> lock(inst->mutex);
            sub = inst->LookupPath(info->subactionPath);
        }
        int hand = (sub.find("left") != std::string::npos) ? 0 : 1;
        inst->tracker.SendControllerHaptic(static_cast<uint8_t>(hand), 0.0f, 0.0f);
    }
    return XR_SUCCESS;
}

} // namespace

// =============================================================================
// Exported OpenXR Loader Negotiation & Dispatch Entry Points
// =============================================================================

extern "C" {

XRAPI_ATTR XrResult XRAPI_CALL xrGetInstanceProcAddr(
    XrInstance instance, const char* name, PFN_xrVoidFunction* function) {
    if (!name || !function) return XR_ERROR_VALIDATION_FAILURE;
    *function = nullptr;

#define HVR_DISPATCH(fn) \
    if (std::strcmp(name, #fn) == 0) { \
        *function = reinterpret_cast<PFN_xrVoidFunction>(hvr_##fn); \
        return XR_SUCCESS; \
    }

    if (std::strcmp(name, "xrGetInstanceProcAddr") == 0) {
        *function = reinterpret_cast<PFN_xrVoidFunction>(xrGetInstanceProcAddr);
        return XR_SUCCESS;
    }

    // Pre-instance functions allowed when instance == XR_NULL_HANDLE
    HVR_DISPATCH(xrEnumerateApiLayerProperties);
    HVR_DISPATCH(xrEnumerateInstanceExtensionProperties);
    HVR_DISPATCH(xrCreateInstance);

    if (instance == XR_NULL_HANDLE) {
        return XR_ERROR_HANDLE_INVALID;
    }

    // Core OpenXR 1.0 functions
    HVR_DISPATCH(xrDestroyInstance);
    HVR_DISPATCH(xrGetInstanceProperties);
    HVR_DISPATCH(xrPollEvent);
    HVR_DISPATCH(xrResultToString);
    HVR_DISPATCH(xrStructureTypeToString);
    HVR_DISPATCH(xrStringToPath);
    HVR_DISPATCH(xrPathToString);

    HVR_DISPATCH(xrGetSystem);
    HVR_DISPATCH(xrGetSystemProperties);
    HVR_DISPATCH(xrEnumerateViewConfigurations);
    HVR_DISPATCH(xrGetViewConfigurationProperties);
    HVR_DISPATCH(xrEnumerateViewConfigurationViews);
    HVR_DISPATCH(xrEnumerateEnvironmentBlendModes);

    HVR_DISPATCH(xrCreateSession);
    HVR_DISPATCH(xrDestroySession);
    HVR_DISPATCH(xrBeginSession);
    HVR_DISPATCH(xrEndSession);
    HVR_DISPATCH(xrRequestExitSession);

    HVR_DISPATCH(xrEnumerateReferenceSpaces);
    HVR_DISPATCH(xrCreateReferenceSpace);
    HVR_DISPATCH(xrGetReferenceSpaceBoundsRect);
    HVR_DISPATCH(xrDestroySpace);
    HVR_DISPATCH(xrLocateSpace);
    HVR_DISPATCH(xrLocateViews);

    HVR_DISPATCH(xrEnumerateSwapchainFormats);
    HVR_DISPATCH(xrCreateSwapchain);
    HVR_DISPATCH(xrDestroySwapchain);
    HVR_DISPATCH(xrEnumerateSwapchainImages);
    HVR_DISPATCH(xrAcquireSwapchainImage);
    HVR_DISPATCH(xrWaitSwapchainImage);
    HVR_DISPATCH(xrReleaseSwapchainImage);

    HVR_DISPATCH(xrWaitFrame);
    HVR_DISPATCH(xrBeginFrame);
    HVR_DISPATCH(xrEndFrame);

    HVR_DISPATCH(xrCreateActionSet);
    HVR_DISPATCH(xrDestroyActionSet);
    HVR_DISPATCH(xrCreateAction);
    HVR_DISPATCH(xrDestroyAction);
    HVR_DISPATCH(xrSuggestInteractionProfileBindings);
    HVR_DISPATCH(xrAttachSessionActionSets);
    HVR_DISPATCH(xrGetCurrentInteractionProfile);
    HVR_DISPATCH(xrCreateActionSpace);
    HVR_DISPATCH(xrSyncActions);
    HVR_DISPATCH(xrGetActionStateBoolean);
    HVR_DISPATCH(xrGetActionStateFloat);
    HVR_DISPATCH(xrGetActionStateVector2f);
    HVR_DISPATCH(xrGetActionStatePose);
    HVR_DISPATCH(xrEnumerateBoundSourcesForAction);
    HVR_DISPATCH(xrGetInputSourceLocalizedName);
    HVR_DISPATCH(xrApplyHapticFeedback);
    HVR_DISPATCH(xrStopHapticFeedback);

    // Extensions
    HVR_DISPATCH(xrGetD3D11GraphicsRequirementsKHR);
    HVR_DISPATCH(xrConvertWin32PerformanceCounterToTimeKHR);
    HVR_DISPATCH(xrConvertTimeToWin32PerformanceCounterKHR);

#undef HVR_DISPATCH
    return XR_ERROR_FUNCTION_UNSUPPORTED;
}

XRAPI_ATTR XrResult XRAPI_CALL xrNegotiateLoaderRuntimeInterface(
    const XrNegotiateLoaderInfo* loaderInfo,
    XrNegotiateRuntimeRequest* runtimeRequest) {
    if (!loaderInfo || !runtimeRequest) return XR_ERROR_INITIALIZATION_FAILED;
    if (loaderInfo->structType != XR_LOADER_INTERFACE_STRUCT_LOADER_INFO ||
        loaderInfo->structVersion != XR_LOADER_INFO_STRUCT_VERSION ||
        loaderInfo->structSize != sizeof(XrNegotiateLoaderInfo)) {
        return XR_ERROR_INITIALIZATION_FAILED;
    }
    if (runtimeRequest->structType != XR_LOADER_INTERFACE_STRUCT_RUNTIME_REQUEST ||
        runtimeRequest->structVersion != XR_RUNTIME_INFO_STRUCT_VERSION ||
        runtimeRequest->structSize != sizeof(XrNegotiateRuntimeRequest)) {
        return XR_ERROR_INITIALIZATION_FAILED;
    }
    if (loaderInfo->minInterfaceVersion > XR_CURRENT_LOADER_RUNTIME_VERSION ||
        loaderInfo->maxInterfaceVersion < XR_CURRENT_LOADER_RUNTIME_VERSION) {
        return XR_ERROR_INITIALIZATION_FAILED;
    }
    if (loaderInfo->minApiVersion > XR_CURRENT_API_VERSION ||
        loaderInfo->maxApiVersion < XR_CURRENT_API_VERSION) {
        return XR_ERROR_INITIALIZATION_FAILED;
    }

    runtimeRequest->runtimeInterfaceVersion = XR_CURRENT_LOADER_RUNTIME_VERSION;
    runtimeRequest->runtimeApiVersion = XR_CURRENT_API_VERSION;
    runtimeRequest->getInstanceProcAddr = xrGetInstanceProcAddr;
    return XR_SUCCESS;
}

} // extern "C"

BOOL APIENTRY DllMain(HMODULE /*hModule*/, DWORD /*reason*/, LPVOID /*reserved*/) {
    return TRUE;
}
