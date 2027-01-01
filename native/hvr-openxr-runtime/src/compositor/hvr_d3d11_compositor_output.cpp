#include "hvr_d3d11_compositor_internal.h"
#include "hvr_display_discovery.h"
#include "../core/hvr_logger.h"

#include <mmsystem.h>
#include <algorithm>
#include <chrono>
#include <cstring>

namespace hvr {

namespace {

LRESULT CALLBACK CompositorWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_CLOSE) {
        ShowWindow(hwnd, SW_HIDE);
        return 0;
    }
    return DefWindowProcA(hwnd, msg, wp, lp);
}

} // namespace

D3D11StereoCompositor::~D3D11StereoCompositor() {
    Shutdown();
}

HvrOpticsProfile D3D11StereoCompositor::ActiveOptics() const {
    std::lock_guard<std::mutex> lock(optics_mutex_);
    return optics_;
}

int D3D11StereoCompositor::ActivePassthroughMode() const {
    std::lock_guard<std::mutex> lock(optics_mutex_);
    return optics_.passthrough_mode;
}

void D3D11StereoCompositor::SetPassthroughMode(int mode) {
    std::lock_guard<std::mutex> lock(optics_mutex_);
    optics_.passthrough_mode = std::clamp(mode, 0, 2);
}

void D3D11StereoCompositor::SetHeadHorizonPose(float head_pitch_rad, float head_roll_rad, float mount_pitch_rad) {
    head_pitch_rad_.store(head_pitch_rad);
    head_roll_rad_.store(head_roll_rad);
    mount_pitch_rad_.store(mount_pitch_rad);
}

void D3D11StereoCompositor::UpdatePassthroughFrame(
    const uint8_t* gray_1280x480, uint64_t seq, float auto_black, float auto_gain) {
    if (!gray_1280x480 || !ctx_ || !passthrough_tex_ || seq == 0 || seq == passthrough_uploaded_seq_) {
        return;
    }
    ctx_->UpdateSubresource(passthrough_tex_, 0, nullptr, gray_1280x480, 1280, 0);
    passthrough_uploaded_seq_ = seq;
    passthrough_auto_black_ = auto_black;
    passthrough_auto_gain_ = auto_gain;
}

void D3D11StereoCompositor::InvalidateTextureCache(ID3D11Texture2D* tex) {
    if (!tex) return;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        if (srv_cache_[i].tex == tex) {
            SafeRelease(srv_cache_[i].srv);
            srv_cache_[i].tex = nullptr;
        }
    }
}

bool D3D11StereoCompositor::Initialize(ID3D11Device* client_device, const HvrOpticsProfile& optics) {
    Shutdown();
    if (!client_device) return false;

    if (timeBeginPeriod(1) == TIMERR_NOERROR) {
        timer_period_active_ = true;
    }

    {
        std::lock_guard<std::mutex> lock(optics_mutex_);
        optics_ = optics;
        measured_fps_.store(optics.refresh_rate_hz);
    }
    device_ = client_device;
    device_->AddRef();
    device_->GetImmediateContext(&ctx_);

    // Squeeze GPU queue latency to 1 frame & elevate VR compositor GPU preemption priority
    IDXGIDevice1* dxgi_dev1 = nullptr;
    if (SUCCEEDED(device_->QueryInterface(IID_PPV_ARGS(&dxgi_dev1))) && dxgi_dev1) {
        dxgi_dev1->SetMaximumFrameLatency(1);
        dxgi_dev1->SetGPUThreadPriority(7);
        dxgi_dev1->Release();
    }

    if (!CompileDistortionShaders()) {
        Shutdown();
        return false;
    }

    if (!CreateOutputTarget()) {
        Shutdown();
        return false;
    }

    next_frame_time_ns_ = GetMonotonicTimeNs();
    presented_frames_.store(0);
    optics_config_path_ = ResolveConfigFile("HVR_OPTICS_PROFILE", "hvr_optics_profile.json");
    last_optics_mtime_ = GetEffectiveConfigStamp(optics_config_path_);
    initialized_ = true;
    HVR_LOG_INFO("Compositor", "Initialized D3D11 stereo distortion compositor (mode=%d, %ux%u @ %.1fHz)",
                 static_cast<int>(output_kind_), out_width_, out_height_, optics_.refresh_rate_hz);
    return true;
}

