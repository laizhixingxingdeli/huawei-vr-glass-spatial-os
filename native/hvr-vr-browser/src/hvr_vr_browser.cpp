#define HVR_VR_BROWSER_EXPORTS
#include "../include/hvr_vr_browser.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <dcomp.h>
#include <dwmapi.h>
#include <shlobj.h>
#include <roapi.h>
#include <winstring.h>
#include <wrl.h>
#include <wrl/event.h>

#include <windows.graphics.capture.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.h>
#include <windows.graphics.directx.direct3d11.interop.h>

#include <WebView2.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <deque>
#include <fstream>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

using Microsoft::WRL::ComPtr;
namespace WGC = ABI::Windows::Graphics::Capture;
namespace WGDX = ABI::Windows::Graphics::DirectX;
namespace WGD3D = ABI::Windows::Graphics::DirectX::Direct3D11;

namespace {

constexpr UINT WM_HVR_RUN_TASKS = WM_APP + 101;
constexpr UINT WM_HVR_SHUTDOWN  = WM_APP + 102;

// Windows 10 2004 / Windows 11 IGraphicsCaptureSession2 & 3 (optional runtime QI to hide yellow border & OS cursor)
struct __declspec(uuid("2C39AE40-7D2E-5044-804E-8B6799D4CF9E")) IHvrCaptureSession2 : public IInspectable {
    virtual HRESULT STDMETHODCALLTYPE get_IsCursorCaptureEnabled(boolean* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE put_IsCursorCaptureEnabled(boolean value) = 0;
};

struct __declspec(uuid("F2CDD966-22AE-5EA1-9596-392894EB4C50")) IHvrCaptureSession3 : public IInspectable {
    virtual HRESULT STDMETHODCALLTYPE get_IsBorderRequired(boolean* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE put_IsBorderRequired(boolean value) = 0;
};

std::wstring Utf8ToWide(const char* utf8) {
    if (!utf8 || !utf8[0]) return L"";
    int len = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
    if (len <= 1) return L"";
    std::wstring out(static_cast<size_t>(len - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8, -1, out.data(), len);
    return out;
}

std::string WideToUtf8(const wchar_t* wide) {
    if (!wide || !wide[0]) return "";
    int len = WideCharToMultiByte(CP_UTF8, 0, wide, -1, nullptr, 0, nullptr, nullptr);
    if (len <= 1) return "";
    std::string out(static_cast<size_t>(len - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide, -1, out.data(), len, nullptr, nullptr);
    return out;
}

std::wstring GetDefaultProfileDir() {
    PWSTR local_app_data = nullptr;
    std::wstring dir;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local_app_data)) && local_app_data) {
        dir = std::wstring(local_app_data) + L"\\HvrGlass\\WebView2Profile";
        CoTaskMemFree(local_app_data);
    } else {
        dir = L"C:\\ProgramData\\HvrGlass\\WebView2Profile";
    }
    return dir;
}

std::wstring GetDefaultCookieExportPath() {
    PWSTR local_app_data = nullptr;
    std::wstring path;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local_app_data)) && local_app_data) {
        std::wstring base = std::wstring(local_app_data) + L"\\HvrGlass";
        CreateDirectoryW(base.c_str(), nullptr);
        path = base + L"\\vr_browser_cookies.txt";
        CoTaskMemFree(local_app_data);
    } else {
        CreateDirectoryW(L"C:\\ProgramData\\HvrGlass", nullptr);
        path = L"C:\\ProgramData\\HvrGlass\\vr_browser_cookies.txt";
    }
    return path;
}

bool IsExportableMediaCookieDomain(const std::string& domain_raw) {
    std::string d = domain_raw;
    std::transform(d.begin(), d.end(), d.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    auto ends_with = [&d](const char* suffix) {
        size_t slen = std::strlen(suffix);
        return d.size() >= slen && d.compare(d.size() - slen, slen, suffix) == 0;
    };
    return ends_with("bilibili.com") || ends_with("bilivideo.com") ||
           ends_with("youtube.com") || ends_with("youtu.be") ||
           ends_with("google.com") || ends_with("googlevideo.com");
}

struct HmdMonitorSearchState {
    uint32_t req_w = 0;
    uint32_t req_h = 0;
    bool found = false;
    int best_score = -1;
    RECT best_rect{};
};

BOOL CALLBACK EnumHmdMonitorProc(HMONITOR hmon, HDC, LPRECT, LPARAM lparam) {
    auto* st = reinterpret_cast<HmdMonitorSearchState*>(lparam);
    if (!st) return FALSE;
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (!GetMonitorInfoW(hmon, &mi)) return TRUE;

    // Never pick the user's primary PC desktop monitor
    if ((mi.dwFlags & MONITORINFOF_PRIMARY) != 0) return TRUE;

    int mw = mi.rcMonitor.right - mi.rcMonitor.left;
    int mh = mi.rcMonitor.bottom - mi.rcMonitor.top;
    if (mw < static_cast<int>(st->req_w) || mh < static_cast<int>(st->req_h)) {
        return TRUE;
    }

    int score = 0;
    // Exact Huawei VR Glass CV10 extended display signature (3200x1600)
    if (mw == 3200 && mh == 1600) score = 100;
    else if (mw >= 2560 && mh >= 1400) score = 50;
    else score = 10;

    if (score > st->best_score) {
        st->best_score = score;
        st->best_rect = mi.rcMonitor;
        st->found = true;
    }
    return TRUE;
}

// Place the WGC host window behind the fullscreen topmost OpenXR compositor on the CV10 HMD display
// whenever CV10 is connected, so ZERO extra browser window ever appears on the user's PC desktop!
void FindHiddenHostOrigin(uint32_t w, uint32_t h, int& out_x, int& out_y, bool& out_on_hmd) {
    HmdMonitorSearchState st{};
    st.req_w = w;
    st.req_h = h;
    EnumDisplayMonitors(nullptr, nullptr, EnumHmdMonitorProc, reinterpret_cast<LPARAM>(&st));
    if (st.found) {
        out_x = st.best_rect.left;
        out_y = st.best_rect.top;
        out_on_hmd = true;
    } else {
        out_x = 0;
        out_y = 0;
        out_on_hmd = false;
    }
}

class HStringRef {
public:
    explicit HStringRef(const wchar_t* str) {
        WindowsCreateString(str, static_cast<UINT32>(wcslen(str)), &hstr_);
    }
    ~HStringRef() {
        if (hstr_) WindowsDeleteString(hstr_);
    }
    HSTRING Get() const { return hstr_; }
private:
    HSTRING hstr_ = nullptr;
};

// Minimal zero-dependency WRL callback adapter for WebView2 async COM handlers
template <typename Interface, typename... Args>
class SimpleComHandler : public Microsoft::WRL::RuntimeClass<
    Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>, Interface> {
public:
    using Fn = std::function<HRESULT(Args...)>;
    explicit SimpleComHandler(Fn fn) : fn_(std::move(fn)) {}
    HRESULT STDMETHODCALLTYPE Invoke(Args... args) override {
        return fn_ ? fn_(args...) : S_OK;
    }
private:
    Fn fn_;
};

// Injected on every page load so VR browsing feels like a native single-window app:
// 1) Detect text input focus/blur for automatic Chinese IME keyboard routing;
// 2) Provide one-click web-fullscreen/theater toggle for Bilibili & YouTube.
const wchar_t* kVrHelperInitScript = LR"JS(
(function() {
  if (window.__hvrVrHelperInstalled) return;
  window.__hvrVrHelperInstalled = true;

  function isTextInput(el) {
    if (!el) return false;
    var tag = (el.tagName || '').toUpperCase();
    if (tag === 'TEXTAREA') return true;
    if (tag === 'INPUT') {
      var t = (el.type || 'text').toLowerCase();
      return t !== 'button' && t !== 'submit' && t !== 'checkbox' && t !== 'radio' && t !== 'range' && t !== 'file';
    }
    return !!el.isContentEditable;
  }

  function notifyFocus(focused) {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(focused ? 'hvr:input:1' : 'hvr:input:0');
      }
    } catch (e) {}
  }

  document.addEventListener('focusin', function(e) {
    if (isTextInput(e.target)) notifyFocus(true);
  }, true);

  document.addEventListener('focusout', function(e) {
    setTimeout(function() {
      notifyFocus(isTextInput(document.activeElement));
    }, 60);
  }, true);

  window.__hvrToggleCinemaPlayer = function() {
    // Bilibili web fullscreen button
    var biliWeb = document.querySelector('.bpx-player-ctrl-web, .bilibili-player-video-web-fullscreen');
    if (biliWeb) { biliWeb.click(); return 'bili-web'; }
    // YouTube theater / fullscreen fallback
    var ytSize = document.querySelector('.ytp-size-button');
    if (ytSize) { ytSize.click(); return 'yt-theater'; }
    return 'none';
  };

  // YouTube VR Cinema Dark Mode & Empty-Feed Helper:
  // 1) Guarantee YouTube native Dark Mode (#0F0F0F) on first load so pancake lenses never get hit by blinding #FFFFFF glare;
  // 2) When not logged in (YouTube hides homepage recommendations behind an empty "Try searching" card), add clean 1-click
  //    dark-glass discovery pills directly beneath the card while keeping the native Search bar & Sign-in button untouched.
  if (/(^|\.)youtube\.com$/i.test(location.hostname || '')) {
    try {
      if (document.cookie.indexOf('f6=400') === -1) {
        document.cookie = 'PREF=f6=400&tz=Asia.Shanghai; domain=.youtube.com; path=/; max-age=31536000; SameSite=Lax';
      }
      var ensureDarkAttr = function() {
        if (document.documentElement && !document.documentElement.hasAttribute('dark')) {
          document.documentElement.setAttribute('dark', 'true');
        }
      };
      ensureDarkAttr();
      var injectQuickPillsIfEmpty = function() {
        ensureDarkAttr();
        if (location.pathname !== '/' && location.pathname !== '') return;
        if (document.getElementById('hvr-yt-quick-discover')) return;
        var nudge = document.querySelector('ytd-feed-nudge-renderer');
        if (!nudge) return;
        var wrap = document.createElement('div');
        wrap.id = 'hvr-yt-quick-discover';
        wrap.style.cssText = 'margin:24px auto 0;max-width:720px;display:flex;flex-wrap:wrap;gap:12px;justify-content:center;font-family:"Microsoft YaHei",sans-serif;';
        var items = [
          ['🎬 VR180 3D 8K', 'https://www.youtube.com/results?search_query=vr180+3d+8k'],
          ['✨ 4K HDR 60fps', 'https://www.youtube.com/results?search_query=4k+hdr+60fps+demo'],
          ['🎵 热门音乐', 'https://www.youtube.com/channel/UC-9-kyTW8ZkZNDHQJ6FgpwQ'],
          ['🎮 游戏精选', 'https://www.youtube.com/gaming'],
          ['🍿 4K 电影预告', 'https://www.youtube.com/results?search_query=4k+movie+trailer']
        ];
        items.forEach(function(it) {
          var a = document.createElement('a');
          a.href = it[1];
          a.textContent = it[0];
          a.style.cssText = 'padding:10px 18px;border-radius:999px;background:rgba(255,255,255,0.10);border:1px solid rgba(255,255,255,0.18);color:#F2F6FC;text-decoration:none;font-size:15px;font-weight:600;transition:background .15s;';
          a.onmouseenter = function(){ a.style.background = 'rgba(72,188,255,0.28)'; };
          a.onmouseleave = function(){ a.style.background = 'rgba(255,255,255,0.10)'; };
          wrap.appendChild(a);
        });
        var tip = document.createElement('div');
        tip.textContent = '提示：YouTube 未登录时默认隐藏首页推荐 · 可点右上角「登录」一次永久同步个人主页，或直接点上方分类 / 搜索看片';
        tip.style.cssText = 'width:100%;text-align:center;margin-top:8px;font-size:13px;color:rgba(235,242,255,0.62);';
        wrap.appendChild(tip);
        nudge.parentElement.appendChild(wrap);
      };
      if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', injectQuickPillsIfEmpty);
      } else {
        injectQuickPillsIfEmpty();
      }
      setTimeout(injectQuickPillsIfEmpty, 900);
      setTimeout(injectQuickPillsIfEmpty, 2200);
    } catch (e) {}
  }
})();
)JS";

