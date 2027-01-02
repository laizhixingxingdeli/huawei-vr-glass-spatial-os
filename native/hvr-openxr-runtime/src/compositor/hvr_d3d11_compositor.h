#pragma once

#include "../core/hvr_config.h"
#include "../core/hvr_math.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_4.h>

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>

namespace hvr {

struct CompositorEyeSubmit {
    ID3D11Texture2D* texture = nullptr;
    uint32_t array_index = 0;
    uint32_t tex_width = 0;
    uint32_t tex_height = 0;
    uint32_t array_size = 1;
    int32_t rect_x = 0;
    int32_t rect_y = 0;
    int32_t rect_w = 0;
    int32_t rect_h = 0;
    bool valid = false;
    HvrQuat render_orientation{0.0f, 0.0f, 0.0f, 1.0f};
    bool has_render_orientation = false;
};

struct AtwStats {
    bool enabled = true;
    uint64_t late_latched_frames = 0;
    uint64_t reprojected_missed_frames = 0;
    float last_delta_deg = 0.0f;
    float avg_delta_deg = 0.0f;
};

enum class ActiveCompositorOutput : int {
    None = 0,
    HeadlessOffscreen = 1,
    DesktopPreviewWindow = 2,
    DxgiHuaweiHmd = 3
};

// Direct3D 11 90Hz Stereo Optical-Distortion + R/G/B Chromatic Aberration Compositor.
// Replaces SteamVR vrcompositor completely:
// - Accepts Unity Single-Pass-Instanced Texture2DArray (slice 0/1) AND dual Texture2D layers;
// - Automatically targets DISPLAY\HWV0003 (HUAWEIAV03 3200x1600@90Hz), Desktop Preview, or Headless RT;
// - Preserves and restores client ID3D11DeviceContext state cleanly on every xrEndFrame().
class D3D11StereoCompositor {
public:
    D3D11StereoCompositor() = default;
    ~D3D11StereoCompositor();

    D3D11StereoCompositor(const D3D11StereoCompositor&) = delete;
    D3D11StereoCompositor& operator=(const D3D11StereoCompositor&) = delete;

    bool Initialize(ID3D11Device* client_device, const HvrOpticsProfile& optics);
    void Shutdown();

    bool SubmitAndPresent(
        const CompositorEyeSubmit& left_eye,
        const CompositorEyeSubmit& right_eye,
        const HvrQuat* latest_head_orientation = nullptr);

    // Reproject the last GPU-cached stereo frame with the latest 1kHz IMU orientation (zero black flash / missed-frame ATW)
    bool ReprojectLastFrame(const HvrQuat& latest_head_orientation);
    bool ShouldReprojectMissedFrame(int64_t now_ns, int64_t period_ns) const;

    void SetAtwEnabled(bool enabled) { atw_enabled_.store(enabled); }
    bool IsAtwEnabled() const { return atw_enabled_.load(); }
    AtwStats GetAtwStats() const;

    // Exact 3DoF ATW rotation matrix helper: maps current head view rays back into rendered eye frame
    static bool ComputeAtwMatrix(
        const HvrQuat& render_orientation,
        const HvrQuat& latest_orientation,
        float out_row0[4],
        float out_row1[4],
        float out_row2[4],
        float& out_angle_deg);

    // High-precision 90Hz frame pacer returning predicted display time in monotonic ns
    int64_t WaitNextFrame(int64_t& out_predicted_period_ns);

    ActiveCompositorOutput OutputKind() const { return output_kind_; }
    uint32_t OutputWidth() const { return out_width_; }
    uint32_t OutputHeight() const { return out_height_; }
    uint64_t PresentedFrameCount() const { return presented_frames_.load(); }
    float MeasuredCompositorFps() const { return measured_fps_.load(); }
    bool IsInitialized() const { return initialized_; }
    HvrOpticsProfile ActiveOptics() const;
    int ActivePassthroughMode() const;
    void SetPassthroughMode(int mode);
    void UpdatePassthroughFrame(const uint8_t* gray_1280x480, uint64_t seq, float auto_black, float auto_gain);
    void SetHeadHorizonPose(float head_pitch_rad, float head_roll_rad, float mount_pitch_rad);
    bool ConsumeOpticsReloaded() { return optics_reloaded_.exchange(false); }
    void InvalidateTextureCache(ID3D11Texture2D* tex);

    // Standalone shader self-test helper (compiles both Texture2D and Texture2DArray distortion shaders)
    static bool SelfTestCompileShaders(std::string& out_error, int* out_cache_hits = nullptr);

private:
    bool CompileDistortionShaders();
    bool CreateOutputTarget();
    bool CreateWindowOnThread(int x, int y, int w, int h, bool borderless_topmost, const char* title);
    void DestroyWindowThread();
    ID3D11ShaderResourceView* GetOrCreateSrv(ID3D11Texture2D* tex, uint32_t array_size);
    ID3D11ShaderResourceView* PrepareEyeSrv(ID3D11Texture2D* tex, uint32_t array_index, uint32_t array_size, ID3D11Texture2D** out_resolved_tex = nullptr);
    bool SubmitAndPresentInternal(
        const CompositorEyeSubmit& left_eye,
        const CompositorEyeSubmit& right_eye,
        const HvrQuat* latest_head_orientation,
        bool is_reproject);
    void UpdateAtwSnapshot(
        const CompositorEyeSubmit& left_eye,
        ID3D11Texture2D* resolved_left,
        const CompositorEyeSubmit& right_eye,
        ID3D11Texture2D* resolved_right);