void D3D11StereoCompositor::Shutdown() {
    initialized_ = false;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        SafeRelease(srv_cache_[i].srv);
        srv_cache_[i].tex = nullptr;
    }

    SafeRelease(msaa_resolve_srv_);
    SafeRelease(msaa_resolve_tex_);
    msaa_resolve_w_ = 0;
    msaa_resolve_h_ = 0;
    msaa_resolve_arr_ = 0;
    msaa_resolve_fmt_ = DXGI_FORMAT_UNKNOWN;

    for (int i = 0; i < 2; ++i) {
        if (atw_snapshot_tex_[i]) InvalidateTextureCache(atw_snapshot_tex_[i]);
        SafeRelease(atw_snapshot_tex_[i]);
        atw_snapshot_w_[i] = 0;
        atw_snapshot_h_[i] = 0;
        atw_snapshot_arr_[i] = 0;
        atw_snapshot_fmt_[i] = DXGI_FORMAT_UNKNOWN;
        atw_snapshot_eyes_[i] = CompositorEyeSubmit{};
    }
    has_atw_snapshot_ = false;

    SafeRelease(passthrough_srv_);
    SafeRelease(passthrough_tex_);
    passthrough_uploaded_seq_ = 0;

    if (frame_latency_waitable_) {
        CloseHandle(frame_latency_waitable_);
        frame_latency_waitable_ = nullptr;
    }
    last_hw_vblank_ns_.store(0);
    last_present_qpc_ns_ = 0;

    SafeRelease(backbuffer_rtv_);
    SafeRelease(offscreen_rt_tex_);
    SafeRelease(swapchain_);
    SafeRelease(vs_);
    SafeRelease(ps_tex2d_);
    SafeRelease(ps_tex2d_array_);
    SafeRelease(cb_params_);
    SafeRelease(sampler_linear_);
    SafeRelease(rs_none_);
    SafeRelease(bs_opaque_);
    SafeRelease(dss_disabled_);
    SafeRelease(ctx_);
    SafeRelease(device_);

    DestroyWindowThread();
    if (timer_period_active_) {
        timeEndPeriod(1);
        timer_period_active_ = false;
    }
    output_kind_ = ActiveCompositorOutput::None;
}

bool D3D11StereoCompositor::CreateWindowOnThread(int x, int y, int w, int h, bool borderless_topmost, const char* title) {
    DestroyWindowThread();
    win_ready_.store(false);
    win_stop_.store(false);
    hwnd_ = nullptr;

    std::string win_title(title ? title : "HUAWEI VR Glass Direct Compositor");
    win_thread_ = std::thread([this, x, y, w, h, borderless_topmost, win_title]() {
        const char* cls_name = "HvrGlassDirectCompositorWnd";
        WNDCLASSEXA wc{};
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = CompositorWndProc;
        wc.hInstance = GetModuleHandleA(nullptr);
        wc.lpszClassName = cls_name;
        wc.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
        RegisterClassExA(&wc);

        DWORD style = borderless_topmost
            ? (WS_POPUP | WS_VISIBLE)
            : (WS_OVERLAPPEDWINDOW | WS_VISIBLE);
        DWORD ex_style = borderless_topmost
            ? (WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)
            : 0;

        RECT rc{0, 0, w, h};
        if (!borderless_topmost) {
            AdjustWindowRectEx(&rc, style, FALSE, ex_style);
        }

        HWND hw = CreateWindowExA(
            ex_style, cls_name, win_title.c_str(), style,
            x, y, rc.right - rc.left, rc.bottom - rc.top,
            nullptr, nullptr, wc.hInstance, nullptr);
        if (hw && borderless_topmost) {
            SetWindowPos(hw, HWND_TOPMOST, x, y, w, h, SWP_SHOWWINDOW | SWP_NOACTIVATE);
        }

        hwnd_.store(hw);
        win_ready_.store(true);

        MSG msg{};
        while (!win_stop_.load()) {
            while (PeekMessageA(&msg, nullptr, 0, 0, PM_REMOVE)) {
                TranslateMessage(&msg);
                DispatchMessageA(&msg);
            }
            if (!win_stop_.load()) {
                MsgWaitForMultipleObjects(0, nullptr, FALSE, 15, QS_ALLINPUT);
            }
        }

        HWND cur = hwnd_.exchange(nullptr);
        if (cur) {
            DestroyWindow(cur);
        }
    });

    for (int i = 0; i < 200 && !win_ready_.load(); ++i) {
        Sleep(2);
    }
    return hwnd_.load() != nullptr;
}

