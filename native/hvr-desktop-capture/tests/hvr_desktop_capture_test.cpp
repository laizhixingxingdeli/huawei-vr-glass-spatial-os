#include "../include/hvr_desktop_capture.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <cstdio>
#include <vector>

using Microsoft::WRL::ComPtr;

int main() {
    std::printf("=== HVR 90Hz DXGI Desktop Capture Self-Test (CPU + Zero-Copy D3D11) ===\n");
    HvrMonitorDesc mons[8]{};
    int32_t count = hvr_cap_enumerate_monitors(mons, 8);
    std::printf("  Detected %d attached desktop monitor(s):\n", count);
    for (int32_t i = 0; i < count; ++i) {
        std::printf("    [%d] %s (%d,%d) %dx%d primary=%d hmd=%d\n",
                    mons[i].index, mons[i].device_name,
                    mons[i].left, mons[i].top, mons[i].width, mons[i].height,
                    mons[i].is_primary, mons[i].is_hmd_display);
    }
    if (count <= 0) {
        std::printf("[FAIL] No monitors found.\n");
        return 1;
    }

    void* cap = hvr_cap_create(-1);
    if (!cap) {
        std::printf("[FAIL] hvr_cap_create(-1) returned NULL.\n");
        return 1;
    }

    HvrDesktopFrameInfo info{};
    bool got_frame = false;
    std::vector<uint8_t> buf;
    for (int i = 0; i < 40; ++i) {
        if (hvr_cap_get_info(cap, &info) && info.width > 0 && info.height > 0) {
            buf.resize(static_cast<size_t>(info.width) * info.height * 4);
            int32_t r = hvr_cap_copy_latest_bgra(cap, buf.data(), static_cast<uint32_t>(buf.size()), 0, &info);
            if (r == 1) {
                got_frame = true;
                break;
            }
        }
        Sleep(25);
    }

    if (!got_frame) {
        hvr_cap_destroy(cap);
        std::printf("[FAIL] Timed out waiting for first DXGI desktop frame.\n");
        return 1;
    }

    uint64_t non_zero = 0;
    for (size_t i = 0; i < buf.size(); i += 64) {
        if (buf[i] != 0) non_zero++;
    }
    std::printf("  Captured live CPU frame: %ux%u seq=%llu cursor=(%d,%d vis=%d) nonZeroSamples=%llu\n",
                info.width, info.height, static_cast<unsigned long long>(info.frame_sequence),
                info.cursor_x, info.cursor_y, info.cursor_visible,
                static_cast<unsigned long long>(non_zero));

    if (info.width == 3200 && info.height == 1600) {
        hvr_cap_destroy(cap);
        std::printf("[FAIL] Accidentally captured HMD display instead of desktop monitor!\n");
        return 1;
    }

    // Verify Cross-Device D3D11 KeyedMutex Zero-Copy VRAM-to-VRAM sharing onto a simulated Unity D3D11 device!
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    ComPtr<ID3D11Device> unity_dev;
    ComPtr<ID3D11DeviceContext> unity_ctx;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl, 1, D3D11_SDK_VERSION, &unity_dev, nullptr, &unity_ctx);
    if (FAILED(hr) || !unity_dev || !unity_ctx) {
        hvr_cap_destroy(cap);
        std::printf("[FAIL] Simulated Unity D3D11CreateDevice failed hr=0x%08X\n", static_cast<unsigned>(hr));
        return 2;
    }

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
    if (FAILED(unity_dev->CreateTexture2D(&td, nullptr, &unity_rt)) || !unity_rt) {
        hvr_cap_destroy(cap);
        std::printf("[FAIL] Failed to create simulated Unity BGRA32 RenderTexture\n");
        return 3;
    }

    int32_t sid = hvr_cap_get_session_id(cap);
    void* render_fn = hvr_cap_get_render_event_func();
    hvr_cap_set_unity_target_texture(cap, unity_rt.Get());
    int32_t zc_active = hvr_cap_is_zero_copy_active(cap);

    int32_t blit_res = 0;
    for (int i = 0; i < 30; ++i) {
        blit_res = hvr_cap_blit_to_external_texture_sync(cap, unity_rt.Get());
        if (blit_res == 1) break;
        Sleep(16);
    }

    // Read back simulated Unity RenderTexture on device #2 to verify non-zero GPU pixels arrived!
    uint64_t zc_non_zero = 0;
    if (blit_res == 1) {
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
                        if (row[x] != 0) zc_non_zero++;
                    }
                }
                unity_ctx->Unmap(verify_stage.Get(), 0);
            }
        }
    }

    hvr_cap_set_unity_target_texture(cap, nullptr);
    hvr_cap_destroy(cap);

    std::printf("  Zero-Copy D3D11 Cross-Device: sid=%d fn=%p active=%d blitRes=%d nonZeroGpuSamples=%llu\n",
                sid, render_fn, zc_active, blit_res, static_cast<unsigned long long>(zc_non_zero));

    if (sid <= 0 || !render_fn || zc_active != 1 || blit_res != 1 || zc_non_zero == 0) {
        std::printf("[FAIL] Zero-Copy D3D11 desktop transfer failed verification.\n");
        return 4;
    }

    std::printf("[PASS] DXGI Desktop Capture Engine (CPU + Zero-Copy D3D11) verified.\n");
    return 0;
}