struct VrBrowserSession {
    int32_t session_id = 0;
    uint32_t width = 1600;
    uint32_t height = 900;
    std::wstring initial_url;
    std::wstring user_data_dir;

    std::thread ui_thread;
    std::atomic<bool> stop_flag{false};
    std::atomic<bool> thread_ready{false};
    HWND hwnd = nullptr;
    int host_x = 0;
    int host_y = 0;
    bool host_on_hmd = false;

    // Task queue for calling WebView2 methods strictly on its STA thread
    std::mutex task_mutex;
    std::deque<std::function<void()>> pending_tasks;

    // DirectComposition + WebView2 objects (owned by ui_thread)
    ComPtr<IDCompositionDesktopDevice> dcomp_device;
    ComPtr<IDCompositionTarget> dcomp_target;
    ComPtr<IDCompositionVisual2> dcomp_visual;
    ComPtr<ICoreWebView2Environment> wv_env;
    ComPtr<ICoreWebView2CompositionController> wv_comp_ctrl;
    ComPtr<ICoreWebView2Controller> wv_ctrl;
    ComPtr<ICoreWebView2> wv;

    // Windows.Graphics.Capture D3D11 objects (owned by ui_thread; callback runs on free-threaded pool)
    std::mutex d3d_mutex;
    ComPtr<ID3D11Device> d3d_device;
    ComPtr<ID3D11DeviceContext> d3d_ctx;
    ComPtr<ID3D11Texture2D> staging_tex;
    uint32_t staging_w = 0;
    uint32_t staging_h = 0;
    // Double-buffered KeyedMutex shared VRAM surfaces for zero-copy Unity RenderTexture handoff
    ComPtr<ID3D11Texture2D> shared_tex[2];
    ComPtr<IDXGIKeyedMutex> shared_keyed_mutex[2];
    bool shared_has_unread[2] = {false, false};
    int shared_write_slot = 0;
    uint32_t shared_alloc_w = 0;
    uint32_t shared_alloc_h = 0;
    std::mutex shared_mutex;
    HANDLE shared_handles[2] = {nullptr, nullptr};
    uint32_t shared_w = 0;
    uint32_t shared_h = 0;
    uint32_t shared_gen = 0;
    std::atomic<int> ready_slot{-1};
    std::atomic<uint64_t> gpu_ready_seq{0};
    std::atomic<uint64_t> gpu_copied_seq{0};
    std::atomic<uint64_t> zero_copy_synced_frames{0};
    std::atomic<bool> zero_copy_bound{false};
    std::atomic<bool> zero_copy_failed{false};

    // Unity render-thread cross-device mirror (protected by unity_mutex)
    std::mutex unity_mutex;
    void* unity_dst_ptr = nullptr;
    ComPtr<ID3D11Device> unity_dev;
    ComPtr<ID3D11DeviceContext> unity_ctx;
    ComPtr<ID3D11Texture2D> unity_shared_tex[2];
    ComPtr<IDXGIKeyedMutex> unity_shared_mutex[2];
    uint32_t unity_opened_gen = 0;

    ComPtr<WGD3D::IDirect3DDevice> winrt_d3d_device;
    ComPtr<WGC::IGraphicsCaptureItem> capture_item;
    ComPtr<WGC::IDirect3D11CaptureFramePool> frame_pool;
    ComPtr<WGC::IGraphicsCaptureSession> capture_session;
    EventRegistrationToken frame_arrived_token{};
    bool has_frame_token = false;

    // Shared latest frame + metadata protected by frame_mutex
    std::mutex frame_mutex;
    std::vector<uint8_t> latest_bgra;
    uint32_t frame_w = 0;
    uint32_t frame_h = 0;
    uint64_t frame_seq = 0;
    std::string current_url;
    std::string current_title;

    std::atomic<int32_t> is_ready{0};
    std::atomic<int32_t> is_loading{0};
    std::atomic<int32_t> can_go_back{0};
    std::atomic<int32_t> can_go_forward{0};
    std::atomic<int32_t> input_focused{0};
    std::atomic<int32_t> is_muted{0};
    std::atomic<double> pending_zoom{1.55};
    std::atomic<bool> capture_paused{false};
    std::chrono::steady_clock::time_point last_capture_time{};

    void PostTask(std::function<void()> fn) {
        if (stop_flag.load()) return;
        {
            std::lock_guard<std::mutex> lock(task_mutex);
            pending_tasks.push_back(std::move(fn));
        }
        HWND h = hwnd;
        if (h) {
            PostMessageW(h, WM_HVR_RUN_TASKS, 0, 0);
        }
    }

    void DrainTasks() {
        std::deque<std::function<void()>> batch;
        {
            std::lock_guard<std::mutex> lock(task_mutex);
            batch.swap(pending_tasks);
        }
        for (auto& fn : batch) {
            if (fn) fn();
        }
    }

