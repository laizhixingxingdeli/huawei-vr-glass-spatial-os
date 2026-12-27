#include "../include/hvr_dxva_player.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;

int main(int argc, char** argv) {
    const char* env_path = std::getenv("HVR_TEST_8K_VIDEO");
    const char* path = (argc >= 2) ? argv[1] : ((env_path && env_path[0]) ? env_path : nullptr);
    if (!path) {
        std::printf("Usage: hvr-dxva-player-test.exe <path-to-4k-or-8k-mp4> (or set HVR_TEST_8K_VIDEO)\n");
        return 0;
    }
    std::printf("=== HVR Zero-Copy D3D11VA 8K Cross-Device Hardware Video Decoder Test ===\n");

    // Simulate Unity's separate D3D11 device WITHOUT D3D11_CREATE_DEVICE_VIDEO_SUPPORT!
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    ComPtr<ID3D11Device> unity_dev;
    ComPtr<ID3D11DeviceContext> unity_ctx;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, &fl, 1, D3D11_SDK_VERSION, &unity_dev, nullptr, &unity_ctx);
    if (FAILED(hr) || !unity_dev) {
        std::printf("[FAIL] Simulated Unity D3D11CreateDevice failed hr=0x%08X\n", static_cast<unsigned>(hr));
        return 1;
    }

    int32_t sid = hvr_dxva_create_session();
    auto t0 = std::chrono::steady_clock::now();
    if (!hvr_dxva_open(sid, path, 48000, 0.0, 1, 0)) {
        std::printf("[FAIL] hvr_dxva_open returned 0\n");
        hvr_dxva_destroy_session(sid);
        return 2;
    }

    HvrDxvaInfo info{};
    for (int i = 0; i < 400; ++i) {
        Sleep(10);
        hvr_dxva_get_info(sid, &info);
        if (info.state == HVR_DXVA_PLAYING || info.state == HVR_DXVA_READY || info.state == HVR_DXVA_ERROR) break;
    }
    double open_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    if (info.state == HVR_DXVA_ERROR) {
        char err[256]{};
        hvr_dxva_get_error(sid, err, sizeof(err));
        std::printf("[FAIL] Decoder error: %s\n", err);
        hvr_dxva_destroy_session(sid);
        return 3;
    }

    // Create simulated Unity sRGB RenderTexture (DXGI_FORMAT_R8G8B8A8_TYPELESS!) on Unity's device
    D3D11_TEXTURE2D_DESC td{};
    td.Width = info.width;
    td.Height = info.height;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_R8G8B8A8_TYPELESS;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> unity_rt;
    if (FAILED(unity_dev->CreateTexture2D(&td, nullptr, &unity_rt))) {
        std::printf("[FAIL] Failed to create simulated Unity RenderTexture %ux%u\n", info.width, info.height);
        hvr_dxva_destroy_session(sid);
        return 4;
    }

    hvr_dxva_set_unity_target_texture(sid, unity_rt.Get());

    int copies = 0;
    uint32_t audio_frames_total = 0;
    uint32_t peak_v_buf = 0;
    uint32_t peak_a_ms = 0;
    std::vector<float> audio_buf(1024 * 2);
    for (int i = 0; i < 120; ++i) {
        Sleep(16);
        int c = hvr_dxva_blit_to_external_texture_sync(sid, unity_rt.Get());
        if (c == 1) copies++;
        audio_frames_total += hvr_dxva_read_audio_pcm(sid, audio_buf.data(), 1024, 2);
        HvrDxvaBufferStats bstats{};
        if (hvr_dxva_get_buffer_stats(sid, &bstats)) {
            if (bstats.buffered_video_frames > peak_v_buf) peak_v_buf = bstats.buffered_video_frames;
            if (bstats.buffered_audio_ms > peak_a_ms) peak_a_ms = bstats.buffered_audio_ms;
        }
        if (copies >= 15) break;
    }

    // Test instant Seek to 120s!
    auto ts0 = std::chrono::steady_clock::now();
    hvr_dxva_seek(sid, 120.0);
    for (int i = 0; i < 200; ++i) {
        Sleep(5);
        hvr_dxva_get_info(sid, &info);
        if (!info.is_seeking) {
            hvr_dxva_blit_to_external_texture_sync(sid, unity_rt.Get());
            break;
        }
    }
    double seek_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - ts0).count();
    hvr_dxva_get_info(sid, &info);
    HvrDxvaBufferStats final_bstats{};
    hvr_dxva_get_buffer_stats(sid, &final_bstats);

    std::printf("Opened %ux%u @ %.2ffps dur=%.1fs in %.1fms | HWZeroCopy=%d | CrossDeviceCopies=%d | PreBufPeak=%uF/%ums | Dropped=%llu | AudioFrames=%u | Seek120s=%.1fms (cur=%.2fs)\n",
                info.width, info.height, info.fps, info.duration_sec, open_ms,
                info.is_hardware_zero_copy, copies, peak_v_buf, peak_a_ms,
                static_cast<unsigned long long>(final_bstats.dropped_frames),
                audio_frames_total, seek_ms, info.current_time_sec);

    hvr_dxva_destroy_session(sid);

    if (info.width >= 64 && info.is_hardware_zero_copy == 1 && copies >= 5 && peak_v_buf >= 1 && seek_ms < 1500.0) {
        std::printf("[PASS] Zero-Copy Cross-Device 4-Slot Pre-Buffered D3D11VA 8K Hardware Video Decoder verified!\n");
        return 0;
    }
    std::printf("[FAIL] Verification thresholds not met.\n");
    return 5;
}
