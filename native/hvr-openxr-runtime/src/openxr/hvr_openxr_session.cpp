#include "hvr_openxr_internal.h"

namespace hvr {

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

} // namespace hvr