    void RefreshNavState() {
        if (!wv) return;
        LPWSTR uri = nullptr;
        if (SUCCEEDED(wv->get_Source(&uri)) && uri) {
            std::string u8 = WideToUtf8(uri);
            CoTaskMemFree(uri);
            std::lock_guard<std::mutex> lock(frame_mutex);
            current_url = std::move(u8);
        }
        LPWSTR title = nullptr;
        if (SUCCEEDED(wv->get_DocumentTitle(&title)) && title) {
            std::string t8 = WideToUtf8(title);
            CoTaskMemFree(title);
            std::lock_guard<std::mutex> lock(frame_mutex);
            current_title = std::move(t8);
        }
        BOOL b = FALSE, f = FALSE;
        if (SUCCEEDED(wv->get_CanGoBack(&b))) can_go_back.store(b ? 1 : 0);
        if (SUCCEEDED(wv->get_CanGoForward(&f))) can_go_forward.store(f ? 1 : 0);
    }

    bool InitD3DAndDirectComp() {
        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
        HRESULT hr = D3D11CreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
            &fl, 1, D3D11_SDK_VERSION, &d3d_device, nullptr, &d3d_ctx);
        if (FAILED(hr) || !d3d_device || !d3d_ctx) {
            return false;
        }

        ComPtr<IDXGIDevice> dxgi_dev;
        hr = d3d_device.As(&dxgi_dev);
        if (FAILED(hr)) return false;

        hr = DCompositionCreateDevice3(dxgi_dev.Get(), IID_PPV_ARGS(&dcomp_device));
        if (FAILED(hr) || !dcomp_device) return false;

        hr = dcomp_device->CreateTargetForHwnd(hwnd, TRUE, &dcomp_target);
        if (FAILED(hr) || !dcomp_target) return false;

        hr = dcomp_device->CreateVisual(&dcomp_visual);
        if (FAILED(hr) || !dcomp_visual) return false;

        hr = dcomp_target->SetRoot(dcomp_visual.Get());
        if (FAILED(hr)) return false;

