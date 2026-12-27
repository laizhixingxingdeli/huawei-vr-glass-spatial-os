#include "../include/hvr_vr_browser.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <cmath>
#include <cstdio>
#include <cstring>
#include <vector>

using Microsoft::WRL::ComPtr;

int main() {
    std::printf("=== HVR Native Embedded WebView2 VR Browser Live Test (CPU + Zero-Copy D3D11) ===\n");
    void* br = hvr_browser_create(1280, 720, "https://www.bilibili.com", nullptr);
    if (!br) {
        std::printf("[FAIL] hvr_browser_create returned null\n");
        return 1;
    }

    HvrBrowserFrameInfo info{};
    std::vector<uint8_t> buf(1280 * 720 * 4);
    uint64_t last_seq = 0;
    int got_non_black_frames = 0;
    double best_variance = 0.0;

    for (int i = 0; i < 80; ++i) {
        Sleep(100);
        int res = hvr_browser_copy_latest_bgra(br, buf.data(), static_cast<uint32_t>(buf.size()), last_seq, &info);
        if (res == 1 && info.width > 0 && info.height > 0) {
            last_seq = info.frame_sequence;
            double sum = 0.0, sum2 = 0.0;
            size_t count = 0;
            for (size_t p = 0; p + 3 < buf.size(); p += 64) {
                double luma = 0.114 * buf[p] + 0.587 * buf[p + 1] + 0.299 * buf[p + 2];
                sum += luma;
                sum2 += luma * luma;
                count++;
            }
            double mean = (count > 0) ? (sum / count) : 0.0;
            double var = (count > 0) ? (sum2 / count - mean * mean) : 0.0;
            if (var > best_variance) best_variance = var;
            if (mean > 15.0 && var > 50.0) {
                got_non_black_frames++;
                if (got_non_black_frames >= 2) break;
            }
        }
    }

    // Verify Cross-Device D3D11 KeyedMutex Zero-Copy transfer onto a separate simulated Unity D3D11 device!
    bool zero_copy_ok = false;
    uint64_t zc_non_zero = 0;
    int32_t sid = hvr_browser_get_session_id(br);
    void* render_fn = hvr_browser_get_render_event_func();
    if (info.width > 0 && info.height > 0 && sid > 0 && render_fn != nullptr) {
        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        ComPtr<ID3D11Device> unity_dev;
        ComPtr<ID3D11DeviceContext> unity_ctx;
        if (SUCCEEDED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl, 1, D3D11_SDK_VERSION, &unity_dev, nullptr, &unity_ctx)) &&
            unity_dev && unity_ctx) {
            D3D11_TEXTURE2D_DESC td{};
            td.Width = info.width;
            td.Height = info.height;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_TYPELESS;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            ComPtr<ID3D11Texture2D> unity_rt;
            if (SUCCEEDED(unity_dev->CreateTexture2D(&td, nullptr, &unity_rt)) && unity_rt) {
                hvr_browser_set_unity_target_texture(br, unity_rt.Get());
                int32_t active = hvr_browser_is_zero_copy_active(br);
                int32_t blit = 0;
                for (int t = 0; t < 20; ++t) {
                    blit = hvr_browser_blit_to_external_texture_sync(br, unity_rt.Get());
                    if (blit == 1) break;
                    Sleep(20);
                }
                if (active == 1 && blit == 1) {
                    D3D11_TEXTURE2D_DESC sd = td;
                    sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                    sd.Usage = D3D11_USAGE_STAGING;
                    sd.BindFlags = 0;
                    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                    ComPtr<ID3D11Texture2D> verify_stage;
                    if (SUCCEEDED(unity_dev->CreateTexture2D(&sd, nullptr, &verify_stage)) && verify_stage) {
                        unity_ctx->CopyResource(verify_stage.Get(), unity_rt.Get());
                        D3D11_MAPPED_SUBRESOURCE m{};
                        if (SUCCEEDED(unity_ctx->Map(verify_stage.Get(), 0, D3D11_MAP_READ, 0, &m)) && m.pData) {
                            const uint8_t* p = static_cast<const uint8_t*>(m.pData);
                            for (uint32_t y = 0; y < info.height; y += 8) {
                                const uint8_t* row = p + static_cast<size_t>(y) * m.RowPitch;
                                for (uint32_t x = 0; x < info.width * 4u; x += 32) {
                                    if (row[x] > 16) zc_non_zero++;
                                }
                            }
                            unity_ctx->Unmap(verify_stage.Get(), 0);
                        }
                    }
                    zero_copy_ok = (zc_non_zero > 100);
                }
                hvr_browser_set_unity_target_texture(br, nullptr);
            }
        }
    }

    char url[512]{};
    char title[512]{};
    hvr_browser_get_url(br, url, sizeof(url));
    hvr_browser_get_title(br, title, sizeof(title));

    // Verify SendMouseInput & capture pause do not crash
    hvr_browser_send_mouse(br, HVR_MOUSE_MOVE, 0.5f, 0.5f, 0, 0);
    hvr_browser_send_mouse(br, HVR_MOUSE_WHEEL, 0.5f, 0.5f, -120, 0);
    hvr_browser_set_capture_paused(br, 1);
    Sleep(100);
    hvr_browser_set_capture_paused(br, 0);
    Sleep(50);

    std::printf("Ready=%d Frames=%llu Size=%ux%u NonBlack=%d Variance=%.1f ZeroCopyOK=%d GpuNonZero=%llu\n",
                info.is_ready, static_cast<unsigned long long>(info.frame_sequence),
                info.width, info.height, got_non_black_frames, best_variance,
                zero_copy_ok ? 1 : 0, static_cast<unsigned long long>(zc_non_zero));
    std::printf("URL  : %s\n", url);
    std::printf("Title: %s\n", title);

    hvr_browser_destroy(br);

    if (info.is_ready && got_non_black_frames >= 1 && zero_copy_ok && std::strstr(url, "bilibili") != nullptr) {
        std::printf("[PASS] Native Embedded WebView2 renders live Bilibili directly into Zero-Copy D3D11 GPU VRAM!\n");
        return 0;
    }

    std::printf("[FAIL] Did not pass live render + Zero-Copy D3D11 verification.\n");
    return 2;
}
