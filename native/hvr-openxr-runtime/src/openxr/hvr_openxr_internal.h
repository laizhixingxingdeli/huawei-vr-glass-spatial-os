#pragma once

#include "hvr_openxr_state.h"
#include "../compositor/hvr_display_discovery.h"
#include "../core/hvr_logger.h"

#include <dxgi1_4.h>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>

namespace hvr {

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

inline DXGI_FORMAT ToTypelessFormat(DXGI_FORMAT fmt) {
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

inline bool IsDepthFormat(DXGI_FORMAT fmt) {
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


void RefreshActiveInteractionProfiles(OpenXrSession* sess, bool left_connected, bool right_connected);
void CollectResolvedBindings(OpenXrInstance* inst, XrAction action, XrPath subaction_filter, std::vector<ResolvedActionBinding>& out);
HvrPose ComputeSpaceInStage(OpenXrSpace* space, int64_t time_ns, bool& out_valid);
void ReleaseSwapchainResources(OpenXrSwapchain* sc);
void DestroyActionSetLocked(OpenXrInstance* inst, OpenXrActionSet* as);
void DestroySessionInternal(OpenXrSession* sess);

XrResult XRAPI_CALL hvr_xrEnumerateApiLayerProperties( uint32_t propertyCapacityInput, uint32_t* propertyCountOutput, XrApiLayerProperties* /*properties*/);
XrResult XRAPI_CALL hvr_xrEnumerateInstanceExtensionProperties( const char* layerName, uint32_t propertyCapacityInput, uint32_t* propertyCountOutput, XrExtensionProperties* properties);
XrResult XRAPI_CALL hvr_xrCreateInstance(const XrInstanceCreateInfo* createInfo, XrInstance* instance);
XrResult XRAPI_CALL hvr_xrDestroyInstance(XrInstance instance);
XrResult XRAPI_CALL hvr_xrGetInstanceProperties(XrInstance instance, XrInstanceProperties* props);
XrResult XRAPI_CALL hvr_xrPollEvent(XrInstance instance, XrEventDataBuffer* eventData);
XrResult XRAPI_CALL hvr_xrResultToString(XrInstance /*instance*/, XrResult value, char buffer[XR_MAX_RESULT_STRING_SIZE]);
XrResult XRAPI_CALL hvr_xrStructureTypeToString(XrInstance /*instance*/, XrStructureType value, char buffer[XR_MAX_STRUCTURE_NAME_SIZE]);
XrResult XRAPI_CALL hvr_xrStringToPath(XrInstance instance, const char* pathString, XrPath* path);
XrResult XRAPI_CALL hvr_xrPathToString( XrInstance instance, XrPath path, uint32_t bufferCapacityInput, uint32_t* bufferCountOutput, char* buffer);
XrResult XRAPI_CALL hvr_xrGetSystem(XrInstance instance, const XrSystemGetInfo* getInfo, XrSystemId* systemId);
XrResult XRAPI_CALL hvr_xrGetSystemProperties(XrInstance instance, XrSystemId systemId, XrSystemProperties* props);
XrResult XRAPI_CALL hvr_xrEnumerateViewConfigurations( XrInstance instance, XrSystemId systemId, uint32_t cap, uint32_t* countOut, XrViewConfigurationType* types);
XrResult XRAPI_CALL hvr_xrGetViewConfigurationProperties( XrInstance instance, XrSystemId systemId, XrViewConfigurationType viewConfigType, XrViewConfigurationProperties* props);
XrResult XRAPI_CALL hvr_xrEnumerateViewConfigurationViews( XrInstance instance, XrSystemId systemId, XrViewConfigurationType viewConfigType, uint32_t cap, uint32_t* countOut, XrViewConfigurationView* views);
XrResult XRAPI_CALL hvr_xrEnumerateEnvironmentBlendModes( XrInstance instance, XrSystemId systemId, XrViewConfigurationType viewConfigType, uint32_t cap, uint32_t* countOut, XrEnvironmentBlendMode* modes);
XrResult XRAPI_CALL hvr_xrGetD3D11GraphicsRequirementsKHR( XrInstance instance, XrSystemId systemId, XrGraphicsRequirementsD3D11KHR* reqs);
XrResult XRAPI_CALL hvr_xrConvertWin32PerformanceCounterToTimeKHR( XrInstance instance, const LARGE_INTEGER* performanceCounter, XrTime* time);
XrResult XRAPI_CALL hvr_xrConvertTimeToWin32PerformanceCounterKHR( XrInstance instance, XrTime time, LARGE_INTEGER* performanceCounter);
XrResult XRAPI_CALL hvr_xrCreateSession(XrInstance instance, const XrSessionCreateInfo* createInfo, XrSession* session);
XrResult XRAPI_CALL hvr_xrDestroySession(XrSession session);
XrResult XRAPI_CALL hvr_xrBeginSession(XrSession session, const XrSessionBeginInfo* beginInfo);
XrResult XRAPI_CALL hvr_xrEndSession(XrSession session);
XrResult XRAPI_CALL hvr_xrRequestExitSession(XrSession session);
XrResult XRAPI_CALL hvr_xrEnumerateReferenceSpaces( XrSession session, uint32_t cap, uint32_t* countOut, XrReferenceSpaceType* spaces);
XrResult XRAPI_CALL hvr_xrCreateReferenceSpace( XrSession session, const XrReferenceSpaceCreateInfo* createInfo, XrSpace* space);
XrResult XRAPI_CALL hvr_xrGetReferenceSpaceBoundsRect( XrSession session, XrReferenceSpaceType referenceSpaceType, XrExtent2Df* bounds);
XrResult XRAPI_CALL hvr_xrDestroySpace(XrSpace space);
XrResult XRAPI_CALL hvr_xrLocateSpace(XrSpace space, XrSpace baseSpace, XrTime time, XrSpaceLocation* location);
XrResult XRAPI_CALL hvr_xrLocateViews( XrSession session, const XrViewLocateInfo* locateInfo, XrViewState* viewState, uint32_t viewCapacityInput, uint32_t* viewCountOutput, XrView* views);
XrResult XRAPI_CALL hvr_xrEnumerateSwapchainFormats( XrSession session, uint32_t cap, uint32_t* countOut, int64_t* formats);
XrResult XRAPI_CALL hvr_xrCreateSwapchain( XrSession session, const XrSwapchainCreateInfo* createInfo, XrSwapchain* swapchain);
XrResult XRAPI_CALL hvr_xrDestroySwapchain(XrSwapchain swapchain);
XrResult XRAPI_CALL hvr_xrEnumerateSwapchainImages( XrSwapchain swapchain, uint32_t cap, uint32_t* countOut, XrSwapchainImageBaseHeader* images);
XrResult XRAPI_CALL hvr_xrAcquireSwapchainImage( XrSwapchain swapchain, const XrSwapchainImageAcquireInfo* /*acquireInfo*/, uint32_t* index);
XrResult XRAPI_CALL hvr_xrWaitSwapchainImage(XrSwapchain swapchain, const XrSwapchainImageWaitInfo* /*waitInfo*/);
XrResult XRAPI_CALL hvr_xrReleaseSwapchainImage(XrSwapchain swapchain, const XrSwapchainImageReleaseInfo* /*releaseInfo*/);
XrResult XRAPI_CALL hvr_xrWaitFrame(XrSession session, const XrFrameWaitInfo* /*waitInfo*/, XrFrameState* frameState);
XrResult XRAPI_CALL hvr_xrBeginFrame(XrSession session, const XrFrameBeginInfo* /*beginInfo*/);
XrResult XRAPI_CALL hvr_xrEndFrame(XrSession session, const XrFrameEndInfo* endInfo);
XrResult XRAPI_CALL hvr_xrCreateActionSet( XrInstance instance, const XrActionSetCreateInfo* createInfo, XrActionSet* actionSet);
XrResult XRAPI_CALL hvr_xrDestroyActionSet(XrActionSet actionSet);
XrResult XRAPI_CALL hvr_xrCreateAction( XrActionSet actionSet, const XrActionCreateInfo* createInfo, XrAction* action);
XrResult XRAPI_CALL hvr_xrDestroyAction(XrAction action);
XrResult XRAPI_CALL hvr_xrSuggestInteractionProfileBindings( XrInstance instance, const XrInteractionProfileSuggestedBinding* suggestedBindings);
XrResult XRAPI_CALL hvr_xrAttachSessionActionSets( XrSession session, const XrSessionActionSetsAttachInfo* attachInfo);
XrResult XRAPI_CALL hvr_xrGetCurrentInteractionProfile( XrSession session, XrPath topLevelUserPath, XrInteractionProfileState* state);
XrResult XRAPI_CALL hvr_xrCreateActionSpace( XrSession session, const XrActionSpaceCreateInfo* createInfo, XrSpace* space);
XrResult XRAPI_CALL hvr_xrSyncActions(XrSession session, const XrActionsSyncInfo* /*syncInfo*/);
XrResult XRAPI_CALL hvr_xrGetActionStateBoolean( XrSession session, const XrActionStateGetInfo* getInfo, XrActionStateBoolean* state);
XrResult XRAPI_CALL hvr_xrGetActionStateFloat( XrSession session, const XrActionStateGetInfo* getInfo, XrActionStateFloat* state);
XrResult XRAPI_CALL hvr_xrGetActionStateVector2f( XrSession session, const XrActionStateGetInfo* getInfo, XrActionStateVector2f* state);
XrResult XRAPI_CALL hvr_xrGetActionStatePose( XrSession session, const XrActionStateGetInfo* getInfo, XrActionStatePose* state);
XrResult XRAPI_CALL hvr_xrEnumerateBoundSourcesForAction( XrSession session, const XrBoundSourcesForActionEnumerateInfo* info, uint32_t cap, uint32_t* countOut, XrPath* sources);
XrResult XRAPI_CALL hvr_xrGetInputSourceLocalizedName( XrSession session, const XrInputSourceLocalizedNameGetInfo* info, uint32_t cap, uint32_t* countOut, char* buffer);
XrResult XRAPI_CALL hvr_xrApplyHapticFeedback( XrSession session, const XrHapticActionInfo* info, const XrHapticBaseHeader* feedback);
XrResult XRAPI_CALL hvr_xrStopHapticFeedback(XrSession session, const XrHapticActionInfo* info);

} // namespace hvr