        dcomp_device->Commit();
        return true;
    }

    bool InitWgcCapture() {
        if (!d3d_device || !hwnd) return false;

        ComPtr<IDXGIDevice> dxgi_dev;
        if (FAILED(d3d_device.As(&dxgi_dev))) return false;

        ComPtr<IInspectable> inspectable_dev;
        if (FAILED(CreateDirect3D11DeviceFromDXGIDevice(dxgi_dev.Get(), &inspectable_dev)) || !inspectable_dev) {
            return false;
        }
        if (FAILED(inspectable_dev.As(&winrt_d3d_device)) || !winrt_d3d_device) {
            return false;
        }

        // Create GraphicsCaptureItem for ONLY our dedicated WebView2 host window
        HStringRef item_class(RuntimeClass_Windows_Graphics_Capture_GraphicsCaptureItem);
        ComPtr<IGraphicsCaptureItemInterop> interop;
        if (FAILED(RoGetActivationFactory(item_class.Get(), IID_PPV_ARGS(&interop))) || !interop) {
            return false;
        }

        HRESULT hr = interop->CreateForWindow(
            hwnd,
            __uuidof(WGC::IGraphicsCaptureItem),
            reinterpret_cast<void**>(capture_item.GetAddressOf()));
        if (FAILED(hr) || !capture_item) {
            OutputDebugStringA("[HvrBrowser] CreateForWindow failed\n");
            fprintf(stderr, "[HvrBrowser] CreateForWindow failed hr=0x%08X\n", static_cast<unsigned>(hr));
            return false;
        }

        ABI::Windows::Graphics::SizeInt32 sz{};
        capture_item->get_Size(&sz);
        if (sz.Width <= 0 || sz.Height <= 0) {
            sz.Width = static_cast<INT32>(width);
            sz.Height = static_cast<INT32>(height);
        }

        HStringRef pool_class(RuntimeClass_Windows_Graphics_Capture_Direct3D11CaptureFramePool);
        ComPtr<WGC::IDirect3D11CaptureFramePoolStatics2> pool_statics2;
        ComPtr<WGC::IDirect3D11CaptureFramePoolStatics> pool_statics;
        if (SUCCEEDED(RoGetActivationFactory(pool_class.Get(), IID_PPV_ARGS(&pool_statics2))) && pool_statics2) {
            hr = pool_statics2->CreateFreeThreaded(
                winrt_d3d_device.Get(),
                WGDX::DirectXPixelFormat_B8G8R8A8UIntNormalized,
                3,
                sz,
                &frame_pool);
        } else if (SUCCEEDED(RoGetActivationFactory(pool_class.Get(), IID_PPV_ARGS(&pool_statics))) && pool_statics) {
            hr = pool_statics->Create(
                winrt_d3d_device.Get(),
                WGDX::DirectXPixelFormat_B8G8R8A8UIntNormalized,
                3,
                sz,
                &frame_pool);
        } else {
            return false;
        }
        if (FAILED(hr) || !frame_pool) {
            fprintf(stderr, "[HvrBrowser] FramePool creation failed hr=0x%08X\n", static_cast<unsigned>(hr));
            return false;
        }

        using FrameArrivedHandler = ABI::Windows::Foundation::ITypedEventHandler<
            WGC::Direct3D11CaptureFramePool*, IInspectable*>;
        struct AgileFrameHandler : Microsoft::WRL::RuntimeClass<
            Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>,
            FrameArrivedHandler,
            Microsoft::WRL::FtmBase> {
            VrBrowserSession* owner;
            explicit AgileFrameHandler(VrBrowserSession* o) : owner(o) {}
            HRESULT STDMETHODCALLTYPE Invoke(WGC::IDirect3D11CaptureFramePool* sender, IInspectable*) override {
                if (owner) owner->OnWgcFrameArrived(sender);
                return S_OK;
            }
        };
        auto callback = Microsoft::WRL::Make<AgileFrameHandler>(this);

        hr = frame_pool->add_FrameArrived(callback.Get(), &frame_arrived_token);
        if (FAILED(hr)) {
            fprintf(stderr, "[HvrBrowser] add_FrameArrived failed hr=0x%08X\n", static_cast<unsigned>(hr));
            return false;
        }
        has_frame_token = true;

        hr = frame_pool->CreateCaptureSession(capture_item.Get(), &capture_session);
        if (FAILED(hr) || !capture_session) {
            fprintf(stderr, "[HvrBrowser] CreateCaptureSession failed hr=0x%08X\n", static_cast<unsigned>(hr));
            return false;
        }

        // Disable OS cursor and yellow Windows capture border when supported
        ComPtr<IHvrCaptureSession2> sess2;
        if (SUCCEEDED(capture_session.As(&sess2)) && sess2) {
            sess2->put_IsCursorCaptureEnabled(FALSE);
        }
        ComPtr<IHvrCaptureSession3> sess3;
        if (SUCCEEDED(capture_session.As(&sess3)) && sess3) {
            sess3->put_IsBorderRequired(FALSE);
        }

        hr = capture_session->StartCapture();
        if (FAILED(hr)) {
            fprintf(stderr, "[HvrBrowser] StartCapture failed hr=0x%08X\n", static_cast<unsigned>(hr));
            return false;
        }
        return true;
    }

    void OnWgcFrameArrived(WGC::IDirect3D11CaptureFramePool* pool) {
        if (stop_flag.load() || !pool) return;
        std::lock_guard<std::mutex> d3d_lock(d3d_mutex);
        if (stop_flag.load() || !d3d_device || !d3d_ctx) return;

        ComPtr<WGC::IDirect3D11CaptureFrame> frame;
        if (FAILED(pool->TryGetNextFrame(&frame)) || !frame) return;

        // When browser tab is hidden (Home / Desktop Mirror), drain WGC queue with zero GPU->CPU readback!
        if (capture_paused.load(std::memory_order_relaxed)) return;

        const bool zero_copy_active = zero_copy_bound.load(std::memory_order_relaxed) &&
                                      !zero_copy_failed.load(std::memory_order_relaxed);
        // Zero-Copy pure VRAM mode (~0.08ms GPU copy, 0 PCIe bandwidth):
        //   - On CV10 90Hz HMD display: completely uncapped (full native 90Hz browser scrolling & animation!)
        //   - On high-Hz desktop monitor fallback (e.g. 240Hz): gently cap at ~111Hz (9.0ms) so Unity 90Hz never drops a frame
        // Legacy CPU staging fallback keeps 60Hz (15.5ms) cap to protect PCIe bandwidth.
        const int64_t min_interval_us = zero_copy_active ? (host_on_hmd ? 0 : 9000) : 15500;
        if (min_interval_us > 0) {
            const auto now = std::chrono::steady_clock::now();
            if (last_capture_time.time_since_epoch().count() != 0) {
                const auto elapsed_us = std::chrono::duration_cast<std::chrono::microseconds>(now - last_capture_time).count();
                if (elapsed_us < min_interval_us) {
                    return;
                }
            }
            last_capture_time = now;
        }

        ComPtr<WGD3D::IDirect3DSurface> surf;
        if (FAILED(frame->get_Surface(&surf)) || !surf) return;

        ComPtr<Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess> access;
        if (FAILED(surf.As(&access)) || !access) return;

        ComPtr<ID3D11Texture2D> gpu_tex;
        if (FAILED(access->GetInterface(IID_PPV_ARGS(&gpu_tex))) || !gpu_tex) return;

        D3D11_TEXTURE2D_DESC td{};
        gpu_tex->GetDesc(&td);
        if (td.Width == 0 || td.Height == 0) return;

        // 1. Always publish frame to double-buffered D3D11 KeyedMutex shared VRAM texture (~0.08ms pure GPU copy)
        bool gpu_published = PublishToSharedGpuLocked(gpu_tex.Get(), td.Width, td.Height);
        if (gpu_published && zero_copy_bound.load(std::memory_order_relaxed) && !zero_copy_failed.load(std::memory_order_relaxed)) {
            std::lock_guard<std::mutex> lock(frame_mutex);
            frame_w = td.Width;
            frame_h = td.Height;
            frame_seq++;
            return; // Zero-Copy active: skip 14.7MB GPU->CPU staging readback & memcpy completely!
        }

        if (!staging_tex || staging_w != td.Width || staging_h != td.Height) {
            staging_tex.Reset();
            D3D11_TEXTURE2D_DESC sd{};
            sd.Width = td.Width;
            sd.Height = td.Height;
            sd.MipLevels = 1;
            sd.ArraySize = 1;
            sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            sd.SampleDesc.Count = 1;
            sd.Usage = D3D11_USAGE_STAGING;
            sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (FAILED(d3d_device->CreateTexture2D(&sd, nullptr, &staging_tex)) || !staging_tex) {
                return;
            }
            staging_w = td.Width;
            staging_h = td.Height;
        }

        d3d_ctx->CopyResource(staging_tex.Get(), gpu_tex.Get());

        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (SUCCEEDED(d3d_ctx->Map(staging_tex.Get(), 0, D3D11_MAP_READ, 0, &mapped))) {
            const uint32_t row_bytes = td.Width * 4u;
            const size_t total_bytes = static_cast<size_t>(row_bytes) * td.Height;

            std::lock_guard<std::mutex> lock(frame_mutex);
            if (latest_bgra.size() != total_bytes) {
                latest_bgra.resize(total_bytes);
            }
            const auto* src = static_cast<const uint8_t*>(mapped.pData);
            uint8_t* dst = latest_bgra.data();
            if (mapped.RowPitch == row_bytes) {
                std::memcpy(dst, src, total_bytes);
            } else {
                for (uint32_t y = 0; y < td.Height; ++y) {
                    std::memcpy(dst + static_cast<size_t>(y) * row_bytes,
                                src + static_cast<size_t>(y) * mapped.RowPitch,
                                row_bytes);
                }
            }
            frame_w = td.Width;
            frame_h = td.Height;
            frame_seq++;

            d3d_ctx->Unmap(staging_tex.Get(), 0);
        }
    }

    static bool IsBgraCopyCompatible(DXGI_FORMAT fmt) {
        return fmt == DXGI_FORMAT_B8G8R8A8_UNORM ||
               fmt == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB ||
               fmt == DXGI_FORMAT_B8G8R8A8_TYPELESS;
    }

    static ComPtr<ID3D11Texture2D> ResolveD3D11Tex2D(void* native_ptr) {
        if (!native_ptr) return nullptr;
        IUnknown* unk = reinterpret_cast<IUnknown*>(native_ptr);
        ComPtr<ID3D11Texture2D> tex;
        if (SUCCEEDED(unk->QueryInterface(IID_PPV_ARGS(&tex))) && tex) return tex;
        ComPtr<ID3D11ShaderResourceView> srv;
        if (SUCCEEDED(unk->QueryInterface(IID_PPV_ARGS(&srv))) && srv) {
            ComPtr<ID3D11Resource> res;
            srv->GetResource(&res);
            if (res) res.As(&tex);
        }
        return tex;
    }

    bool PublishToSharedGpuLocked(ID3D11Texture2D* gpu_tex, uint32_t w, uint32_t h) {
        if (!d3d_device || !d3d_ctx || !gpu_tex || w == 0 || h == 0) return false;

        if (!shared_tex[0] || !shared_tex[1] || shared_alloc_w != w || shared_alloc_h != h) {
            {
                std::lock_guard<std::mutex> slock(shared_mutex);
                shared_handles[0] = nullptr;
                shared_handles[1] = nullptr;
                shared_w = 0;
                shared_h = 0;
                shared_gen++;
            }
            shared_keyed_mutex[0].Reset();
            shared_keyed_mutex[1].Reset();
            shared_tex[0].Reset();
            shared_tex[1].Reset();
            shared_has_unread[0] = false;
            shared_has_unread[1] = false;
            shared_alloc_w = 0;
            shared_alloc_h = 0;

            D3D11_TEXTURE2D_DESC shd{};
            shd.Width = w;
            shd.Height = h;
            shd.MipLevels = 1;
            shd.ArraySize = 1;
            shd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            shd.SampleDesc.Count = 1;
            shd.Usage = D3D11_USAGE_DEFAULT;
            shd.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            shd.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;

            HANDLE handles[2] = {nullptr, nullptr};
            for (int i = 0; i < 2; ++i) {
                if (FAILED(d3d_device->CreateTexture2D(&shd, nullptr, &shared_tex[i])) || !shared_tex[i]) {
                    return false;
                }
                if (FAILED(shared_tex[i].As(&shared_keyed_mutex[i])) || !shared_keyed_mutex[i]) {
                    return false;
                }
                ComPtr<IDXGIResource> dxgi_res;
                if (FAILED(shared_tex[i].As(&dxgi_res)) || FAILED(dxgi_res->GetSharedHandle(&handles[i])) || !handles[i]) {
                    return false;
                }
            }
            shared_alloc_w = w;
            shared_alloc_h = h;
            shared_write_slot = 0;
            {
                std::lock_guard<std::mutex> slock(shared_mutex);
                shared_handles[0] = handles[0];
                shared_handles[1] = handles[1];
                shared_w = w;
                shared_h = h;
                shared_gen++;
            }
        }

        int slot = shared_write_slot;
        HRESULT acq = shared_keyed_mutex[slot]->AcquireSync(0, 0);
        if (acq != S_OK && shared_has_unread[slot]) {
            acq = shared_keyed_mutex[slot]->AcquireSync(1, 0);
        }
        if (acq != S_OK) {
            int alt = slot ^ 1;
            acq = shared_keyed_mutex[alt]->AcquireSync(0, 0);
            if (acq != S_OK && shared_has_unread[alt]) {
                acq = shared_keyed_mutex[alt]->AcquireSync(1, 0);
            }
            if (acq == S_OK) {
                slot = alt;
            } else {
                acq = shared_keyed_mutex[slot]->AcquireSync(0, 8);
                if (acq != S_OK) return false;
            }
        }

        d3d_ctx->CopyResource(shared_tex[slot].Get(), gpu_tex);
        shared_keyed_mutex[slot]->ReleaseSync(1);
        shared_has_unread[slot] = true;
        ready_slot.store(slot, std::memory_order_release);
        gpu_ready_seq.fetch_add(1, std::memory_order_release);
        shared_write_slot = slot ^ 1;
        return true;
    }

    void SetUnityTargetTexture(void* d3d11_tex_ptr) {
        std::lock_guard<std::mutex> ulock(unity_mutex);
        if (unity_dst_ptr != d3d11_tex_ptr) {
            unity_dst_ptr = d3d11_tex_ptr;
            unity_opened_gen = 0;
            unity_shared_mutex[0].Reset();
            unity_shared_mutex[1].Reset();
            unity_shared_tex[0].Reset();
            unity_shared_tex[1].Reset();
            unity_ctx.Reset();
            unity_dev.Reset();
            gpu_copied_seq.store(0, std::memory_order_relaxed);
            zero_copy_failed.store(false, std::memory_order_relaxed);
        }
        zero_copy_bound.store(d3d11_tex_ptr != nullptr, std::memory_order_relaxed);
    }

    int32_t RenderThreadCopyToTarget(void* explicit_target = nullptr) {
        std::lock_guard<std::mutex> ulock(unity_mutex);
        void* raw_target = explicit_target ? explicit_target : unity_dst_ptr;
        if (!raw_target) return 0;

        uint64_t seq = gpu_ready_seq.load(std::memory_order_acquire);
        if (seq == 0 || seq == gpu_copied_seq.load(std::memory_order_relaxed)) {
            return 0;
        }
        int slot = ready_slot.load(std::memory_order_acquire);
        if (slot < 0 || slot > 1) return 0;

        HANDLE h0 = nullptr, h1 = nullptr;
        uint32_t gen = 0, sw = 0, sh = 0;
        {
            std::lock_guard<std::mutex> slock(shared_mutex);
            h0 = shared_handles[0];
            h1 = shared_handles[1];
            gen = shared_gen;
            sw = shared_w;
            sh = shared_h;
        }
        if (!h0 || !h1 || gen == 0 || sw == 0 || sh == 0) return 0;

        ComPtr<ID3D11Texture2D> dst = ResolveD3D11Tex2D(raw_target);
        if (!dst) {
            zero_copy_failed.store(true, std::memory_order_relaxed);
            return -2;
        }
        D3D11_TEXTURE2D_DESC dstDesc{};
        dst->GetDesc(&dstDesc);
        if (dstDesc.Width != sw || dstDesc.Height != sh) {
            return 0;
        }
        if (!IsBgraCopyCompatible(dstDesc.Format)) {
            zero_copy_failed.store(true, std::memory_order_relaxed);
            return -2;
        }

        if (!unity_dev || !unity_ctx || unity_opened_gen != gen || !unity_shared_tex[slot]) {
            unity_shared_mutex[0].Reset();
            unity_shared_mutex[1].Reset();
            unity_shared_tex[0].Reset();
            unity_shared_tex[1].Reset();
            unity_ctx.Reset();
            unity_dev.Reset();

            dst->GetDevice(&unity_dev);
            if (!unity_dev) {
                zero_copy_failed.store(true, std::memory_order_relaxed);
                return -1;
            }
            unity_dev->GetImmediateContext(&unity_ctx);
            if (!unity_ctx) {
                zero_copy_failed.store(true, std::memory_order_relaxed);
                return -1;
            }

            if (FAILED(unity_dev->OpenSharedResource(h0, IID_PPV_ARGS(&unity_shared_tex[0]))) ||
                FAILED(unity_dev->OpenSharedResource(h1, IID_PPV_ARGS(&unity_shared_tex[1])))) {
                unity_shared_tex[0].Reset();
                unity_shared_tex[1].Reset();
                zero_copy_failed.store(true, std::memory_order_relaxed);
                return -1;
            }
            unity_shared_tex[0].As(&unity_shared_mutex[0]);
            unity_shared_tex[1].As(&unity_shared_mutex[1]);
            unity_opened_gen = gen;
        }

        if (unity_shared_mutex[slot]) {
            HRESULT khr = unity_shared_mutex[slot]->AcquireSync(1, 0);
            if (khr != S_OK) {
                return 0;
            }
            unity_ctx->CopyResource(dst.Get(), unity_shared_tex[slot].Get());
            unity_shared_mutex[slot]->ReleaseSync(0);
        } else {
            unity_ctx->CopyResource(dst.Get(), unity_shared_tex[slot].Get());
        }
        gpu_copied_seq.store(seq, std::memory_order_release);
        zero_copy_synced_frames.fetch_add(1, std::memory_order_relaxed);
        return 1;
    }

    void ReleaseUnityMirror() {
        std::lock_guard<std::mutex> ulock(unity_mutex);
        unity_shared_mutex[0].Reset();
        unity_shared_mutex[1].Reset();
        unity_shared_tex[0].Reset();
        unity_shared_tex[1].Reset();
        unity_ctx.Reset();
        unity_dev.Reset();
        unity_dst_ptr = nullptr;
        unity_opened_gen = 0;
        zero_copy_bound.store(false, std::memory_order_relaxed);
    }

    void StartWebView2Async() {
        auto env_done = Microsoft::WRL::Make<SimpleComHandler<
            ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler,
            HRESULT, ICoreWebView2Environment*>>(
            [this](HRESULT result, ICoreWebView2Environment* env) -> HRESULT {
                if (FAILED(result) || !env || stop_flag.load()) return S_OK;
                wv_env = env;

                ComPtr<ICoreWebView2Environment3> env3;
                if (FAILED(env->QueryInterface(IID_PPV_ARGS(&env3))) || !env3) {
                    return S_OK;
                }

                auto ctrl_done = Microsoft::WRL::Make<SimpleComHandler<
                    ICoreWebView2CreateCoreWebView2CompositionControllerCompletedHandler,
                    HRESULT, ICoreWebView2CompositionController*>>(
                    [this](HRESULT cr, ICoreWebView2CompositionController* comp_ctrl) -> HRESULT {
                        if (FAILED(cr) || !comp_ctrl || stop_flag.load()) return S_OK;
                        wv_comp_ctrl = comp_ctrl;
                        wv_comp_ctrl.As(&wv_ctrl);
                        if (!wv_ctrl) return S_OK;

                        wv_ctrl->get_CoreWebView2(&wv);
                        if (!wv) return S_OK;

                        // Attach WebView2 visual to our DirectComposition tree
                        wv_comp_ctrl->put_RootVisualTarget(dcomp_visual.Get());
                        RECT bounds{0, 0, static_cast<LONG>(width), static_cast<LONG>(height)};
                        wv_ctrl->put_Bounds(bounds);
                        wv_ctrl->put_ZoomFactor(pending_zoom.load());

                        // Use cinema dark obsidian default background (#0E1117) instead of blinding #FFFFFF white during page load
                        ComPtr<ICoreWebView2Controller2> ctrl2;
                        if (SUCCEEDED(wv_ctrl.As(&ctrl2)) && ctrl2) {
                            COREWEBVIEW2_COLOR darkBg{255, 14, 17, 23};
                            ctrl2->put_DefaultBackgroundColor(darkBg);
                        }

                        // Enable native Chromium Dark Mode (prefers-color-scheme: dark) so YouTube/Google render in comfortable dark cinema UI
                        ComPtr<ICoreWebView2_13> wv13;
                        if (SUCCEEDED(wv.As(&wv13)) && wv13) {
                            ComPtr<ICoreWebView2Profile> profile;
                            if (SUCCEEDED(wv13->get_Profile(&profile)) && profile) {
                                profile->put_PreferredColorScheme(COREWEBVIEW2_PREFERRED_COLOR_SCHEME_DARK);
                            }
                        }

                        wv_ctrl->put_IsVisible(TRUE);
                        dcomp_device->Commit();

                        // Configure crisp VR-friendly WebView2 settings
                        ComPtr<ICoreWebView2Settings> settings;
                        if (SUCCEEDED(wv->get_Settings(&settings)) && settings) {
                            settings->put_IsScriptEnabled(TRUE);
                            settings->put_IsWebMessageEnabled(TRUE);
                            settings->put_AreDefaultScriptDialogsEnabled(FALSE);
                            settings->put_IsStatusBarEnabled(FALSE);
                            settings->put_AreDevToolsEnabled(FALSE);
                            settings->put_IsZoomControlEnabled(TRUE);
                        }

                        // Inject single-tab input focus tracker + cinema player toggle helper
                        wv->AddScriptToExecuteOnDocumentCreated(kVrHelperInitScript, nullptr);

                        // Redirect all target="_blank" / popup video links (e.g. Bilibili video cards!) into the SAME VR tab!
                        EventRegistrationToken tok{};
                        auto new_win_handler = Microsoft::WRL::Make<SimpleComHandler<
                            ICoreWebView2NewWindowRequestedEventHandler,
                            ICoreWebView2*, ICoreWebView2NewWindowRequestedEventArgs*>>(
                            [this](ICoreWebView2* sender, ICoreWebView2NewWindowRequestedEventArgs* args) -> HRESULT {
                                if (!sender || !args) return S_OK;
                                LPWSTR uri = nullptr;
                                if (SUCCEEDED(args->get_Uri(&uri)) && uri) {
                                    args->put_Handled(TRUE);
                                    sender->Navigate(uri);
                                    CoTaskMemFree(uri);
                                }
                                return S_OK;
                            });
                        wv->add_NewWindowRequested(new_win_handler.Get(), &tok);

                        auto nav_start_handler = Microsoft::WRL::Make<SimpleComHandler<
                            ICoreWebView2NavigationStartingEventHandler,
                            ICoreWebView2*, ICoreWebView2NavigationStartingEventArgs*>>(
                            [this](ICoreWebView2*, ICoreWebView2NavigationStartingEventArgs*) -> HRESULT {
                                is_loading.store(1);
                                RefreshNavState();
                                return S_OK;
                            });
                        wv->add_NavigationStarting(nav_start_handler.Get(), &tok);

                        auto nav_done_handler = Microsoft::WRL::Make<SimpleComHandler<
                            ICoreWebView2NavigationCompletedEventHandler,
                            ICoreWebView2*, ICoreWebView2NavigationCompletedEventArgs*>>(
                            [this](ICoreWebView2*, ICoreWebView2NavigationCompletedEventArgs*) -> HRESULT {
                                is_loading.store(0);
                                if (wv_ctrl) {
                                    wv_ctrl->put_ZoomFactor(pending_zoom.load());
                                }
                                RefreshNavState();
                                // Quietly sync our own WebView2 Bilibili/YouTube cookies for vr-player 3D Cinema
                                ExportCookiesAsync(GetDefaultCookieExportPath());
                                return S_OK;
                            });
                        wv->add_NavigationCompleted(nav_done_handler.Get(), &tok);

                        auto src_changed_handler = Microsoft::WRL::Make<SimpleComHandler<
                            ICoreWebView2SourceChangedEventHandler,
                            ICoreWebView2*, ICoreWebView2SourceChangedEventArgs*>>(
                            [this](ICoreWebView2*, ICoreWebView2SourceChangedEventArgs*) -> HRESULT {
                                RefreshNavState();
                                return S_OK;
                            });
                        wv->add_SourceChanged(src_changed_handler.Get(), &tok);

                        auto title_changed_handler = Microsoft::WRL::Make<SimpleComHandler<
                            ICoreWebView2DocumentTitleChangedEventHandler,
                            ICoreWebView2*, IUnknown*>>(
                            [this](ICoreWebView2*, IUnknown*) -> HRESULT {
                                RefreshNavState();
                                return S_OK;
                            });
                        wv->add_DocumentTitleChanged(title_changed_handler.Get(), &tok);

                        auto msg_handler = Microsoft::WRL::Make<SimpleComHandler<
                            ICoreWebView2WebMessageReceivedEventHandler,
                            ICoreWebView2*, ICoreWebView2WebMessageReceivedEventArgs*>>(
                            [this](ICoreWebView2*, ICoreWebView2WebMessageReceivedEventArgs* args) -> HRESULT {
                                if (!args) return S_OK;
                                LPWSTR msg = nullptr;
                                if (SUCCEEDED(args->TryGetWebMessageAsString(&msg)) && msg) {
                                    if (wcscmp(msg, L"hvr:input:1") == 0) {
                                        input_focused.store(1);
                                        ApplyKeyboardFocus(true);
                                    } else if (wcscmp(msg, L"hvr:input:0") == 0) {
                                        input_focused.store(0);
                                    }
                                    CoTaskMemFree(msg);
                                }
                                return S_OK;
                            });
                        wv->add_WebMessageReceived(msg_handler.Get(), &tok);

                        is_ready.store(1);

                        if (!initial_url.empty()) {
                            wv->Navigate(initial_url.c_str());
                        }
                        return S_OK;
                    });

                env3->CreateCoreWebView2CompositionController(hwnd, ctrl_done.Get());
                return S_OK;
            });

        CreateCoreWebView2EnvironmentWithOptions(
            nullptr,
            user_data_dir.c_str(),
            nullptr,
            env_done.Get());
    }

    void ExportCookiesAsync(const std::wstring& output_path) {
        if (!wv || output_path.empty() || stop_flag.load()) return;
        ComPtr<ICoreWebView2_2> wv2;
        if (FAILED(wv.As(&wv2)) || !wv2) return;
        ComPtr<ICoreWebView2CookieManager> mgr;
        if (FAILED(wv2->get_CookieManager(&mgr)) || !mgr) return;

        auto handler = Microsoft::WRL::Make<SimpleComHandler<
            ICoreWebView2GetCookiesCompletedHandler,
            HRESULT, ICoreWebView2CookieList*>>(
            [output_path](HRESULT hr, ICoreWebView2CookieList* list) -> HRESULT {
                if (FAILED(hr) || !list) return S_OK;
                UINT32 count = 0;
                if (FAILED(list->get_Count(&count)) || count == 0) return S_OK;

                std::string out = "# Netscape HTTP Cookie File\n# Exported by HVR Embedded WebView2 (official ICoreWebView2CookieManager)\n\n";
                UINT32 exported = 0;

                for (UINT32 i = 0; i < count; ++i) {
                    ComPtr<ICoreWebView2Cookie> cookie;
                    if (FAILED(list->GetValueAtIndex(i, &cookie)) || !cookie) continue;

                    LPWSTR w_domain = nullptr, w_path = nullptr, w_name = nullptr, w_value = nullptr;
                    double expires = -1.0;
                    BOOL is_secure = FALSE;
                    BOOL is_session = FALSE;

                    cookie->get_Domain(&w_domain);
                    cookie->get_Path(&w_path);
                    cookie->get_Name(&w_name);
                    cookie->get_Value(&w_value);
                    cookie->get_Expires(&expires);
                    cookie->get_IsSecure(&is_secure);
                    cookie->get_IsSession(&is_session);

                    std::string domain = w_domain ? WideToUtf8(w_domain) : "";
                    std::string path = (w_path && w_path[0]) ? WideToUtf8(w_path) : "/";
                    std::string name = w_name ? WideToUtf8(w_name) : "";
                    std::string value = w_value ? WideToUtf8(w_value) : "";

                    if (w_domain) CoTaskMemFree(w_domain);
                    if (w_path) CoTaskMemFree(w_path);
                    if (w_name) CoTaskMemFree(w_name);
                    if (w_value) CoTaskMemFree(w_value);

                    if (domain.empty() || name.empty() || !IsExportableMediaCookieDomain(domain)) continue;
                    // Reject control characters that could break Netscape TSV lines
                    auto has_ctrl = [](const std::string& s) {
                        for (char c : s) {
                            if (c == '\r' || c == '\n' || c == '\t') return true;
                        }
                        return false;
                    };
                    if (has_ctrl(domain) || has_ctrl(path) || has_ctrl(name) || has_ctrl(value)) continue;

                    bool include_subdomains = (!domain.empty() && domain[0] == '.');
                    long long exp_sec = 0;
                    if (!is_session && std::isfinite(expires) && expires > 0.0) {
                        exp_sec = static_cast<long long>(expires);
                    }

                    out += domain;
                    out += '\t';
                    out += include_subdomains ? "TRUE" : "FALSE";
                    out += '\t';
                    out += path;
                    out += '\t';
                    out += is_secure ? "TRUE" : "FALSE";
                    out += '\t';
                    out += std::to_string(exp_sec);
                    out += '\t';
                    out += name;
                    out += '\t';
                    out += value;
                    out += '\n';
                    ++exported;
                }

                if (exported > 0) {
                    std::wstring tmp_path = output_path + L".tmp";
                    std::ofstream ofs(tmp_path, std::ios::binary | std::ios::trunc);
                    if (ofs.is_open()) {
                        ofs.write(out.data(), static_cast<std::streamsize>(out.size()));
                        ofs.close();
                        MoveFileExW(tmp_path.c_str(), output_path.c_str(), MOVEFILE_REPLACE_EXISTING);
                    }
                }
                return S_OK;
            });

        mgr->GetCookies(L"", handler.Get());
    }

    void ApplyKeyboardFocus(bool focused) {
        if (!hwnd || !wv_ctrl) return;
        if (focused) {
            // Allow native Windows keyboard + Chinese IME input into WebView2 while keeping it
            // pinned strictly at its hidden HMD/HWND_BOTTOM origin (never popping onto PC desktop!).
            LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ex & ~WS_EX_NOACTIVATE);
            SetForegroundWindow(hwnd);
            SetFocus(hwnd);
            wv_ctrl->MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
            SetWindowPos(hwnd, HWND_BOTTOM, host_x, host_y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        } else {
            LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE);
        }
    }

    static LRESULT CALLBACK HostWndProc(HWND hw, UINT msg, WPARAM wp, LPARAM lp) {
        auto* self = reinterpret_cast<VrBrowserSession*>(GetWindowLongPtrW(hw, GWLP_USERDATA));
        if (msg == WM_HVR_RUN_TASKS && self) {
            self->DrainTasks();
            return 0;
        }
        if (msg == WM_HVR_SHUTDOWN) {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hw, msg, wp, lp);
    }

    void UiThreadMain() {
        RoInitialize(RO_INIT_SINGLETHREADED);

        const wchar_t* cls_name = L"HvrEmbeddedWebView2HostWnd";
        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = HostWndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = cls_name;
        wc.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
        RegisterClassExW(&wc);

        // Note: WGC CreateForWindow requires a capturable top-level window (without WS_EX_TOOLWINDOW);
        // whenever CV10 extended display (3200x1600) is connected, park this window strictly on the
        // CV10 monitor at HWND_BOTTOM (behind our fullscreen topmost OpenXR compositor) so ZERO
        // extra window ever appears on the user's PC desktop monitor!
        FindHiddenHostOrigin(width, height, host_x, host_y, host_on_hmd);

        DWORD style = WS_POPUP | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
        DWORD ex_style = WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP;

        hwnd = CreateWindowExW(
            ex_style, cls_name, L"HVR Embedded Browser", style,
            host_x, host_y, static_cast<int>(width), static_cast<int>(height),
            nullptr, nullptr, wc.hInstance, nullptr);

        if (hwnd) {
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));
            SetWindowPos(hwnd, HWND_BOTTOM, host_x, host_y, static_cast<int>(width), static_cast<int>(height),
                         SWP_SHOWWINDOW | SWP_NOACTIVATE);

            // Hide from Windows taskbar cleanly while remaining WGC-capturable
            ComPtr<ITaskbarList> tb;
            if (SUCCEEDED(CoCreateInstance(CLSID_TaskbarList, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&tb))) && tb) {
                if (SUCCEEDED(tb->HrInit())) {
                    tb->DeleteTab(hwnd);
                }
            }

            if (InitD3DAndDirectComp()) {
                if (!InitWgcCapture()) {
                    fprintf(stderr, "[HvrBrowser] InitWgcCapture returned false\n");
                }
                StartWebView2Async();
            } else {
                fprintf(stderr, "[HvrBrowser] InitD3DAndDirectComp returned false\n");
            }
        }

        thread_ready.store(true);

        MSG msg{};
        while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }

        // Clean teardown on STA thread
        if (capture_session) {
            ComPtr<ABI::Windows::Foundation::IClosable> closable;
            if (SUCCEEDED(capture_session.As(&closable)) && closable) closable->Close();
            capture_session.Reset();
        }
        if (frame_pool) {
            if (has_frame_token) {
                frame_pool->remove_FrameArrived(frame_arrived_token);
                has_frame_token = false;
            }
            ComPtr<ABI::Windows::Foundation::IClosable> closable;
            if (SUCCEEDED(frame_pool.As(&closable)) && closable) closable->Close();
            frame_pool.Reset();
        }
        capture_item.Reset();
        winrt_d3d_device.Reset();

        if (wv_ctrl) {
            wv_ctrl->Close();
            wv_ctrl.Reset();
        }
        wv_comp_ctrl.Reset();
        wv.Reset();
        wv_env.Reset();

        dcomp_visual.Reset();
        dcomp_target.Reset();
        dcomp_device.Reset();
        {
            std::lock_guard<std::mutex> slock(shared_mutex);
            shared_handles[0] = nullptr;
            shared_handles[1] = nullptr;
            shared_w = 0;
            shared_h = 0;
            shared_gen++;
        }
        {
            std::lock_guard<std::mutex> d3d_lock(d3d_mutex);
            shared_keyed_mutex[0].Reset();
            shared_keyed_mutex[1].Reset();
            shared_tex[0].Reset();
            shared_tex[1].Reset();
            staging_tex.Reset();
            d3d_ctx.Reset();
            d3d_device.Reset();
        }

        if (hwnd) {
            DestroyWindow(hwnd);
            hwnd = nullptr;
        }

        RoUninitialize();
    }
};