    mutable std::mutex optics_mutex_;
    HvrOpticsProfile optics_{};
    ID3D11Device* device_ = nullptr;
    ID3D11DeviceContext* ctx_ = nullptr;

    ActiveCompositorOutput output_kind_ = ActiveCompositorOutput::None;
    uint32_t out_width_ = 1600;
    uint32_t out_height_ = 800;
    bool initialized_ = false;
    bool timer_period_active_ = false;
    std::atomic<uint64_t> presented_frames_{0};
    std::atomic<float> measured_fps_{90.0f};
    int64_t last_present_qpc_ns_ = 0;

    // Win32 compositor window thread
    std::thread win_thread_;
    std::atomic<bool> win_ready_{false};
    std::atomic<bool> win_stop_{false};
    std::atomic<HWND> hwnd_{nullptr};

    // Output swapchain (1-frame ultra-low-latency waitable queue + VBlank phase sync) or headless offscreen RT
    IDXGISwapChain1* swapchain_ = nullptr;
    HANDLE frame_latency_waitable_ = nullptr;
    std::atomic<int64_t> last_hw_vblank_ns_{0};
    ID3D11Texture2D* offscreen_rt_tex_ = nullptr;
    ID3D11RenderTargetView* backbuffer_rtv_ = nullptr;

    // Distortion pipeline objects
    ID3D11VertexShader* vs_ = nullptr;
    ID3D11PixelShader* ps_tex2d_ = nullptr;
    ID3D11PixelShader* ps_tex2d_array_ = nullptr;
    ID3D11Buffer* cb_params_ = nullptr;
    ID3D11SamplerState* sampler_linear_ = nullptr;
    ID3D11RasterizerState* rs_none_ = nullptr;
    ID3D11BlendState* bs_opaque_ = nullptr;
    ID3D11DepthStencilState* dss_disabled_ = nullptr;

    // Small SRV cache keyed by texture pointer
    struct SrvCacheEntry {
        ID3D11Texture2D* tex = nullptr;
        ID3D11ShaderResourceView* srv = nullptr;
    };
    static constexpr int kMaxSrvCache = 16;
    SrvCacheEntry srv_cache_[kMaxSrvCache]{};
    int next_srv_evict_slot_ = 0;

    // Hardware MSAA resolve target (supports 2x/4x MSAA OpenXR swapchains cleanly)
    ID3D11Texture2D* msaa_resolve_tex_ = nullptr;
    ID3D11ShaderResourceView* msaa_resolve_srv_ = nullptr;
    uint32_t msaa_resolve_w_ = 0;
    uint32_t msaa_resolve_h_ = 0;
    uint32_t msaa_resolve_arr_ = 0;
    DXGI_FORMAT msaa_resolve_fmt_ = DXGI_FORMAT_UNKNOWN;

    // Par-CG012 3D Stereo Fisheye Passthrough & Desk Portal GPU texture (1280x480 R8_UNORM)
    ID3D11Texture2D* passthrough_tex_ = nullptr;
    ID3D11ShaderResourceView* passthrough_srv_ = nullptr;
    uint64_t passthrough_uploaded_seq_ = 0;
    float passthrough_auto_black_ = 0.02f;
    float passthrough_auto_gain_ = 1.15f;
    std::atomic<float> head_pitch_rad_{0.0f};
    std::atomic<float> head_roll_rad_{0.0f};
    std::atomic<float> mount_pitch_rad_{0.191986f};
    bool prev_alt_p_down_ = false;

    // 90Hz frame pacer state
    int64_t next_frame_time_ns_ = 0;

    // 3DoF Late-Latching & Missed-Frame Asynchronous Timewarp (ATW) state
    std::atomic<bool> atw_enabled_{true};
    std::atomic<uint64_t> atw_late_latched_frames_{0};
    std::atomic<uint64_t> atw_reprojected_frames_{0};
    std::atomic<float> atw_last_delta_deg_{0.0f};
    std::atomic<float> atw_avg_delta_deg_{0.0f};
    ID3D11Texture2D* atw_snapshot_tex_[2] = {nullptr, nullptr};
    uint32_t atw_snapshot_w_[2] = {0, 0};
    uint32_t atw_snapshot_h_[2] = {0, 0};
    uint32_t atw_snapshot_arr_[2] = {0, 0};
    DXGI_FORMAT atw_snapshot_fmt_[2] = {DXGI_FORMAT_UNKNOWN, DXGI_FORMAT_UNKNOWN};
    CompositorEyeSubmit atw_snapshot_eyes_[2]{};
    bool has_atw_snapshot_ = false;

    // Live hot-reload for optics tuning without restarting app
    std::string optics_config_path_;
    uint64_t last_optics_mtime_ = 0;
    std::atomic<bool> optics_reloaded_{false};
    void CheckHotReloadOptics();
};

} // namespace hvr
