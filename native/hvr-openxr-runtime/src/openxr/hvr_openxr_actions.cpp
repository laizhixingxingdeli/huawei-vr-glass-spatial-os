#include "hvr_openxr_internal.h"

namespace hvr {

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
        return ((ctrl.buttons_mask & HVR_BTN_TRIG_CLICK) != 0) || (ctrl.trigger >= 0.45f);
    }
    if (path_str.find("/input/squeeze/") != std::string::npos) {
        return ((ctrl.buttons_mask & HVR_BTN_GRIP_CLICK) != 0) || (ctrl.grip >= 0.45f);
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
        for (auto& kv : inst->suggested_bindings) {
            auto& bvec = kv.second;
            bvec.erase(
                std::remove_if(bvec.begin(), bvec.end(), [action](const ActionBindingEntry& e) {
                    return e.action == action;
                }),
                bvec.end());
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
                cur_val = (ctrl.trigger >= 0.45f || (ctrl.buttons_mask & HVR_BTN_TRIG_CLICK));
            } else if (act->name.find("grip") != std::string::npos || act->name.find("squeeze") != std::string::npos) {
                cur_val = (ctrl.grip >= 0.45f || (ctrl.buttons_mask & HVR_BTN_GRIP_CLICK));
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

} // namespace hvr