std::mutex g_browser_sessions_mutex;
std::unordered_map<int32_t, std::shared_ptr<VrBrowserSession>> g_browser_sessions_by_id;
std::unordered_map<void*, std::shared_ptr<VrBrowserSession>> g_browser_sessions_by_ptr;
std::atomic<int32_t> g_next_browser_session_id{1};

std::shared_ptr<VrBrowserSession> FindBrowserSessionById(int32_t id) {
    std::lock_guard<std::mutex> lock(g_browser_sessions_mutex);
    auto it = g_browser_sessions_by_id.find(id);
    return (it != g_browser_sessions_by_id.end()) ? it->second : nullptr;
}

void __stdcall OnBrowserUnityRenderEvent(int event_id) {
    auto s = FindBrowserSessionById(event_id);
    if (s) {
        s->RenderThreadCopyToTarget();
    }
}

} // namespace

extern "C" {

HVR_BROWSER_API void* hvr_browser_create(
    uint32_t width,
    uint32_t height,
    const char* initial_url_utf8,
    const char* user_data_dir_utf8) {
    auto s = std::make_shared<VrBrowserSession>();
    s->session_id = g_next_browser_session_id.fetch_add(1);
    s->width = std::clamp<uint32_t>(width > 0 ? width : 1600u, 320u, 2560u);
    s->height = std::clamp<uint32_t>(height > 0 ? height : 900u, 240u, 1440u);
    s->initial_url = (initial_url_utf8 && initial_url_utf8[0])
        ? Utf8ToWide(initial_url_utf8)
        : L"https://www.bilibili.com";
    s->user_data_dir = (user_data_dir_utf8 && user_data_dir_utf8[0])
        ? Utf8ToWide(user_data_dir_utf8)
        : GetDefaultProfileDir();

    VrBrowserSession* raw = s.get();
    {
        std::lock_guard<std::mutex> lock(g_browser_sessions_mutex);
        g_browser_sessions_by_id[raw->session_id] = s;
        g_browser_sessions_by_ptr[raw] = s;
    }

    raw->ui_thread = std::thread([raw]() { raw->UiThreadMain(); });
    for (int i = 0; i < 300 && !raw->thread_ready.load(); ++i) {
        Sleep(10);
    }
    return raw;
}

HVR_BROWSER_API void hvr_browser_destroy(void* handle) {
    if (!handle) return;
    std::shared_ptr<VrBrowserSession> owned;
    {
        std::lock_guard<std::mutex> lock(g_browser_sessions_mutex);
        auto it = g_browser_sessions_by_ptr.find(handle);
        if (it != g_browser_sessions_by_ptr.end()) {
            owned = std::move(it->second);
            g_browser_sessions_by_id.erase(owned->session_id);
            g_browser_sessions_by_ptr.erase(it);
        }
    }
    auto* s = owned ? owned.get() : static_cast<VrBrowserSession*>(handle);
    s->stop_flag.store(true);
    s->ReleaseUnityMirror();
    if (s->hwnd) {
        PostMessageW(s->hwnd, WM_HVR_SHUTDOWN, 0, 0);
    }
    if (s->ui_thread.joinable()) {
        s->ui_thread.join();
    }
    if (!owned) {
        delete s;
    }
}

HVR_BROWSER_API int hvr_browser_get_info(void* handle, HvrBrowserFrameInfo* out_info) {
    if (!handle || !out_info) return 0;
    auto* s = static_cast<VrBrowserSession*>(handle);
    std::lock_guard<std::mutex> lock(s->frame_mutex);
    out_info->width = s->frame_w;
    out_info->height = s->frame_h;
    out_info->frame_sequence = s->frame_seq;
    out_info->is_ready = s->is_ready.load();
    out_info->is_loading = s->is_loading.load();
    out_info->can_go_back = s->can_go_back.load();
    out_info->can_go_forward = s->can_go_forward.load();
    out_info->input_focused = s->input_focused.load();
    out_info->is_muted = s->is_muted.load();
    return 1;
}

HVR_BROWSER_API int hvr_browser_copy_latest_bgra(
    void* handle,
    void* dst_bgra,
    uint32_t dst_bytes,
    uint64_t last_seq,
    HvrBrowserFrameInfo* out_info) {
    if (!handle || !dst_bgra) return -1;
    auto* s = static_cast<VrBrowserSession*>(handle);
    std::lock_guard<std::mutex> lock(s->frame_mutex);

    if (out_info) {
        out_info->width = s->frame_w;
        out_info->height = s->frame_h;
        out_info->frame_sequence = s->frame_seq;
        out_info->is_ready = s->is_ready.load();
        out_info->is_loading = s->is_loading.load();
        out_info->can_go_back = s->can_go_back.load();
        out_info->can_go_forward = s->can_go_forward.load();
        out_info->input_focused = s->input_focused.load();
        out_info->is_muted = s->is_muted.load();
    }

    if (s->frame_seq == 0 || s->frame_seq == last_seq || s->latest_bgra.empty()) {
        return 0;
    }
    if (dst_bytes < s->latest_bgra.size()) {
        return -1;
    }

    std::memcpy(dst_bgra, s->latest_bgra.data(), s->latest_bgra.size());
    return 1;
}

HVR_BROWSER_API int hvr_browser_get_url(void* handle, char* dst_utf8, uint32_t dst_bytes) {
    if (!handle || !dst_utf8 || dst_bytes == 0) return 0;
    auto* s = static_cast<VrBrowserSession*>(handle);
    std::lock_guard<std::mutex> lock(s->frame_mutex);
    size_t n = std::min<size_t>(s->current_url.size(), dst_bytes - 1);
    std::memcpy(dst_utf8, s->current_url.data(), n);
    dst_utf8[n] = '\0';
    return static_cast<int>(n);
}

HVR_BROWSER_API int hvr_browser_get_title(void* handle, char* dst_utf8, uint32_t dst_bytes) {
    if (!handle || !dst_utf8 || dst_bytes == 0) return 0;
    auto* s = static_cast<VrBrowserSession*>(handle);
    std::lock_guard<std::mutex> lock(s->frame_mutex);
    size_t n = std::min<size_t>(s->current_title.size(), dst_bytes - 1);
    std::memcpy(dst_utf8, s->current_title.data(), n);
    dst_utf8[n] = '\0';
    return static_cast<int>(n);
}

HVR_BROWSER_API void hvr_browser_navigate(void* handle, const char* url_utf8) {
    if (!handle || !url_utf8 || !url_utf8[0]) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    std::wstring wurl = Utf8ToWide(url_utf8);
    s->PostTask([s, wurl]() {
        if (s->wv) s->wv->Navigate(wurl.c_str());
        else s->initial_url = wurl;
    });
}

HVR_BROWSER_API void hvr_browser_go_back(void* handle) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    s->PostTask([s]() { if (s->wv) s->wv->GoBack(); });
}