void D3D11StereoCompositor::DestroyWindowThread() {
    win_stop_.store(true);
    HWND cur = hwnd_.load();
    if (cur) {
        PostMessageA(cur, WM_NULL, 0, 0);
    }
    if (win_thread_.joinable()) {
        win_thread_.join();
    }
    hwnd_.store(nullptr);
}

bool D3D11StereoCompositor::CreateOutputTarget() {
    std::string mode = optics_.compositor_mode;
    bool want_headless = (mode == "headless");
    bool want_preview = (mode == "preview");

    DiscoveredDisplay hmd_disp{};
    bool found_hmd = false;
    if (!want_headless && !want_preview) {
        found_hmd = DisplayDiscovery::FindHuaweiVrDisplay(
            hmd_disp, optics_.edid_manufacturer, optics_.edid_product_code, optics_.edid_friendly_name);
    }

    if (found_hmd && hmd_disp.is_attached_to_desktop && hmd_disp.width > 0 && hmd_disp.height > 0) {
        out_width_ = static_cast<uint32_t>(hmd_disp.width);
        out_height_ = static_cast<uint32_t>(hmd_disp.height);
        output_kind_ = ActiveCompositorOutput::DxgiHuaweiHmd;
        HVR_LOG_INFO("Compositor", "Binding directly to HUAWEI VR Glass display '%s' (%s) at (%d,%d) %ux%u@%.1fHz",
                     hmd_disp.friendly_name.c_str(), hmd_disp.gdi_device_name.c_str(),
                     hmd_disp.left, hmd_disp.top, out_width_, out_height_, hmd_disp.refresh_rate_hz);
        if (!CreateWindowOnThread(hmd_disp.left, hmd_disp.top, static_cast<int>(out_width_), static_cast<int>(out_height_),
                                  true, "HUAWEI VR Glass Direct Output")) {
            want_headless = true;
        }
    } else if (!want_headless) {
        out_width_ = optics_.preview_width > 0 ? optics_.preview_width : 1600;
        out_height_ = optics_.preview_height > 0 ? optics_.preview_height : 800;
        output_kind_ = ActiveCompositorOutput::DesktopPreviewWindow;
        HVR_LOG_INFO("Compositor", "HUAWEI VR Glass display not attached; opening Desktop Stereo Distortion Preview (%ux%u)",
                     out_width_, out_height_);
        if (!CreateWindowOnThread(80, 60, static_cast<int>(out_width_), static_cast<int>(out_height_),
                                  false, "HUAWEI VR Glass Direct Compositor [Preview - No SteamVR]")) {
            want_headless = true;
        }
    }

    HWND target_hwnd = hwnd_.load();
    if (!want_headless && target_hwnd) {
        IDXGIDevice* dxgi_dev = nullptr;
        IDXGIAdapter* adapter = nullptr;
        IDXGIFactory2* factory = nullptr;
        if (SUCCEEDED(device_->QueryInterface(IID_PPV_ARGS(&dxgi_dev))) &&
            SUCCEEDED(dxgi_dev->GetAdapter(&adapter)) &&
            SUCCEEDED(adapter->GetParent(IID_PPV_ARGS(&factory)))) {
            DXGI_SWAP_CHAIN_DESC1 scd{};
            scd.Width = out_width_;
            scd.Height = out_height_;
            scd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            scd.SampleDesc.Count = 1;
            scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            scd.BufferCount = 2;
            scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
            scd.Scaling = DXGI_SCALING_STRETCH;
            scd.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
            scd.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;

            HRESULT hr = factory->CreateSwapChainForHwnd(device_, target_hwnd, &scd, nullptr, nullptr, &swapchain_);
            if (FAILED(hr)) {
                scd.Flags = 0;
                hr = factory->CreateSwapChainForHwnd(device_, target_hwnd, &scd, nullptr, nullptr, &swapchain_);
            } else if (swapchain_) {
                IDXGISwapChain2* sc2 = nullptr;
                if (SUCCEEDED(swapchain_->QueryInterface(IID_PPV_ARGS(&sc2))) && sc2) {
                    sc2->SetMaximumFrameLatency(1);
                    frame_latency_waitable_ = sc2->GetFrameLatencyWaitableObject();
                    sc2->Release();
                }
            }
            if (SUCCEEDED(hr) && swapchain_) {
                factory->MakeWindowAssociation(target_hwnd, DXGI_MWA_NO_ALT_ENTER);
                ID3D11Texture2D* bb = nullptr;
                if (SUCCEEDED(swapchain_->GetBuffer(0, IID_PPV_ARGS(&bb))) && bb) {
                    D3D11_RENDER_TARGET_VIEW_DESC rtvd{};
                    rtvd.Format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
                    rtvd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
                    hr = device_->CreateRenderTargetView(bb, &rtvd, &backbuffer_rtv_);
                    bb->Release();
                }
            }
            if (FAILED(hr) || !backbuffer_rtv_) {
                HVR_LOG_WARN("Compositor", "SwapChain creation failed (hr=0x%08X), falling back to headless offscreen RT", hr);
                SafeRelease(swapchain_);
                DestroyWindowThread();
                want_headless = true;
            }
        } else {
            want_headless = true;
        }
        SafeRelease(factory);
        SafeRelease(adapter);
        SafeRelease(dxgi_dev);
    }

    if (want_headless) {
        output_kind_ = ActiveCompositorOutput::HeadlessOffscreen;
        out_width_ = optics_.panel_width > 0 ? optics_.panel_width : 3200;
        out_height_ = optics_.panel_height > 0 ? optics_.panel_height : 1600;

        D3D11_TEXTURE2D_DESC td{};
        td.Width = out_width_;
        td.Height = out_height_;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

        if (FAILED(device_->CreateTexture2D(&td, nullptr, &offscreen_rt_tex_)) ||
            FAILED(device_->CreateRenderTargetView(offscreen_rt_tex_, nullptr, &backbuffer_rtv_))) {
            HVR_LOG_ERROR("Compositor", "Failed to create headless offscreen RenderTarget");
            return false;
        }
    }

    return backbuffer_rtv_ != nullptr;
}

