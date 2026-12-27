#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#ifdef HVR_RAW_MOUSE_EXPORTS
#define HVR_MOUSE_API __declspec(dllexport)
#else
#define HVR_MOUSE_API __declspec(dllimport)
#endif

// Bit flags for HvrRawMouseDelta::remote_actions_down (edge-triggered since previous poll)
enum HvrRawRemoteActionBits {
    HVR_REMOTE_ACT_VOICE       = 1u << 0, // Xiaomi Remote Voice/Search key, F2, VK_BROWSER_SEARCH
    HVR_REMOTE_ACT_PASSTHROUGH = 1u << 1, // Pause/Break key
    HVR_REMOTE_ACT_BACK        = 1u << 2, // Xiaomi Remote Back / AC Back
    HVR_REMOTE_ACT_HOME_MENU   = 1u << 3, // Xiaomi Remote Home / Menu / Context key
    HVR_REMOTE_ACT_PLAY_PAUSE  = 1u << 4, // Media Play/Pause
    HVR_REMOTE_ACT_UP          = 1u << 5, // D-Pad Up
    HVR_REMOTE_ACT_DOWN        = 1u << 6, // D-Pad Down
    HVR_REMOTE_ACT_LEFT        = 1u << 7, // D-Pad Left
    HVR_REMOTE_ACT_RIGHT       = 1u << 8, // D-Pad Right
    HVR_REMOTE_ACT_OK          = 1u << 9  // Remote OK / Menu Pick / Enter
};

typedef struct HvrRawMouseDelta {
    int32_t  dx;
    int32_t  dy;
    int32_t  wheel;
    uint32_t buttons_held;        // bit0=Left, bit1=Right, bit2=Middle, bit3=Side4(Voice), bit4=Side5(Passthrough)
    uint32_t buttons_down;        // latched since previous poll
    uint32_t buttons_up;          // latched since previous poll
    uint32_t remote_actions_down; // HvrRawRemoteActionBits latched since previous poll (Xiaomi BT Remote & global keys)
    uint32_t reserved_pad;
    uint64_t packet_count;
} HvrRawMouseDelta;

HVR_MOUSE_API void* hvr_raw_mouse_create(void);
HVR_MOUSE_API void  hvr_raw_mouse_destroy(void* handle);
HVR_MOUSE_API int   hvr_raw_mouse_poll(void* handle, HvrRawMouseDelta* out_delta);

#ifdef __cplusplus
}
#endif