HVR_BROWSER_API void hvr_browser_go_forward(void* handle) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    s->PostTask([s]() { if (s->wv) s->wv->GoForward(); });
}

HVR_BROWSER_API void hvr_browser_reload(void* handle) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    s->PostTask([s]() { if (s->wv) s->wv->Reload(); });
}

HVR_BROWSER_API void hvr_browser_set_muted(void* handle, int muted) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    bool m = (muted != 0);
    s->is_muted.store(m ? 1 : 0);
    s->PostTask([s, m]() {
        if (!s->wv) return;
        ComPtr<ICoreWebView2_8> wv8;
        if (SUCCEEDED(s->wv.As(&wv8)) && wv8) {
            wv8->put_IsMuted(m ? TRUE : FALSE);
        }
    });
}

HVR_BROWSER_API void hvr_browser_set_zoom(void* handle, double zoom_factor) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    double z = std::clamp(zoom_factor, 0.75, 2.5);
    s->pending_zoom.store(z);
    s->PostTask([s, z]() {
        if (s->wv_ctrl) s->wv_ctrl->put_ZoomFactor(z);
    });
}

HVR_BROWSER_API void hvr_browser_eval_js(void* handle, const char* script_utf8) {
    if (!handle || !script_utf8 || !script_utf8[0]) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    std::wstring ws = Utf8ToWide(script_utf8);
    s->PostTask([s, ws]() {
        if (s->wv) s->wv->ExecuteScript(ws.c_str(), nullptr);
    });
}