ID3D11ShaderResourceView* D3D11StereoCompositor::GetOrCreateSrv(ID3D11Texture2D* tex, uint32_t array_size) {
    if (!tex) return nullptr;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        if (srv_cache_[i].tex == tex && srv_cache_[i].srv) {
            return srv_cache_[i].srv;
        }
    }

    D3D11_TEXTURE2D_DESC td{};
    tex->GetDesc(&td);

    D3D11_SHADER_RESOURCE_VIEW_DESC srvd{};
    srvd.Format = ToSrvReadableFormat(td.Format);
    if (td.ArraySize > 1 || array_size > 1) {
        srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
        srvd.Texture2DArray.MostDetailedMip = 0;
        srvd.Texture2DArray.MipLevels = 1;
        srvd.Texture2DArray.FirstArraySlice = 0;
        srvd.Texture2DArray.ArraySize = td.ArraySize;
    } else {
        srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        srvd.Texture2D.MostDetailedMip = 0;
        srvd.Texture2D.MipLevels = 1;
    }

    ID3D11ShaderResourceView* srv = nullptr;
    if (FAILED(device_->CreateShaderResourceView(tex, &srvd, &srv))) {
        return nullptr;
    }

    // Store in first free slot (or round-robin evict)
    int slot = -1;
    for (int i = 0; i < kMaxSrvCache; ++i) {
        if (!srv_cache_[i].srv) { slot = i; break; }
    }
    if (slot < 0) {
        slot = next_srv_evict_slot_;
        next_srv_evict_slot_ = (next_srv_evict_slot_ + 1) % kMaxSrvCache;
    }
    SafeRelease(srv_cache_[slot].srv);
    srv_cache_[slot].tex = tex;
    srv_cache_[slot].srv = srv;
    return srv;
}

