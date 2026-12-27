#define HVR_RAW_MOUSE_EXPORTS
#include "../include/hvr_raw_mouse.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <hidsdi.h>
#include <hidpi.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <thread>
#include <vector>

namespace {

constexpr UINT WM_HVR_MOUSE_QUIT = WM_APP + 201;

struct RawMouseSession {
    std::thread thread;
    std::atomic<bool> ready{false};
    HWND hwnd = nullptr;

    std::mutex mutex;
    int32_t accum_dx = 0;
    int32_t accum_dy = 0;
    int32_t accum_wheel = 0;
    uint32_t buttons_held = 0;
    uint32_t buttons_down = 0;
    uint32_t buttons_up = 0;
    uint32_t remote_actions_down = 0;
    uint64_t packet_count = 0;

    bool vk_held[256]{};
    uint32_t prev_consumer_mask = 0;

    void HandleConsumerHid(const RAWINPUT* ri) {
        if (!ri || !ri->header.hDevice) return;
        UINT pp_size = 0;
        if (GetRawInputDeviceInfoW(ri->header.hDevice, RIDI_PREPARSEDDATA, nullptr, &pp_size) != 0 ||
            pp_size == 0 || pp_size > 16384) {
            return;
        }
        std::vector<uint8_t> pp_buf(pp_size);
        if (GetRawInputDeviceInfoW(ri->header.hDevice, RIDI_PREPARSEDDATA, pp_buf.data(), &pp_size) == static_cast<UINT>(-1)) {
            return;
        }
        auto preparsed = reinterpret_cast<PHIDP_PREPARSED_DATA>(pp_buf.data());

        uint32_t cur_mask = 0;
        const BYTE* raw_ptr = ri->data.hid.bRawData;
        const DWORD each_sz = ri->data.hid.dwSizeHid;
        const DWORD count = ri->data.hid.dwCount;
        if (each_sz == 0 || count == 0) return;

        for (DWORD idx = 0; idx < count; ++idx) {
            USAGE usages[16]{};
            ULONG usage_len = 16;
            NTSTATUS st = HidP_GetUsages(
                HidP_Input,
                0x0C, // Consumer Control Usage Page (Xiaomi BT Voice Remote & Media Remotes)
                0,
                usages,
                &usage_len,
                preparsed,
                reinterpret_cast<PCHAR>(const_cast<BYTE*>(raw_ptr + idx * each_sz)),
                each_sz);
            if (st == HIDP_STATUS_SUCCESS) {
                for (ULONG u = 0; u < usage_len; ++u) {
                    switch (usages[u]) {
                        case 0x0221: // AC Search (Xiaomi Remote Voice/Mic button!)
                        case 0x00CF: // Voice Command
                            cur_mask |= HVR_REMOTE_ACT_VOICE;
                            break;
                        case 0x0224: // AC Back
                            cur_mask |= HVR_REMOTE_ACT_BACK;
                            break;
                        case 0x0223: // AC Home
                        case 0x0040: // Menu
                            cur_mask |= HVR_REMOTE_ACT_HOME_MENU;
                            break;
                        case 0x00CD: // Play/Pause
                        case 0x00B0: // Play
                        case 0x00B1: // Pause
                            cur_mask |= HVR_REMOTE_ACT_PLAY_PAUSE;
                            break;
                        case 0x0041: // Menu Pick (Remote Center OK)
                            cur_mask |= HVR_REMOTE_ACT_OK;
                            break;
                        case 0x0042: // Menu Up
                            cur_mask |= HVR_REMOTE_ACT_UP;
                            break;
                        case 0x0043: // Menu Down
                            cur_mask |= HVR_REMOTE_ACT_DOWN;
                            break;
                        case 0x0044: // Menu Left
                            cur_mask |= HVR_REMOTE_ACT_LEFT;
                            break;
                        case 0x0045: // Menu Right
                            cur_mask |= HVR_REMOTE_ACT_RIGHT;
                            break;
                        default:
                            break;
                    }
                }
            }
        }

        uint32_t newly_pressed = cur_mask & ~prev_consumer_mask;
        prev_consumer_mask = cur_mask;
        if (newly_pressed != 0) {
            std::lock_guard<std::mutex> lock(mutex);
            remote_actions_down |= newly_pressed;
            packet_count++;
        }
    }

