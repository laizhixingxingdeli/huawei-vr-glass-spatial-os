#include "hvr_openxr_internal.h"

namespace hvr {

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
        auto owns_action_ptr = [as](const OpenXrAction* candidate) {
            return candidate &&
                   std::find(as->actions.begin(), as->actions.end(), candidate) != as->actions.end();
        };
        for (auto* sess : inst->sessions) {
            if (!sess) continue;
            auto& att = sess->attached_action_sets;
            att.erase(std::remove(att.begin(), att.end(), as), att.end());
            for (auto* sp : sess->spaces) {
                if (sp && owns_action_ptr(sp->action)) {
                    sp->action = nullptr;
                }
            }
        }
        for (auto& kv : inst->suggested_bindings) {
            auto& vec = kv.second;
            vec.erase(
                std::remove_if(vec.begin(), vec.end(), [&owns_action_ptr](const ActionBindingEntry& e) {
                    return owns_action_ptr(reinterpret_cast<const OpenXrAction*>(e.action));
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

} // namespace hvr

using namespace hvr;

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