ID3D11ShaderResourceView* D3D11StereoCompositor::PrepareEyeSrv(
    ID3D11Texture2D* tex, uint32_t array_index, uint32_t array_size, ID3D11Texture2D** out_resolved_tex) {
    if (out_resolved_tex) *out_resolved_tex = nullptr;
    if (!tex) return nullptr;
    D3D11_TEXTURE2D_DESC td{};
    tex->GetDesc(&td);

    if (td.SampleDesc.Count <= 1) {
        if (out_resolved_tex) *out_resolved_tex = tex;
        return GetOrCreateSrv(tex, array_size);
    }

    DXGI_FORMAT resolve_fmt = ToSrvReadableFormat(td.Format);
    uint32_t arr = std::max<uint32_t>(1u, td.ArraySize);
    if (!msaa_resolve_tex_ || !msaa_resolve_srv_ ||
        msaa_resolve_w_ != td.Width || msaa_resolve_h_ != td.Height ||
        msaa_resolve_arr_ != arr || msaa_resolve_fmt_ != resolve_fmt) {
        SafeRelease(msaa_resolve_srv_);
        SafeRelease(msaa_resolve_tex_);

        D3D11_TEXTURE2D_DESC rtd{};
        rtd.Width = td.Width;
        rtd.Height = td.Height;
        rtd.MipLevels = 1;
        rtd.ArraySize = arr;
        rtd.Format = resolve_fmt;
        rtd.SampleDesc.Count = 1;
        rtd.SampleDesc.Quality = 0;
        rtd.Usage = D3D11_USAGE_DEFAULT;
        rtd.BindFlags = D3D11_BIND_SHADER_RESOURCE;

        if (FAILED(device_->CreateTexture2D(&rtd, nullptr, &msaa_resolve_tex_)) || !msaa_resolve_tex_) {
            HVR_LOG_ERROR("Compositor", "Failed to create MSAA resolve texture (%ux%u arr=%u fmt=%d)",
                          td.Width, td.Height, arr, static_cast<int>(resolve_fmt));
            return nullptr;
        }

        D3D11_SHADER_RESOURCE_VIEW_DESC srvd{};
        srvd.Format = resolve_fmt;
        if (arr > 1 || array_size > 1) {
            srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
            srvd.Texture2DArray.MostDetailedMip = 0;
            srvd.Texture2DArray.MipLevels = 1;
            srvd.Texture2DArray.FirstArraySlice = 0;
            srvd.Texture2DArray.ArraySize = arr;
        } else {
            srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            srvd.Texture2D.MostDetailedMip = 0;
            srvd.Texture2D.MipLevels = 1;
        }

        if (FAILED(device_->CreateShaderResourceView(msaa_resolve_tex_, &srvd, &msaa_resolve_srv_)) || !msaa_resolve_srv_) {
            SafeRelease(msaa_resolve_tex_);
            return nullptr;
        }

        msaa_resolve_w_ = td.Width;
        msaa_resolve_h_ = td.Height;
        msaa_resolve_arr_ = arr;
        msaa_resolve_fmt_ = resolve_fmt;
        HVR_LOG_INFO("Compositor", "Allocated %ux MSAA hardware resolve buffer (%ux%u arr=%u)",
                     td.SampleDesc.Count, td.Width, td.Height, arr);
    }

    UINT subres = D3D11CalcSubresource(0, std::min<uint32_t>(array_index, arr - 1), 1);
    ctx_->ResolveSubresource(msaa_resolve_tex_, subres, tex, subres, resolve_fmt);
    if (out_resolved_tex) *out_resolved_tex = msaa_resolve_tex_;
    return msaa_resolve_srv_;
}

} // namespace hvr