    void HandleRawKeyboard(const RAWKEYBOARD& kb) {
        const USHORT vkey = kb.VKey;
        if (vkey >= 256) return;
        const bool is_up = (kb.Flags & RI_KEY_BREAK) != 0;
        if (is_up) {
            vk_held[vkey] = false;
            return;
        }
        // Ignore auto-repeat while held down
        if (vk_held[vkey]) return;
        vk_held[vkey] = true;

        uint32_t act = 0;
        switch (vkey) {
            case VK_BROWSER_SEARCH: // 0xAA (Xiaomi BT Voice key mapped to Windows Search)
            case VK_F2:             // F2 global push/tap-to-talk shortcut
                act = HVR_REMOTE_ACT_VOICE;
                break;
            case VK_PAUSE:          // Pause/Break global 3D Passthrough cycle
                act = HVR_REMOTE_ACT_PASSTHROUGH;
                break;
            case VK_BROWSER_BACK:   // 0xA6 (Xiaomi BT Remote Back)
                act = HVR_REMOTE_ACT_BACK;
                break;
            case VK_BROWSER_HOME:   // 0xAC (Xiaomi BT Remote Home)
            case VK_APPS:           // 0x5D (Xiaomi BT Remote Menu)
                act = HVR_REMOTE_ACT_HOME_MENU;
                break;
            case VK_MEDIA_PLAY_PAUSE:
                act = HVR_REMOTE_ACT_PLAY_PAUSE;
                break;
            case VK_UP:
                act = HVR_REMOTE_ACT_UP;
                break;
            case VK_DOWN:
                act = HVR_REMOTE_ACT_DOWN;
                break;
            case VK_LEFT:
                act = HVR_REMOTE_ACT_LEFT;
                break;
            case VK_RIGHT:
                act = HVR_REMOTE_ACT_RIGHT;
                break;
            case VK_RETURN:
                act = HVR_REMOTE_ACT_OK;
                break;
            default:
                break;
        }

        if (act != 0) {
            std::lock_guard<std::mutex> lock(mutex);
            remote_actions_down |= act;
            packet_count++;
        }
    }

    void HandleRawInput(HRAWINPUT hraw) {
        UINT size = 0;
        if (GetRawInputData(hraw, RID_INPUT, nullptr, &size, sizeof(RAWINPUTHEADER)) != 0 || size == 0 || size > 1024) {
            return;
        }
        uint8_t buf[1024]{};
        if (GetRawInputData(hraw, RID_INPUT, buf, &size, sizeof(RAWINPUTHEADER)) != size) {
            return;
        }
        const auto* ri = reinterpret_cast<const RAWINPUT*>(buf);
        if (ri->header.dwType == RIM_TYPEMOUSE) {
            const RAWMOUSE& m = ri->data.mouse;
            std::lock_guard<std::mutex> lock(mutex);
            if ((m.usFlags & MOUSE_MOVE_ABSOLUTE) == 0) {
                accum_dx += m.lLastX;
                accum_dy += m.lLastY;
            }
            const USHORT bf = m.usButtonFlags;
            if (bf & RI_MOUSE_LEFT_BUTTON_DOWN)   { buttons_held |= 1u;  buttons_down |= 1u; }
            if (bf & RI_MOUSE_LEFT_BUTTON_UP)     { buttons_held &= ~1u; buttons_up   |= 1u; }
            if (bf & RI_MOUSE_RIGHT_BUTTON_DOWN)  { buttons_held |= 2u;  buttons_down |= 2u; }
            if (bf & RI_MOUSE_RIGHT_BUTTON_UP)    { buttons_held &= ~2u; buttons_up   |= 2u; }
            if (bf & RI_MOUSE_MIDDLE_BUTTON_DOWN) { buttons_held |= 4u;  buttons_down |= 4u; }
            if (bf & RI_MOUSE_MIDDLE_BUTTON_UP)   { buttons_held &= ~4u; buttons_up   |= 4u; }
            if (bf & RI_MOUSE_BUTTON_4_DOWN)      { buttons_held |= 8u;  buttons_down |= 8u; }
            if (bf & RI_MOUSE_BUTTON_4_UP)        { buttons_held &= ~8u; buttons_up   |= 8u; }
            if (bf & RI_MOUSE_BUTTON_5_DOWN)      { buttons_held |= 16u; buttons_down |= 16u; }
            if (bf & RI_MOUSE_BUTTON_5_UP)        { buttons_held &= ~16u; buttons_up  |= 16u; }
            if (bf & RI_MOUSE_WHEEL) {
                accum_wheel += static_cast<int32_t>(static_cast<int16_t>(m.usButtonData));
            }
            packet_count++;
        } else if (ri->header.dwType == RIM_TYPEKEYBOARD) {
            HandleRawKeyboard(ri->data.keyboard);
        } else if (ri->header.dwType == RIM_TYPEHID) {
            HandleConsumerHid(ri);
        }
    }

