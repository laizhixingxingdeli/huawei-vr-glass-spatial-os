#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  if defined(HVR_DESKTOP_CAPTURE_EXPORTS)
#    define HVR_CAP_API __declspec(dllexport)
#  else
#    define HVR_CAP_API __declspec(dllimport)
#  endif
#else
#  define HVR_CAP_API
#endif

typedef struct HvrMonitorDesc {
    int32_t index;
    int32_t left;
    int32_t top;
    int32_t width;
    int32_t height;
    int32_t is_primary;
    int32_t is_hmd_display;
    char device_name[64];
} HvrMonitorDesc;

typedef struct HvrDesktopFrameInfo {
    uint32_t width;
    uint32_t height;
    uint32_t stride_bytes;
    uint64_t frame_sequence;
    int32_t cursor_x;
    int32_t cursor_y;
    int32_t cursor_visible;
    int32_t monitor_left;
    int32_t monitor_top;
} HvrDesktopFrameInfo;

// Enumerate attached desktop monitors (automatically tags HUAWEI VR Glass 3200x1600 as is_hmd_display=1).
// Returns total count written (up to max_count).
HVR_CAP_API int32_t hvr_cap_enumerate_monitors(HvrMonitorDesc* out_monitors, int32_t max_count);

// Create and start DXGI Desktop Duplication capture on the requested non-HMD monitor index
// (pass -1 to auto-select the primary non-HMD monitor). Returns opaque handle or NULL on failure.
HVR_CAP_API void* hvr_cap_create(int32_t monitor_index);

// Stop capture thread and free all DXGI/D3D11 resources.
HVR_CAP_API void hvr_cap_destroy(void* handle);

// Switch active monitor while running (returns 1 on success, 0 on failure).
HVR_CAP_API int32_t hvr_cap_select_monitor(void* handle, int32_t monitor_index);

// Query current captured frame dimensions & sequence without copying pixels.
HVR_CAP_API int32_t hvr_cap_get_info(void* handle, HvrDesktopFrameInfo* out_info);

// Copy the latest BGRA32 frame (top-down, with hardware Windows cursor composited) into caller's buffer
// ONLY if sequence > last_seen_sequence (or last_seen_sequence == 0).
// Returns 1 if a new frame was copied, 0 if unchanged/not ready, -1 on error.
HVR_CAP_API int32_t hvr_cap_copy_latest_bgra(
    void* handle,
    uint8_t* dst_bgra,
    uint32_t dst_capacity_bytes,
    uint64_t last_seen_sequence,
    HvrDesktopFrameInfo* out_info);

// Inject Windows cursor movement mapped to normalized [0..1] UV on the currently captured monitor
// (u=0 left -> 1 right, v=0 top -> 1 bottom).
HVR_CAP_API void hvr_cap_inject_mouse_move(void* handle, float norm_u, float norm_v);

// Inject Windows mouse button event: button 0=Left, 1=Right, 2=Middle; is_down 1=Down, 0=Up.
HVR_CAP_API void hvr_cap_inject_mouse_button(int32_t button, int32_t is_down);

// Inject Windows vertical mouse wheel scroll (positive = scroll up, negative = scroll down, 120 = 1 notch).
HVR_CAP_API void hvr_cap_inject_mouse_wheel(int32_t delta);

// Open an http/https URL in the user's default Windows browser (and bring it onto the desktop monitor).
HVR_CAP_API int32_t hvr_cap_open_url(const char* utf8_url);

// Zero-Copy D3D11 KeyedMutex VRAM-to-VRAM sharing with Unity RenderTexture (with hardware GPU cursor compositing):
HVR_CAP_API int32_t hvr_cap_get_session_id(void* handle);
HVR_CAP_API void    hvr_cap_set_unity_target_texture(void* handle, void* d3d11_tex_ptr);
HVR_CAP_API void*   hvr_cap_get_render_event_func(void);
HVR_CAP_API int32_t hvr_cap_blit_to_external_texture_sync(void* handle, void* d3d11_tex_ptr);
HVR_CAP_API int32_t hvr_cap_is_zero_copy_active(void* handle);

#ifdef __cplusplus
}
#endif