HVR_BROWSER_API void hvr_browser_send_mouse(
    void* handle,
    int event_kind,
    float norm_x,
    float norm_y,
    int wheel_delta,
    int left_held) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    float nx = std::clamp(norm_x, 0.0f, 1.0f);
    float ny = std::clamp(norm_y, 0.0f, 1.0f);

    s->PostTask([s, event_kind, nx, ny, wheel_delta, left_held]() {
        if (!s->wv_comp_ctrl) return;
        POINT pt{};
        pt.x = static_cast<LONG>(nx * static_cast<float>(s->width));
        pt.y = static_cast<LONG>(ny * static_cast<float>(s->height));

        COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS vk = left_held
            ? COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_LEFT_BUTTON
            : COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE;

        COREWEBVIEW2_MOUSE_EVENT_KIND kind = COREWEBVIEW2_MOUSE_EVENT_KIND_MOVE;
        UINT32 data = 0;
        switch (event_kind) {
            case HVR_MOUSE_MOVE:        kind = COREWEBVIEW2_MOUSE_EVENT_KIND_MOVE; break;
            case HVR_MOUSE_LEFT_DOWN:   kind = COREWEBVIEW2_MOUSE_EVENT_KIND_LEFT_BUTTON_DOWN; break;
            case HVR_MOUSE_LEFT_UP:     kind = COREWEBVIEW2_MOUSE_EVENT_KIND_LEFT_BUTTON_UP; break;
            case HVR_MOUSE_RIGHT_DOWN:  kind = COREWEBVIEW2_MOUSE_EVENT_KIND_RIGHT_BUTTON_DOWN; break;
            case HVR_MOUSE_RIGHT_UP:    kind = COREWEBVIEW2_MOUSE_EVENT_KIND_RIGHT_BUTTON_UP; break;
            case HVR_MOUSE_MIDDLE_DOWN: kind = COREWEBVIEW2_MOUSE_EVENT_KIND_MIDDLE_BUTTON_DOWN; break;
            case HVR_MOUSE_MIDDLE_UP:   kind = COREWEBVIEW2_MOUSE_EVENT_KIND_MIDDLE_BUTTON_UP; break;
            case HVR_MOUSE_WHEEL:
                kind = COREWEBVIEW2_MOUSE_EVENT_KIND_WHEEL;
                data = static_cast<UINT32>(static_cast<int32_t>(wheel_delta));
                break;
            case HVR_MOUSE_LEAVE:       kind = COREWEBVIEW2_MOUSE_EVENT_KIND_LEAVE; break;
            default: return;
        }

        s->wv_comp_ctrl->SendMouseInput(kind, vk, data, pt);
    });
}