    static LRESULT CALLBACK WndProc(HWND hw, UINT msg, WPARAM wp, LPARAM lp) {
        auto* self = reinterpret_cast<RawMouseSession*>(GetWindowLongPtrW(hw, GWLP_USERDATA));
        if (msg == WM_INPUT && self) {
            self->HandleRawInput(reinterpret_cast<HRAWINPUT>(lp));
            return 0;
        }
        if (msg == WM_HVR_MOUSE_QUIT) {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hw, msg, wp, lp);
    }

    void ThreadMain() {
        const wchar_t* cls_name = L"HvrGlobalRawMouseSinkWnd";
        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = WndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = cls_name;
        RegisterClassExW(&wc);

        hwnd = CreateWindowExW(
            0, cls_name, L"", 0, 0, 0, 0, 0,
            HWND_MESSAGE, nullptr, wc.hInstance, nullptr);

        if (hwnd) {
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));
            RAWINPUTDEVICE rids[3]{};
            // 1. Raw Mouse (including Side Buttons 4/5 for Voice & Passthrough)
            rids[0].usUsagePage = 0x01;
            rids[0].usUsage = 0x02;
            rids[0].dwFlags = RIDEV_INPUTSINK;
            rids[0].hwndTarget = hwnd;
            // 2. Raw Keyboard & BLE Remote Keyboard Page
            rids[1].usUsagePage = 0x01;
            rids[1].usUsage = 0x06;
            rids[1].dwFlags = RIDEV_INPUTSINK;
            rids[1].hwndTarget = hwnd;
            // 3. Consumer Control Page (Xiaomi Bluetooth Voice Remote Mic/Back/Home/Menu/Media keys)
            rids[2].usUsagePage = 0x0C;
            rids[2].usUsage = 0x01;
            rids[2].dwFlags = RIDEV_INPUTSINK;
            rids[2].hwndTarget = hwnd;
            RegisterRawInputDevices(rids, 3, sizeof(RAWINPUTDEVICE));
        }

        ready.store(true);

        MSG msg{};
        while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
            DispatchMessageW(&msg);
        }

        if (hwnd) {
            RAWINPUTDEVICE rids[3]{};
            rids[0] = {0x01, 0x02, RIDEV_REMOVE, nullptr};
            rids[1] = {0x01, 0x06, RIDEV_REMOVE, nullptr};
            rids[2] = {0x0C, 0x01, RIDEV_REMOVE, nullptr};
            RegisterRawInputDevices(rids, 3, sizeof(RAWINPUTDEVICE));
            DestroyWindow(hwnd);
            hwnd = nullptr;
        }
    }
};

} // namespace

extern "C" {

HVR_MOUSE_API void* hvr_raw_mouse_create(void) {
    auto* s = new RawMouseSession();
    s->thread = std::thread([s]() { s->ThreadMain(); });
    for (int i = 0; i < 200 && !s->ready.load(); ++i) {
        Sleep(5);
    }
    return s;
}

HVR_MOUSE_API void hvr_raw_mouse_destroy(void* handle) {
    if (!handle) return;
    auto* s = static_cast<RawMouseSession*>(handle);
    if (s->hwnd) {
        PostMessageW(s->hwnd, WM_HVR_MOUSE_QUIT, 0, 0);
    }
    if (s->thread.joinable()) {
        s->thread.join();
    }
    delete s;
}

HVR_MOUSE_API int hvr_raw_mouse_poll(void* handle, HvrRawMouseDelta* out_delta) {
    if (!handle || !out_delta) return 0;
    auto* s = static_cast<RawMouseSession*>(handle);
    std::lock_guard<std::mutex> lock(s->mutex);
    out_delta->dx = s->accum_dx;
    out_delta->dy = s->accum_dy;
    out_delta->wheel = s->accum_wheel;
    out_delta->buttons_held = s->buttons_held;
    out_delta->buttons_down = s->buttons_down;
    out_delta->buttons_up = s->buttons_up;
    out_delta->remote_actions_down = s->remote_actions_down;
    out_delta->reserved_pad = 0;
    out_delta->packet_count = s->packet_count;

    s->accum_dx = 0;
    s->accum_dy = 0;
    s->accum_wheel = 0;
    s->buttons_down = 0;
    s->buttons_up = 0;
    s->remote_actions_down = 0;
    return 1;
}

} // extern "C"
