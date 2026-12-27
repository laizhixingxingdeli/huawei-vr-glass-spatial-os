#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#ifdef HVR_VR_BROWSER_EXPORTS
#define HVR_BROWSER_API __declspec(dllexport)
#else
#define HVR_BROWSER_API __declspec(dllimport)
#endif

typedef struct HvrBrowserFrameInfo {
    uint32_t width;
    uint32_t height;
    uint64_t frame_sequence;
    int32_t  is_ready;
    int32_t  is_loading;
    int32_t  can_go_back;
    int32_t  can_go_forward;
    int32_t  input_focused;
    int32_t  is_muted;
} HvrBrowserFrameInfo;

// Mouse event kinds for hvr_browser_send_mouse
enum HvrBrowserMouseEventKind {
    HVR_MOUSE_MOVE        = 0,
    HVR_MOUSE_LEFT_DOWN   = 1,
    HVR_MOUSE_LEFT_UP     = 2,
    HVR_MOUSE_RIGHT_DOWN  = 3,
    HVR_MOUSE_RIGHT_UP    = 4,
    HVR_MOUSE_MIDDLE_DOWN = 5,
    HVR_MOUSE_MIDDLE_UP   = 6,
    HVR_MOUSE_WHEEL       = 7,
    HVR_MOUSE_LEAVE       = 8
};

HVR_BROWSER_API void* hvr_browser_create(
    uint32_t width,
    uint32_t height,
    const char* initial_url_utf8,
    const char* user_data_dir_utf8);

HVR_BROWSER_API void hvr_browser_destroy(void* handle);

HVR_BROWSER_API int hvr_browser_get_info(void* handle, HvrBrowserFrameInfo* out_info);

// Returns: 1 = copied newer BGRA frame, 0 = no newer frame since last_seq, -1 = error
HVR_BROWSER_API int hvr_browser_copy_latest_bgra(
    void* handle,
    void* dst_bgra,
    uint32_t dst_bytes,
    uint64_t last_seq,
    HvrBrowserFrameInfo* out_info);

HVR_BROWSER_API int hvr_browser_get_url(void* handle, char* dst_utf8, uint32_t dst_bytes);
HVR_BROWSER_API int hvr_browser_get_title(void* handle, char* dst_utf8, uint32_t dst_bytes);

HVR_BROWSER_API void hvr_browser_navigate(void* handle, const char* url_utf8);
HVR_BROWSER_API void hvr_browser_go_back(void* handle);
HVR_BROWSER_API void hvr_browser_go_forward(void* handle);
HVR_BROWSER_API void hvr_browser_reload(void* handle);
HVR_BROWSER_API void hvr_browser_set_muted(void* handle, int muted);
HVR_BROWSER_API void hvr_browser_set_zoom(void* handle, double zoom_factor);
HVR_BROWSER_API void hvr_browser_eval_js(void* handle, const char* script_utf8);

// norm_x: 0..1 (left to right), norm_y: 0..1 (top to bottom)
HVR_BROWSER_API void hvr_browser_send_mouse(
    void* handle,
    int event_kind,
    float norm_x,
    float norm_y,
    int wheel_delta,
    int left_held);

// Focus host window so physical keyboard + Windows Chinese Pinyin IME type directly into active web input
HVR_BROWSER_API void hvr_browser_set_keyboard_focus(void* handle, int focused);

// Export this WebView2 session's own Bilibili/YouTube cookies (official ICoreWebView2CookieManager API)
// to a Netscape cookies.txt file so vr-player 3D Cinema automatically inherits the user's VR browser login.
HVR_BROWSER_API void hvr_browser_export_cookies(void* handle, const char* output_path_utf8);

// Pause/resume GPU->CPU WGC staging readback when the browser screen is hidden (0% PCIe/CPU copy cost in background)
HVR_BROWSER_API void hvr_browser_set_capture_paused(void* handle, int paused);

// Zero-Copy D3D11 KeyedMutex VRAM-to-VRAM sharing with Unity RenderTexture (eliminates 14.7MB/frame PCIe readback & CPU memcpy):
// 1. Query integer session_id (>= 1) to pass into GL.IssuePluginEvent(func, session_id).
HVR_BROWSER_API int32_t hvr_browser_get_session_id(void* handle);
// 2. Register Unity's BGRA32 sRGB RenderTexture.GetNativeTexturePtr() (ID3D11Texture2D* or ID3D11ShaderResourceView*). Pass NULL to unbind.
HVR_BROWSER_API void hvr_browser_set_unity_target_texture(void* handle, void* d3d11_tex_ptr);
// 3. Returns void(__stdcall *)(int eventId) callback for Unity GL.IssuePluginEvent(func, session_id).
HVR_BROWSER_API void* hvr_browser_get_render_event_func(void);
// 4. Synchronous cross-device VRAM copy helper for standalone native tests (must run on target texture's D3D11 device thread).
HVR_BROWSER_API int32_t hvr_browser_blit_to_external_texture_sync(void* handle, void* d3d11_tex_ptr);
// 5. Returns 1 if zero-copy GPU sharing is bound & healthy (0 if using CPU fallback).
HVR_BROWSER_API int32_t hvr_browser_is_zero_copy_active(void* handle);

#ifdef __cplusplus
}
#endif