HVR_BROWSER_API void hvr_browser_set_keyboard_focus(void* handle, int focused) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    bool f = (focused != 0);
    s->PostTask([s, f]() { s->ApplyKeyboardFocus(f); });
}

HVR_BROWSER_API void hvr_browser_export_cookies(void* handle, const char* output_path_utf8) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    std::wstring path = (output_path_utf8 && output_path_utf8[0])
        ? Utf8ToWide(output_path_utf8)
        : GetDefaultCookieExportPath();
    s->PostTask([s, path]() { s->ExportCookiesAsync(path); });
}

HVR_BROWSER_API void hvr_browser_set_capture_paused(void* handle, int paused) {
    if (!handle) return;
    auto* s = static_cast<VrBrowserSession*>(handle);
    bool p = (paused != 0);
    s->capture_paused.store(p, std::memory_order_relaxed);
    if (!p) {
        std::lock_guard<std::mutex> d3d_lock(s->d3d_mutex);
        s->last_capture_time = {};
    }
}

HVR_BROWSER_API int32_t hvr_browser_get_session_id(void* handle) {
    if (!handle) return 0;
    return static_cast<VrBrowserSession*>(handle)->session_id;
}

HVR_BROWSER_API void hvr_browser_set_unity_target_texture(void* handle, void* d3d11_tex_ptr) {
    if (!handle) return;
    static_cast<VrBrowserSession*>(handle)->SetUnityTargetTexture(d3d11_tex_ptr);
}

HVR_BROWSER_API void* hvr_browser_get_render_event_func(void) {
    return reinterpret_cast<void*>(&OnBrowserUnityRenderEvent);
}

HVR_BROWSER_API int32_t hvr_browser_blit_to_external_texture_sync(void* handle, void* d3d11_tex_ptr) {
    if (!handle) return -1;
    return static_cast<VrBrowserSession*>(handle)->RenderThreadCopyToTarget(d3d11_tex_ptr);
}

HVR_BROWSER_API int32_t hvr_browser_is_zero_copy_active(void* handle) {
    if (!handle) return 0;
    auto* s = static_cast<VrBrowserSession*>(handle);
    return (s->zero_copy_bound.load(std::memory_order_relaxed) &&
            !s->zero_copy_failed.load(std::memory_order_relaxed)) ? 1 : 0;
}

} // extern "C"
