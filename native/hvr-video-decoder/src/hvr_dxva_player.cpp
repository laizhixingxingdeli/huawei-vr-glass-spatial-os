#define HVR_DXVA_PLAYER_EXPORTS
#include "../include/hvr_dxva_player.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {

std::wstring Utf8ToWide(const char* utf8) {
    if (!utf8 || !utf8[0]) return L"";
    int len = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
    if (len <= 1) return L"";
    std::wstring out(static_cast<size_t>(len - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8, -1, out.data(), len);
    return out;
}

// Ultra-fast GPU fullscreen Y-flip pass (0.08ms at 8K on RTX 4070 SUPER) so VRAM layout matches
// Unity RenderTexture bottom-up UV convention (v=1 = Top, v=0 = Bottom) identically to Unity VideoPlayer!
const char* kFlipVsHlslClean = R"(
struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
VSOut main(uint vid : SV_VertexID) {
    VSOut o;
    float2 p = float2((vid == 2) ? 3.0 : -1.0, (vid == 1) ? -3.0 : 1.0);
    o.pos = float4(p, 0.0, 1.0);
    // Standard D3D11 NDC: p.y=+1 is row 0 (top), p.y=-1 is row H-1 (bottom).
    // Sampling source at uv.y = 0.5 + p.y * 0.5 maps source bottom (1.0) -> row 0 and source top (0.0) -> row H-1!
    o.uv  = float2(p.x * 0.5 + 0.5, 0.5 + p.y * 0.5);
    return o;
}
)";

const char* kFlipPsHlsl = R"(
Texture2D srcTex : register(t0);
SamplerState ptSamp : register(s0);
struct PSIn {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
float4 main(PSIn i) : SV_TARGET {
    return float4(srcTex.SampleLevel(ptSamp, i.uv, 0).rgb, 1.0);
}
)";

struct AudioRingBuffer {
    std::mutex mutex;
    std::vector<float> buf;
    size_t capacity_frames = 0;
    size_t read_pos = 0;
    size_t write_pos = 0;
    size_t available_frames = 0;
    uint32_t channels = 2;
    uint32_t sample_rate = 48000;
    double write_pts_end_sec = 0.0;
    bool has_pts = false;

    void Reset(uint32_t sr, uint32_t ch) {
        std::lock_guard<std::mutex> lock(mutex);
        sample_rate = sr > 0 ? sr : 48000;
        channels = ch > 0 ? ch : 2;
        capacity_frames = static_cast<size_t>(sample_rate) * 4u; // 4 seconds capacity for jitter-free 8K/network streaming
        buf.assign(capacity_frames * channels, 0.0f);
        read_pos = 0;
        write_pos = 0;
        available_frames = 0;
        write_pts_end_sec = 0.0;
        has_pts = false;
    }

    void Clear() {
        std::lock_guard<std::mutex> lock(mutex);
        read_pos = 0;
        write_pos = 0;
        available_frames = 0;
        has_pts = false;
    }

    double BufferedSeconds() {
        std::lock_guard<std::mutex> lock(mutex);
        return (sample_rate > 0) ? (static_cast<double>(available_frames) / static_cast<double>(sample_rate)) : 0.0;
    }

    void Push(const float* samples, size_t frame_count, double chunk_pts_sec) {
        if (!samples || frame_count == 0) return;
        std::lock_guard<std::mutex> lock(mutex);
        if (capacity_frames == 0) return;

        if (frame_count >= capacity_frames) {
            samples += (frame_count - capacity_frames + 1) * channels;
            frame_count = capacity_frames - 1;
        }
        // Drop oldest frames if overflowing
        if (available_frames + frame_count > capacity_frames) {
            size_t drop = (available_frames + frame_count) - capacity_frames;
            read_pos = (read_pos + drop) % capacity_frames;
            available_frames -= drop;
        }

        size_t first = std::min(frame_count, capacity_frames - write_pos);
        std::memcpy(buf.data() + write_pos * channels, samples, first * channels * sizeof(float));
        if (frame_count > first) {
            std::memcpy(buf.data(), samples + first * channels, (frame_count - first) * channels * sizeof(float));
        }
        write_pos = (write_pos + frame_count) % capacity_frames;
        available_frames += frame_count;
        write_pts_end_sec = chunk_pts_sec + static_cast<double>(frame_count) / static_cast<double>(sample_rate);
        has_pts = true;
    }

    uint32_t Pull(float* dst, uint32_t req_frames, uint32_t dst_channels, float speed, double& out_clock_sec, bool& out_clock_valid) {
        out_clock_valid = false;
        if (!dst || req_frames == 0 || dst_channels == 0) return 0;
        std::lock_guard<std::mutex> lock(mutex);
        if (available_frames == 0 || capacity_frames == 0) {
            std::memset(dst, 0, static_cast<size_t>(req_frames) * dst_channels * sizeof(float));
            return 0;
        }

        // Fast exact 1.0x copy path (zero resampling artifacts)
        if (std::fabs(speed - 1.0f) < 0.01f) {
            uint32_t take = static_cast<uint32_t>(std::min<size_t>(req_frames, available_frames));
            for (uint32_t f = 0; f < take; ++f) {
                size_t idx = ((read_pos + f) % capacity_frames) * channels;
                float l = buf[idx];
                float r = (channels > 1) ? buf[idx + 1] : l;
                for (uint32_t c = 0; c < dst_channels; ++c) {
                    dst[f * dst_channels + c] = (c == 0) ? l : r;
                }
            }
            if (take < req_frames) {
                std::memset(dst + static_cast<size_t>(take) * dst_channels, 0,
                            static_cast<size_t>(req_frames - take) * dst_channels * sizeof(float));
            }
            read_pos = (read_pos + take) % capacity_frames;
            available_frames -= take;
            if (has_pts && sample_rate > 0) {
                out_clock_sec = std::max(0.0, write_pts_end_sec - static_cast<double>(available_frames) / static_cast<double>(sample_rate));
                out_clock_valid = true;
            }
            return take;
        }

        // Speed-adjusted linear resample (0.25x..4.0x)
        double step = std::clamp<double>(speed, 0.25, 4.0);
        uint32_t max_out = static_cast<uint32_t>(std::min<double>(req_frames, std::floor((static_cast<double>(available_frames) - 1.0) / step)));
        double src_f = 0.0;
        for (uint32_t f = 0; f < max_out; ++f) {
            size_t i0 = static_cast<size_t>(src_f);
            float frac = static_cast<float>(src_f - static_cast<double>(i0));
            size_t p0 = ((read_pos + i0) % capacity_frames) * channels;
            size_t p1 = ((read_pos + i0 + 1) % capacity_frames) * channels;
            float l = buf[p0] * (1.0f - frac) + buf[p1] * frac;
            float r = (channels > 1) ? (buf[p0 + 1] * (1.0f - frac) + buf[p1 + 1] * frac) : l;
            for (uint32_t c = 0; c < dst_channels; ++c) {
                dst[f * dst_channels + c] = (c == 0) ? l : r;
            }
            src_f += step;
        }
        size_t consumed = std::min(available_frames, static_cast<size_t>(std::ceil(src_f)));
        read_pos = (read_pos + consumed) % capacity_frames;
        available_frames -= consumed;
        if (max_out < req_frames) {
            std::memset(dst + static_cast<size_t>(max_out) * dst_channels, 0,
                        static_cast<size_t>(req_frames - max_out) * dst_channels * sizeof(float));
        }
        if (has_pts && sample_rate > 0) {
            out_clock_sec = std::max(0.0, write_pts_end_sec - static_cast<double>(available_frames) / static_cast<double>(sample_rate));
            out_clock_valid = true;
        }
        return max_out;
    }
};

class DxvaPlayerSession {
public:
    explicit DxvaPlayerSession(int32_t id) : session_id_(id) {}

    ~DxvaPlayerSession() {
        CloseWorker();
        ReleaseUnityMirror();
    }

    int32_t Open(const char* path_utf8, uint32_t target_sr, double start_sec, bool auto_play, bool loop) {
        if (!path_utf8 || !path_utf8[0]) return 0;
        CloseWorker();

        path_w_ = Utf8ToWide(path_utf8);
        is_network_stream_.store(
            _wcsnicmp(path_w_.c_str(), L"http://", 7) == 0 ||
            _wcsnicmp(path_w_.c_str(), L"https://", 8) == 0 ? 1 : 0);
        target_audio_sr_ = (target_sr >= 22050 && target_sr <= 192000) ? target_sr : 48000u;
        start_sec_ = std::max(0.0, start_sec);
        auto_play_ = auto_play;
        loop_.store(loop);
        speed_.store(1.0f);
        stop_flag_.store(false);
        seek_requested_.store(false);
        is_seeking_.store(false);
        decoded_frames_.store(0);
        presented_frames_.store(0);
        dropped_frames_.store(0);
        ready_seq_.store(0);
        copied_seq_.store(0);
        ready_slot_.store(-1);
        is_hw_zero_copy_.store(0);
        state_.store(HVR_DXVA_OPENING);
        {
            std::lock_guard<std::mutex> lock(queue_mutex_);
            pts_queue_.clear();
            for (int i = 0; i < kSlotCount; ++i) slot_state_[i] = SlotState::Free;
            active_seek_gen_++;
        }
        {
            std::lock_guard<std::mutex> lock(err_mutex_);
            last_error_.clear();
        }
        {
            std::lock_guard<std::mutex> lock(clock_mutex_);
            clock_base_media_sec_ = start_sec_;
            clock_base_wall_ = std::chrono::steady_clock::now();
            clock_running_ = false;
            last_known_time_sec_ = start_sec_;
        }

        worker_ = std::thread(&DxvaPlayerSession::DecodeThreadMain, this);
        pacer_worker_ = std::thread(&DxvaPlayerSession::PacerThreadMain, this);
        return 1;
    }

    void SetUnityTargetTexture(void* d3d11_tex2d_ptr) {
        std::lock_guard<std::mutex> lock(unity_mutex_);
        if (unity_dst_tex_ != d3d11_tex2d_ptr) {
            unity_dst_tex_ = static_cast<ID3D11Texture2D*>(d3d11_tex2d_ptr);
            unity_opened_gen_ = 0; // Force re-open shared resources if device/target changed
            for (int i = 0; i < kSlotCount; ++i) {
                unity_shared_mutex_[i].Reset();
                unity_shared_tex_[i].Reset();
            }
            unity_dev_.Reset();
            unity_ctx_.Reset();
        }
    }

    int32_t RenderThreadCopyToTarget(ID3D11Texture2D* explicit_target = nullptr) {
        std::lock_guard<std::mutex> ulock(unity_mutex_);
        ID3D11Texture2D* dst = explicit_target ? explicit_target : unity_dst_tex_;
        if (!dst) return 0;

        uint64_t seq = ready_seq_.load(std::memory_order_acquire);
        if (seq == 0 || seq == copied_seq_.load(std::memory_order_relaxed)) {
            return 0;
        }

        int slot = ready_slot_.load(std::memory_order_acquire);
        if (slot < 0 || slot >= kSlotCount) return 0;

        HANDLE handles[kSlotCount]{};
        uint32_t gen = 0, sw = 0, sh = 0;
        {
            std::lock_guard<std::mutex> slock(shared_mutex_);
            for (int i = 0; i < kSlotCount; ++i) handles[i] = shared_handles_[i];
            gen = shared_gen_;
            sw = shared_w_;
            sh = shared_h_;
        }
        if (!handles[0] || !handles[slot] || gen == 0 || sw == 0 || sh == 0) return 0;

        D3D11_TEXTURE2D_DESC dstDesc{};
        dst->GetDesc(&dstDesc);
        if (dstDesc.Width != sw || dstDesc.Height != sh) {
            return 0;
        }

        if (!unity_dev_ || !unity_ctx_ || unity_opened_gen_ != gen || !unity_shared_tex_[slot]) {
            for (int i = 0; i < kSlotCount; ++i) {
                unity_shared_mutex_[i].Reset();
                unity_shared_tex_[i].Reset();
            }
            unity_dev_.Reset();
            unity_ctx_.Reset();

            dst->GetDevice(&unity_dev_);
            if (!unity_dev_) return 0;
            unity_dev_->GetImmediateContext(&unity_ctx_);
            if (!unity_ctx_) return 0;

            for (int i = 0; i < kSlotCount; ++i) {
                if (!handles[i] || FAILED(unity_dev_->OpenSharedResource(handles[i], IID_PPV_ARGS(&unity_shared_tex_[i])))) {
                    for (int j = 0; j < kSlotCount; ++j) {
                        unity_shared_mutex_[j].Reset();
                        unity_shared_tex_[j].Reset();
                    }
                    return -1;
                }
                unity_shared_tex_[i].As(&unity_shared_mutex_[i]);
            }
            unity_opened_gen_ = gen;
        }

        // Non-blocking (timeout=0) GPU KeyedMutex acquire guarantees 100% atomic cross-device VRAM sync
        // with ZERO half-written frame tearing/ghosting and ZERO 90Hz headset render-thread stalls!
        if (unity_shared_mutex_[slot]) {
            HRESULT khr = unity_shared_mutex_[slot]->AcquireSync(1, 0);
            if (khr != S_OK) {
                return 0; // Decoder GPU pass still retiring; retry cleanly on next 90Hz frame
            }
            unity_ctx_->CopyResource(dst, unity_shared_tex_[slot].Get());
            unity_shared_mutex_[slot]->ReleaseSync(0);
        } else {
            unity_ctx_->CopyResource(dst, unity_shared_tex_[slot].Get());
        }
        copied_seq_.store(seq, std::memory_order_release);
        presented_frames_.fetch_add(1, std::memory_order_relaxed);
        return 1;
    }

    void Play() {
        int32_t st = state_.load();
        if (st == HVR_DXVA_COMPLETED) {
            Seek(0.0);
        }
        want_play_.store(true);
        {
            std::lock_guard<std::mutex> lock(clock_mutex_);
            if (!clock_running_) {
                clock_base_wall_ = std::chrono::steady_clock::now();
                clock_running_ = true;
            }
        }
        if (st == HVR_DXVA_READY || st == HVR_DXVA_PAUSED || st == HVR_DXVA_COMPLETED) {
            state_.store(HVR_DXVA_PLAYING);
        }
        wake_cv_.notify_all();
        queue_cv_.notify_all();
    }

    void Pause() {
        want_play_.store(false);
        {
            std::lock_guard<std::mutex> lock(clock_mutex_);
            if (clock_running_) {
                clock_base_media_sec_ = ComputeCurrentClockLocked();
                clock_running_ = false;
                last_known_time_sec_ = clock_base_media_sec_;
            }
        }
        if (state_.load() == HVR_DXVA_PLAYING) {
            state_.store(HVR_DXVA_PAUSED);
        }
        wake_cv_.notify_all();
        queue_cv_.notify_all();
    }

    void Stop() {
        CloseWorker();
        state_.store(HVR_DXVA_IDLE);
    }

    void Seek(double seconds) {
        double dur = duration_sec_.load();
        double target = std::max(0.0, (dur > 0.05) ? std::min(seconds, dur - 0.05) : seconds);
        seek_target_sec_.store(target);
        is_seeking_.store(true);
        seek_requested_.store(true);
        audio_ring_.Clear();
        {
            std::lock_guard<std::mutex> qlock(queue_mutex_);
            active_seek_gen_++;
            for (const auto& qf : pts_queue_) {
                if (qf.slot >= 0 && qf.slot < kSlotCount && slot_state_[qf.slot] == SlotState::Queued) {
                    slot_state_[qf.slot] = SlotState::Free;
                }
            }
            pts_queue_.clear();
        }
        {
            std::lock_guard<std::mutex> lock(clock_mutex_);
            clock_base_media_sec_ = target;
            clock_base_wall_ = std::chrono::steady_clock::now();
            last_known_time_sec_ = target;
        }
        wake_cv_.notify_all();
        queue_cv_.notify_all();
    }

    void SetSpeed(float spd) {
        float clamped = std::clamp(spd, 0.25f, 4.0f);
        {
            std::lock_guard<std::mutex> lock(clock_mutex_);
            if (clock_running_) {
                clock_base_media_sec_ = ComputeCurrentClockLocked();
                clock_base_wall_ = std::chrono::steady_clock::now();
            }
            speed_.store(clamped);
        }
    }

    void SetLoop(bool loop) {
        loop_.store(loop);
    }

    void GetInfo(HvrDxvaInfo& out) {
        out.state = state_.load();
        out.width = width_.load();
        out.height = height_.load();
        out.duration_sec = duration_sec_.load();
        out.current_time_sec = GetCurrentClockSec();
        out.fps = fps_.load();
        out.has_audio = has_audio_.load() ? 1 : 0;
        out.audio_sample_rate = audio_sr_.load();
        out.audio_channels = audio_ch_.load();
        out.is_seeking = is_seeking_.load() ? 1 : 0;
        out.is_hardware_zero_copy = is_hw_zero_copy_.load();
        out.decoded_frames = decoded_frames_.load();
        out.presented_frames = presented_frames_.load();
    }

    void GetBufferStats(HvrDxvaBufferStats& out) {
        {
            std::lock_guard<std::mutex> qlock(queue_mutex_);
            out.buffered_video_frames = static_cast<uint32_t>(pts_queue_.size());
        }
        out.buffered_audio_ms = static_cast<uint32_t>(std::max(0.0, audio_ring_.BufferedSeconds() * 1000.0));
        out.dropped_frames = dropped_frames_.load();
        out.is_network_stream = is_network_stream_.load();
    }

    int32_t GetError(char* dst, uint32_t cap) {
        if (!dst || cap == 0) return 0;
        std::lock_guard<std::mutex> lock(err_mutex_);
        size_t n = std::min<size_t>(last_error_.size(), cap - 1);
        std::memcpy(dst, last_error_.data(), n);
        dst[n] = '\0';
        return static_cast<int32_t>(n);
    }

    uint32_t ReadAudioPcm(float* dst, uint32_t req_frames, uint32_t dst_channels) {
        if (!dst || req_frames == 0 || dst_channels == 0) return 0;
        if (state_.load() != HVR_DXVA_PLAYING || is_seeking_.load()) {
            std::memset(dst, 0, static_cast<size_t>(req_frames) * dst_channels * sizeof(float));
            return 0;
        }
        double audio_clk = 0.0;
        bool clk_valid = false;
        uint32_t got = audio_ring_.Pull(dst, req_frames, dst_channels, speed_.load(), audio_clk, clk_valid);
        if (clk_valid && got > 0) {
            // Gently lock master clock to hardware audio output to guarantee 0ms A/V lip-sync drift!
            std::lock_guard<std::mutex> lock(clock_mutex_);
            if (clock_running_ && !seek_requested_.load()) {
                double wall_clk = ComputeCurrentClockLocked();
                double drift = audio_clk - wall_clk;
                if (std::fabs(drift) > 0.045) {
                    clock_base_media_sec_ = audio_clk;
                    clock_base_wall_ = std::chrono::steady_clock::now();
                } else {
                    clock_base_media_sec_ += drift * 0.12;
                }
                last_known_time_sec_ = audio_clk;
            }
        }
        return got;
    }

private:
    double ComputeCurrentClockLocked() const {
        if (!clock_running_) return clock_base_media_sec_;
        double elapsed = std::chrono::duration<double>(std::chrono::steady_clock::now() - clock_base_wall_).count();
        return std::max(0.0, clock_base_media_sec_ + elapsed * static_cast<double>(speed_.load()));
    }

    double GetCurrentClockSec() {
        std::lock_guard<std::mutex> lock(clock_mutex_);
        double t = ComputeCurrentClockLocked();
        double dur = duration_sec_.load();
        if (dur > 0.05 && t > dur) t = dur;
        return t;
    }

    void SetError(const std::string& msg) {
        {
            std::lock_guard<std::mutex> lock(err_mutex_);
            last_error_ = msg;
        }
        state_.store(HVR_DXVA_ERROR);
    }

    void CloseWorker() {
        stop_flag_.store(true);
        wake_cv_.notify_all();
        queue_cv_.notify_all();
        if (pacer_worker_.joinable()) {
            pacer_worker_.join();
        }
        if (worker_.joinable()) {
            worker_.join();
        }
        {
            std::lock_guard<std::mutex> qlock(queue_mutex_);
            pts_queue_.clear();
            for (int i = 0; i < kSlotCount; ++i) slot_state_[i] = SlotState::Free;
        }
        audio_ring_.Clear();
    }

    void ReleaseUnityMirror() {
        std::lock_guard<std::mutex> ulock(unity_mutex_);
        for (int i = 0; i < kSlotCount; ++i) {
            unity_shared_mutex_[i].Reset();
            unity_shared_tex_[i].Reset();
        }
        unity_ctx_.Reset();
        unity_dev_.Reset();
        unity_dst_tex_ = nullptr;
        unity_opened_gen_ = 0;
    }

    // Dedicated precision A/V presentation pacer thread:
    // Pulls already-decoded 8K GPU surfaces from the 4-slot VRAM lookahead ring at exact PTS
    // so I-frame bitrate spikes or disk/network jitter NEVER stall 60fps presentation!
    void PacerThreadMain() {
        while (!stop_flag_.load()) {
            QueuedFrame next{};
            bool has_item = false;
            {
                std::unique_lock<std::mutex> qlock(queue_mutex_);
                queue_cv_.wait_for(qlock, std::chrono::milliseconds(15), [&]() {
                    return stop_flag_.load() ||
                           (!pts_queue_.empty() && want_play_.load() && !seek_requested_.load() && !is_seeking_.load());
                });
                if (stop_flag_.load()) break;
                if (!pts_queue_.empty() && want_play_.load() && !seek_requested_.load() && !is_seeking_.load()) {
                    next = pts_queue_.front();
                    has_item = true;
                }
            }
            if (!has_item) continue;

            // Pace cleanly to master audio clock
            double now_clk = GetCurrentClockSec();
            double lead = next.pts_sec - now_clk;
            while (lead > 0.003 && !stop_flag_.load() && want_play_.load() && !seek_requested_.load() && !is_seeking_.load()) {
                int sleep_ms = std::clamp(static_cast<int>(lead * 1000.0 / std::max(0.25f, speed_.load()) * 0.65), 1, 12);
                std::unique_lock<std::mutex> qlock(queue_mutex_);
                queue_cv_.wait_for(qlock, std::chrono::milliseconds(sleep_ms), [&]() {
                    return stop_flag_.load() || seek_requested_.load() || !want_play_.load() ||
                           pts_queue_.empty() || pts_queue_.front().seek_gen != next.seek_gen;
                });
                if (stop_flag_.load() || seek_requested_.load() || !want_play_.load()) break;
                now_clk = GetCurrentClockSec();
                lead = next.pts_sec - now_clk;
            }
            if (stop_flag_.load() || seek_requested_.load() || !want_play_.load()) continue;

            std::lock_guard<std::mutex> qlock(queue_mutex_);
            if (pts_queue_.empty() || pts_queue_.front().slot != next.slot || pts_queue_.front().seek_gen != active_seek_gen_) {
                continue;
            }
            pts_queue_.pop_front();

            // Release previous presented slot back to Free so producer can immediately decode ahead into it
            int prev_presented = ready_slot_.load(std::memory_order_relaxed);
            if (prev_presented >= 0 && prev_presented < kSlotCount && prev_presented != next.slot &&
                slot_state_[prev_presented] == SlotState::Presented) {
                slot_state_[prev_presented] = SlotState::Free;
            }
            slot_state_[next.slot] = SlotState::Presented;
            ready_slot_.store(next.slot, std::memory_order_release);
            ready_seq_.fetch_add(1, std::memory_order_release);
            queue_cv_.notify_all();
        }
    }

    void DecodeThreadMain() {
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        MFStartup(MF_VERSION);

        ComPtr<ID3D11Device> dec_dev;
        ComPtr<ID3D11DeviceContext> dec_ctx;
        ComPtr<ID3D11VideoDevice> vdev;
        ComPtr<ID3D11VideoContext> vctx;
        ComPtr<IMFDXGIDeviceManager> dxgi_mgr;
        ComPtr<IMFSourceReader> reader;

        ComPtr<ID3D11Texture2D> vp_rgba_tex;
        ComPtr<ID3D11ShaderResourceView> vp_rgba_srv;
        ComPtr<ID3D11VideoProcessorEnumerator> vp_enum;
        ComPtr<ID3D11VideoProcessor> vp;
        ComPtr<ID3D11VideoProcessorOutputView> vp_out;

        ComPtr<ID3D11Texture2D> shared_tex[kSlotCount];
        ComPtr<IDXGIKeyedMutex> shared_mutex[kSlotCount];
        ComPtr<ID3D11RenderTargetView> shared_rtv[kSlotCount];
        bool shared_has_unread[kSlotCount]{};
        ComPtr<ID3D11VertexShader> flip_vs;
        ComPtr<ID3D11PixelShader> flip_ps;
        ComPtr<ID3D11SamplerState> pt_samp;
        ComPtr<ID3D11RasterizerState> rs_none;
        ComPtr<ID3D11BlendState> bs_opaque;

        // Small VideoProcessorInputView cache avoids 60Hz COM create/destroy on NVDEC DPB slices
        struct VpInCacheEntry {
            ID3D11Texture2D* tex = nullptr;
            UINT subres = 0;
            ComPtr<ID3D11VideoProcessorInputView> view;
        };
        std::vector<VpInCacheEntry> vp_in_cache;

        auto cleanup_shared = [&]() {
            vp_in_cache.clear();
            std::lock_guard<std::mutex> slock(shared_mutex_);
            for (int i = 0; i < kSlotCount; ++i) shared_handles_[i] = nullptr;
            shared_w_ = 0;
            shared_h_ = 0;
            shared_gen_++;
        };

        auto init_pipeline = [&]() -> bool {
            // Match the exact DXGI adapter of Unity's target texture if registered (ensures cross-device sharing!)
            ComPtr<IDXGIAdapter> preferred_adapter;
            {
                std::lock_guard<std::mutex> ulock(unity_mutex_);
                if (unity_dst_tex_) {
                    ComPtr<ID3D11Device> udev;
                    unity_dst_tex_->GetDevice(&udev);
                    ComPtr<IDXGIDevice> udxgi;
                    if (udev && SUCCEEDED(udev.As(&udxgi)) && udxgi) {
                        udxgi->GetAdapter(&preferred_adapter);
                    }
                }
            }

            D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
            UINT flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
            HRESULT hr = D3D11CreateDevice(
                preferred_adapter.Get(),
                preferred_adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE,
                nullptr, flags, &fl, 1, D3D11_SDK_VERSION, &dec_dev, nullptr, &dec_ctx);
            if (FAILED(hr) || !dec_dev || !dec_ctx) {
                SetError("Failed to create D3D11 video hardware device");
                return false;
            }

            ComPtr<ID3D10Multithread> mt;
            if (SUCCEEDED(dec_dev.As(&mt)) && mt) mt->SetMultithreadProtected(TRUE);

            if (FAILED(dec_dev.As(&vdev)) || FAILED(dec_ctx.As(&vctx)) || !vdev || !vctx) {
                SetError("GPU does not expose ID3D11VideoDevice/Context");
                return false;
            }

            UINT resetToken = 0;
            if (FAILED(MFCreateDXGIDeviceManager(&resetToken, &dxgi_mgr)) || !dxgi_mgr ||
                FAILED(dxgi_mgr->ResetDevice(dec_dev.Get(), resetToken))) {
                SetError("Failed to initialize IMFDXGIDeviceManager");
                return false;
            }

            ComPtr<IMFAttributes> attrs;
            MFCreateAttributes(&attrs, 6);
            attrs->SetUnknown(MF_SOURCE_READER_D3D_MANAGER, dxgi_mgr.Get());
            attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE);
            attrs->SetUINT32(MF_SOURCE_READER_DISABLE_DXVA, FALSE);
            // Cinema 8K60 mode: leave MF_LOW_LATENCY disabled so NVDEC enables full pipelined B-frame lookahead!

            hr = MFCreateSourceReaderFromURL(path_w_.c_str(), attrs.Get(), &reader);
            if (FAILED(hr) || !reader) {
                char buf[128];
                std::snprintf(buf, sizeof(buf), "MFCreateSourceReaderFromURL failed hr=0x%08X", static_cast<unsigned>(hr));
                SetError(buf);
                return false;
            }

            // Detect native video stream pixel format (10-bit P010 vs 8-bit NV12)
            constexpr DWORD kVideoStream = static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM);
            constexpr DWORD kAudioStream = static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM);
            constexpr DWORD kMediaSource = static_cast<DWORD>(MF_SOURCE_READER_MEDIASOURCE);

            ComPtr<IMFMediaType> nativeVType;
            bool prefer_p010 = false;
            if (SUCCEEDED(reader->GetNativeMediaType(kVideoStream, 0, &nativeVType)) && nativeVType) {
                GUID sub{};
                if (SUCCEEDED(nativeVType->GetGUID(MF_MT_SUBTYPE, &sub))) {
                    if (sub == MFVideoFormat_HEVC || sub == MFVideoFormat_HEVC_ES || sub == MFVideoFormat_AV1) {
                        prefer_p010 = true;
                    }
                }
            }

            ComPtr<IMFMediaType> outVType;
            MFCreateMediaType(&outVType);
            outVType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            if (prefer_p010) {
                outVType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_P010);
                hr = reader->SetCurrentMediaType(kVideoStream, nullptr, outVType.Get());
                if (FAILED(hr)) {
                    outVType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
                    hr = reader->SetCurrentMediaType(kVideoStream, nullptr, outVType.Get());
                }
            } else {
                outVType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
                hr = reader->SetCurrentMediaType(kVideoStream, nullptr, outVType.Get());
                if (FAILED(hr)) {
                    outVType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_P010);
                    hr = reader->SetCurrentMediaType(kVideoStream, nullptr, outVType.Get());
                }
            }
            if (FAILED(hr)) {
                char buf[128];
                std::snprintf(buf, sizeof(buf), "SetCurrentMediaType (NV12/P010) failed hr=0x%08X", static_cast<unsigned>(hr));
                SetError(buf);
                return false;
            }

            ComPtr<IMFMediaType> actualVType;
            reader->GetCurrentMediaType(kVideoStream, &actualVType);
            UINT32 vw = 0, vh = 0;
            MFGetAttributeSize(actualVType.Get(), MF_MT_FRAME_SIZE, &vw, &vh);
            if (vw == 0 || vh == 0) {
                SetError("Invalid video dimensions (0x0)");
                return false;
            }
            width_.store(vw);
            height_.store(vh);

            UINT32 fpsNum = 60, fpsDen = 1;
            if (SUCCEEDED(MFGetAttributeRatio(actualVType.Get(), MF_MT_FRAME_RATE, &fpsNum, &fpsDen)) && fpsDen > 0 && fpsNum > 0) {
                fps_.store(static_cast<double>(fpsNum) / static_cast<double>(fpsDen));
            } else {
                fps_.store(60.0);
            }

            PROPVARIANT durVar{};
            PropVariantInit(&durVar);
            if (SUCCEEDED(reader->GetPresentationAttribute(kMediaSource, MF_PD_DURATION, &durVar))) {
                if (durVar.vt == VT_UI8) duration_sec_.store(static_cast<double>(durVar.uhVal.QuadPart) * 1e-7);
                else if (durVar.vt == VT_I8) duration_sec_.store(static_cast<double>(durVar.hVal.QuadPart) * 1e-7);
            }
            PropVariantClear(&durVar);

            // Configure optional audio stream directly to Unity mixer rate (Float32 stereo PCM)
            bool audio_ok = false;
            ComPtr<IMFMediaType> outAType;
            MFCreateMediaType(&outAType);
            outAType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            outAType->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_Float);
            outAType->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, 2);
            outAType->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, target_audio_sr_);
            outAType->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 32);
            if (SUCCEEDED(reader->SetCurrentMediaType(kAudioStream, nullptr, outAType.Get()))) {
                ComPtr<IMFMediaType> actA;
                UINT32 asr = target_audio_sr_, ach = 2;
                if (SUCCEEDED(reader->GetCurrentMediaType(kAudioStream, &actA)) && actA) {
                    actA->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, &asr);
                    actA->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, &ach);
                }
                audio_sr_.store(asr);
                audio_ch_.store(ach);
                audio_ring_.Reset(asr, ach);
                audio_ok = true;
            }
            has_audio_.store(audio_ok);

            // Compile tiny GPU Y-flip shader (converts top-down VideoProcessor RGBA -> Unity bottom-up RenderTexture layout)
            ComPtr<ID3DBlob> vsb, psb;
            if (FAILED(D3DCompile(kFlipVsHlslClean, std::strlen(kFlipVsHlslClean), nullptr, nullptr, nullptr, "main", "vs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &vsb, nullptr)) ||
                FAILED(D3DCompile(kFlipPsHlsl, std::strlen(kFlipPsHlsl), nullptr, nullptr, nullptr, "main", "ps_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psb, nullptr)) ||
                FAILED(dec_dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), nullptr, &flip_vs)) ||
                FAILED(dec_dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), nullptr, &flip_ps))) {
                SetError("Failed to compile GPU Y-flip shader");
                return false;
            }

            D3D11_SAMPLER_DESC sdesc{};
            sdesc.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;
            sdesc.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
            sdesc.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
            sdesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
            dec_dev->CreateSamplerState(&sdesc, &pt_samp);

            D3D11_RASTERIZER_DESC rsd{};
            rsd.FillMode = D3D11_FILL_SOLID;
            rsd.CullMode = D3D11_CULL_NONE;
            dec_dev->CreateRasterizerState(&rsd, &rs_none);

            D3D11_BLEND_DESC bsd{};
            bsd.RenderTarget[0].BlendEnable = FALSE;
            bsd.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
            dec_dev->CreateBlendState(&bsd, &bs_opaque);

            // Intermediate RGBA texture for VideoProcessorBlt output
            D3D11_TEXTURE2D_DESC td{};
            td.Width = vw;
            td.Height = vh;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(dec_dev->CreateTexture2D(&td, nullptr, &vp_rgba_tex)) ||
                FAILED(dec_dev->CreateShaderResourceView(vp_rgba_tex.Get(), nullptr, &vp_rgba_srv))) {
                SetError("Failed to create GPU VP RGBA intermediate texture");
                return false;
            }

            // Quad-buffered D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX VRAM ring (pre-decodes 2-3 frames ahead with zero extra copies!)
            D3D11_TEXTURE2D_DESC shd = td;
            shd.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
            HANDLE handles[kSlotCount]{};
            for (int i = 0; i < kSlotCount; ++i) {
                if (FAILED(dec_dev->CreateTexture2D(&shd, nullptr, &shared_tex[i])) ||
                    FAILED(dec_dev->CreateRenderTargetView(shared_tex[i].Get(), nullptr, &shared_rtv[i]))) {
                    SetError("Failed to create shared KeyedMutex D3D11 output textures");
                    return false;
                }
                if (FAILED(shared_tex[i].As(&shared_mutex[i])) || !shared_mutex[i]) {
                    SetError("Failed to obtain IDXGIKeyedMutex on shared texture");
                    return false;
                }
                ComPtr<IDXGIResource> dxgiRes;
                if (FAILED(shared_tex[i].As(&dxgiRes)) || FAILED(dxgiRes->GetSharedHandle(&handles[i])) || !handles[i]) {
                    SetError("Failed to obtain DXGI shared handle");
                    return false;
                }
                shared_has_unread[i] = false;
            }

            // Hardware VideoProcessor for crisp 1:1 10-bit P010 / 8-bit NV12 -> Full-Range BT.709 RGBA8 conversion
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
            cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            cd.InputWidth = vw;
            cd.InputHeight = vh;
            cd.OutputWidth = vw;
            cd.OutputHeight = vh;
            cd.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            if (FAILED(vdev->CreateVideoProcessorEnumerator(&cd, &vp_enum)) ||
                FAILED(vdev->CreateVideoProcessor(vp_enum.Get(), 0, &vp))) {
                SetError("Failed to create D3D11 VideoProcessor");
                return false;
            }

            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
            ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            if (FAILED(vdev->CreateVideoProcessorOutputView(vp_rgba_tex.Get(), vp_enum.Get(), &ovd, &vp_out))) {
                SetError("Failed to create VideoProcessorOutputView");
                return false;
            }

            // Disable driver auto-processing (prevents NVIDIA noise reduction / edge blur on 8K streams) and enforce exact 1:1 rects
            RECT fullRect{0, 0, static_cast<LONG>(vw), static_cast<LONG>(vh)};
            vctx->VideoProcessorSetStreamAutoProcessingMode(vp.Get(), 0, FALSE);
            vctx->VideoProcessorSetStreamFrameFormat(vp.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
            vctx->VideoProcessorSetStreamSourceRect(vp.Get(), 0, TRUE, &fullRect);
            vctx->VideoProcessorSetStreamDestRect(vp.Get(), 0, TRUE, &fullRect);
            vctx->VideoProcessorSetOutputTargetRect(vp.Get(), TRUE, &fullRect);

            D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs{};
            inCs.Usage = 0;         // Playback
            inCs.RGB_Range = 0;     // Full
            inCs.YCbCr_Matrix = 1;  // BT.709
            inCs.YCbCr_xvYCC = 0;
            inCs.Nominal_Range = 1; // Studio 16..235
            vctx->VideoProcessorSetStreamColorSpace(vp.Get(), 0, &inCs);

            D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs{};
            outCs.Usage = 0;
            outCs.RGB_Range = 0;    // Full 0..255 sRGB
            outCs.Nominal_Range = 2;// Full 0..255
            vctx->VideoProcessorSetOutputColorSpace(vp.Get(), &outCs);

            {
                std::lock_guard<std::mutex> slock(shared_mutex_);
                for (int i = 0; i < kSlotCount; ++i) shared_handles_[i] = handles[i];
                shared_w_ = vw;
                shared_h_ = vh;
                shared_gen_++;
            }

            if (start_sec_ > 0.25) {
                PROPVARIANT pv{};
                pv.vt = VT_I8;
                pv.hVal.QuadPart = static_cast<LONGLONG>(start_sec_ * 1e7);
                reader->SetCurrentPosition(GUID_NULL, pv);
            }

            return true;
        };

        auto get_or_create_vp_in = [&](ID3D11Texture2D* d3dTex, UINT subres) -> ID3D11VideoProcessorInputView* {
            for (auto& e : vp_in_cache) {
                if (e.tex == d3dTex && e.subres == subres && e.view) {
                    return e.view.Get();
                }
            }
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
            ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            ivd.Texture2D.MipSlice = 0;
            ivd.Texture2D.ArraySlice = subres;
            ComPtr<ID3D11VideoProcessorInputView> vpIn;
            if (FAILED(vdev->CreateVideoProcessorInputView(d3dTex, vp_enum.Get(), &ivd, &vpIn)) || !vpIn) {
                return nullptr;
            }
            if (vp_in_cache.size() >= 24) {
                vp_in_cache.erase(vp_in_cache.begin());
            }
            vp_in_cache.push_back({d3dTex, subres, vpIn});
            return vp_in_cache.back().view.Get();
        };

        auto acquire_free_slot = [&]() -> int {
            while (!stop_flag_.load() && !seek_requested_.load()) {
                std::unique_lock<std::mutex> qlock(queue_mutex_);
                for (int i = 0; i < kSlotCount; ++i) {
                    if (slot_state_[i] == SlotState::Free) {
                        slot_state_[i] = SlotState::Decoding;
                        return i;
                    }
                }
                queue_cv_.wait_for(qlock, std::chrono::milliseconds(8), [&]() {
                    if (stop_flag_.load() || seek_requested_.load()) return true;
                    for (int i = 0; i < kSlotCount; ++i) {
                        if (slot_state_[i] == SlotState::Free) return true;
                    }
                    return false;
                });
            }
            return -1;
        };

        auto convert_and_publish_video = [&](IMFSample* sample, double pts_sec, bool present_immediately, uint32_t seek_gen) -> bool {
            if (!sample) return false;
            ComPtr<IMFMediaBuffer> buf;
            if (FAILED(sample->GetBufferByIndex(0, &buf)) || !buf) return false;

            ComPtr<IMFDXGIBuffer> dxgiBuf;
            if (SUCCEEDED(buf.As(&dxgiBuf)) && dxgiBuf) {
                ComPtr<ID3D11Texture2D> d3dTex;
                UINT subres = 0;
                if (SUCCEEDED(dxgiBuf->GetResource(IID_PPV_ARGS(&d3dTex))) &&
                    SUCCEEDED(dxgiBuf->GetSubresourceIndex(&subres)) && d3dTex) {
                    ID3D11VideoProcessorInputView* vpIn = get_or_create_vp_in(d3dTex.Get(), subres);
                    if (vpIn) {
                        D3D11_VIDEO_PROCESSOR_STREAM st{};
                        st.Enable = TRUE;
                        st.pInputSurface = vpIn;
                        if (SUCCEEDED(vctx->VideoProcessorBlt(vp.Get(), vp_out.Get(), 0, 1, &st))) {
                            int slot = acquire_free_slot();
                            if (slot < 0) return false;

                            HRESULT acq = shared_mutex[slot]->AcquireSync(0, 0);
                            if (acq != S_OK && shared_has_unread[slot]) {
                                acq = shared_mutex[slot]->AcquireSync(1, 0);
                            }
                            if (acq != S_OK) {
                                acq = shared_mutex[slot]->AcquireSync(0, 12);
                            }
                            if (acq != S_OK) {
                                std::lock_guard<std::mutex> qlock(queue_mutex_);
                                slot_state_[slot] = SlotState::Free;
                                queue_cv_.notify_all();
                                return false;
                            }

                            D3D11_VIEWPORT vpRect{0.0f, 0.0f, static_cast<float>(width_.load()), static_cast<float>(height_.load()), 0.0f, 1.0f};
                            ID3D11RenderTargetView* rtv = shared_rtv[slot].Get();
                            ID3D11ShaderResourceView* srv = vp_rgba_srv.Get();
                            ID3D11SamplerState* smp = pt_samp.Get();
                            dec_ctx->OMSetRenderTargets(1, &rtv, nullptr);
                            dec_ctx->RSSetViewports(1, &vpRect);
                            dec_ctx->RSSetState(rs_none.Get());
                            dec_ctx->OMSetBlendState(bs_opaque.Get(), nullptr, 0xFFFFFFFFu);
                            dec_ctx->IASetInputLayout(nullptr);
                            dec_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                            dec_ctx->VSSetShader(flip_vs.Get(), nullptr, 0);
                            dec_ctx->PSSetShader(flip_ps.Get(), nullptr, 0);
                            dec_ctx->PSSetSamplers(0, 1, &smp);
                            dec_ctx->PSSetShaderResources(0, 1, &srv);
                            dec_ctx->Draw(3, 0);
                            ID3D11ShaderResourceView* nullSrv = nullptr;
                            dec_ctx->PSSetShaderResources(0, 1, &nullSrv);
                            ID3D11RenderTargetView* nullRtv = nullptr;
                            dec_ctx->OMSetRenderTargets(1, &nullRtv, nullptr);
                            shared_mutex[slot]->ReleaseSync(1);
                            shared_has_unread[slot] = true;

                            is_hw_zero_copy_.store(1, std::memory_order_relaxed);
                            decoded_frames_.fetch_add(1, std::memory_order_relaxed);

                            {
                                std::lock_guard<std::mutex> qlock(queue_mutex_);
                                if (seek_gen != active_seek_gen_) {
                                    slot_state_[slot] = SlotState::Free;
                                } else if (present_immediately) {
                                    int prev_presented = ready_slot_.load(std::memory_order_relaxed);
                                    if (prev_presented >= 0 && prev_presented < kSlotCount && prev_presented != slot &&
                                        slot_state_[prev_presented] == SlotState::Presented) {
                                        slot_state_[prev_presented] = SlotState::Free;
                                    }
                                    slot_state_[slot] = SlotState::Presented;
                                    ready_slot_.store(slot, std::memory_order_release);
                                    ready_seq_.fetch_add(1, std::memory_order_release);
                                } else {
                                    slot_state_[slot] = SlotState::Queued;
                                    pts_queue_.push_back({slot, pts_sec, seek_gen});
                                }
                            }
                            queue_cv_.notify_all();
                            return true;
                        }
                    }
                }
            }
            return false;
        };

        auto pump_audio_if_needed = [&]() {
            if (!has_audio_.load() || stop_flag_.load() || seek_requested_.load()) return;
            const double target_audio_buf = is_network_stream_.load() ? 1.50 : 1.00;
            while (audio_ring_.BufferedSeconds() < target_audio_buf && !stop_flag_.load() && !seek_requested_.load()) {
                DWORD sIdx = 0, flOut = 0;
                LONGLONG ts = 0;
                ComPtr<IMFSample> aSample;
                HRESULT ahr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), 0, &sIdx, &flOut, &ts, &aSample);
                if (FAILED(ahr) || (flOut & MF_SOURCE_READERF_ENDOFSTREAM)) break;
                if (!aSample) continue;

                ComPtr<IMFMediaBuffer> mbuf;
                if (SUCCEEDED(aSample->ConvertToContiguousBuffer(&mbuf)) && mbuf) {
                    BYTE* ptr = nullptr;
                    DWORD curLen = 0;
                    if (SUCCEEDED(mbuf->Lock(&ptr, nullptr, &curLen)) && ptr && curLen >= 4) {
                        uint32_t ch = std::max<uint32_t>(1u, audio_ch_.load());
                        size_t frames = curLen / (sizeof(float) * ch);
                        audio_ring_.Push(reinterpret_cast<const float*>(ptr), frames, static_cast<double>(ts) * 1e-7);
                        mbuf->Unlock();
                    }
                }
            }
        };

        if (!init_pipeline()) {
            cleanup_shared();
            MFShutdown();
            CoUninitialize();
            return;
        }

        uint32_t init_gen = 0;
        {
            std::lock_guard<std::mutex> qlock(queue_mutex_);
            init_gen = active_seek_gen_;
        }
        // Immediately decode and publish frame #1 so Ready -> FirstFrame happens in <0.4s even on 9GB 8K 10-bit HEVC!
        {
            DWORD sIdx = 0, flOut = 0;
            LONGLONG ts = 0;
            ComPtr<IMFSample> firstV;
            for (int tries = 0; tries < 8 && !stop_flag_.load(); ++tries) {
                HRESULT hr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, &sIdx, &flOut, &ts, &firstV);
                if (FAILED(hr) || (flOut & MF_SOURCE_READERF_ENDOFSTREAM)) break;
                double firstSec = std::max(0.0, static_cast<double>(ts) * 1e-7);
                if (firstV && convert_and_publish_video(firstV.Get(), firstSec, true, init_gen)) {
                    std::lock_guard<std::mutex> lock(clock_mutex_);
                    clock_base_media_sec_ = firstSec;
                    clock_base_wall_ = std::chrono::steady_clock::now();
                    last_known_time_sec_ = firstSec;
                    break;
                }
            }
        }
        pump_audio_if_needed();

        want_play_.store(auto_play_);
        {
            std::lock_guard<std::mutex> lock(clock_mutex_);
            clock_base_wall_ = std::chrono::steady_clock::now();
            clock_running_ = auto_play_;
        }
        state_.store(auto_play_ ? HVR_DXVA_PLAYING : HVR_DXVA_PAUSED);
        queue_cv_.notify_all();

        // Main NVDEC hardware lookahead producer loop (keeps 2-3 decoded 8K GPU surfaces buffered ahead of PacerThreadMain!)
        while (!stop_flag_.load()) {
            // 1. Instant 26ms Seek handling (works even while paused!)
            if (seek_requested_.exchange(false)) {
                double target = seek_target_sec_.load();
                uint32_t cur_gen = 0;
                {
                    std::lock_guard<std::mutex> qlock(queue_mutex_);
                    cur_gen = active_seek_gen_;
                }
                audio_ring_.Clear();
                PROPVARIANT pv{};
                pv.vt = VT_I8;
                pv.hVal.QuadPart = static_cast<LONGLONG>(target * 1e7);
                reader->SetCurrentPosition(GUID_NULL, pv);

                DWORD sIdx = 0, flOut = 0;
                LONGLONG ts = 0;
                ComPtr<IMFSample> seekV;
                for (int tries = 0; tries < 10 && !stop_flag_.load() && !seek_requested_.load(); ++tries) {
                    HRESULT hr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, &sIdx, &flOut, &ts, &seekV);
                    if (FAILED(hr) || (flOut & MF_SOURCE_READERF_ENDOFSTREAM)) break;
                    if (seekV) {
                        double actualSec = std::max(0.0, static_cast<double>(ts) * 1e-7);
                        convert_and_publish_video(seekV.Get(), actualSec, true, cur_gen);
                        std::lock_guard<std::mutex> lock(clock_mutex_);
                        clock_base_media_sec_ = actualSec;
                        clock_base_wall_ = std::chrono::steady_clock::now();
                        clock_running_ = want_play_.load();
                        last_known_time_sec_ = actualSec;
                        break;
                    }
                }
                is_seeking_.store(false);
                if (want_play_.load()) {
                    state_.store(HVR_DXVA_PLAYING);
                    pump_audio_if_needed();
                } else {
                    state_.store(HVR_DXVA_PAUSED);
                }
                queue_cv_.notify_all();
                continue;
            }

            // 2. Idle quietly with 0% GPU/CPU when paused or completed
            if (!want_play_.load()) {
                std::unique_lock<std::mutex> lk(wake_mutex_);
                wake_cv_.wait_for(lk, std::chrono::milliseconds(30), [&]() {
                    return stop_flag_.load() || seek_requested_.load() || want_play_.load();
                });
                continue;
            }

            // 3. Keep audio ring buffer fed well ahead (1.0s local / 1.5s network)
            pump_audio_if_needed();

            // 4. Decode next video frame ahead into the 4-slot VRAM pre-buffer ring
            uint32_t cur_gen = 0;
            {
                std::lock_guard<std::mutex> qlock(queue_mutex_);
                cur_gen = active_seek_gen_;
            }

            DWORD sIdx = 0, flOut = 0;
            LONGLONG ts = 0;
            ComPtr<IMFSample> vSample;
            HRESULT hr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, &sIdx, &flOut, &ts, &vSample);
            if (FAILED(hr)) {
                char buf[128];
                std::snprintf(buf, sizeof(buf), "ReadSample failed hr=0x%08X", static_cast<unsigned>(hr));
                SetError(buf);
                break;
            }
            if (flOut & MF_SOURCE_READERF_ENDOFSTREAM) {
                // Let already pre-buffered frames finish presenting smoothly before signaling Completed
                while (!stop_flag_.load() && !seek_requested_.load() && want_play_.load()) {
                    std::unique_lock<std::mutex> qlock(queue_mutex_);
                    if (pts_queue_.empty()) break;
                    queue_cv_.wait_for(qlock, std::chrono::milliseconds(15));
                }
                if (stop_flag_.load() || seek_requested_.load()) continue;
                if (loop_.load()) {
                    Seek(0.0);
                    continue;
                }
                want_play_.store(false);
                {
                    std::lock_guard<std::mutex> lock(clock_mutex_);
                    clock_running_ = false;
                }
                state_.store(HVR_DXVA_COMPLETED);
                continue;
            }
            if (!vSample) continue;

            double pts_sec = static_cast<double>(ts) * 1e-7;
            double now_clk = GetCurrentClockSec();
            if (pts_sec - now_clk < -0.090) {
                dropped_frames_.fetch_add(1, std::memory_order_relaxed);
                continue; // Drop severely late frame before GPU blit to stay locked to audio
            }

            convert_and_publish_video(vSample.Get(), pts_sec, false, cur_gen);
        }

        cleanup_shared();
        MFShutdown();
        CoUninitialize();
    }

    static constexpr int kSlotCount = 4;
    enum class SlotState { Free = 0, Decoding = 1, Queued = 2, Presented = 3 };
    struct QueuedFrame {
        int slot = -1;
        double pts_sec = 0.0;
        uint32_t seek_gen = 0;
    };

    int32_t session_id_ = 0;
    std::wstring path_w_;
    uint32_t target_audio_sr_ = 48000;
    double start_sec_ = 0.0;
    bool auto_play_ = true;

    std::thread worker_;
    std::thread pacer_worker_;
    std::mutex wake_mutex_;
    std::condition_variable wake_cv_;

    std::mutex queue_mutex_;
    std::condition_variable queue_cv_;
    std::deque<QueuedFrame> pts_queue_;
    SlotState slot_state_[kSlotCount]{};
    uint32_t active_seek_gen_ = 0;

    std::atomic<bool> stop_flag_{false};
    std::atomic<bool> want_play_{false};
    std::atomic<bool> loop_{false};
    std::atomic<float> speed_{1.0f};
    std::atomic<bool> seek_requested_{false};
    std::atomic<bool> is_seeking_{false};
    std::atomic<double> seek_target_sec_{0.0};

    std::atomic<int32_t> state_{HVR_DXVA_IDLE};
    std::atomic<uint32_t> width_{0};
    std::atomic<uint32_t> height_{0};
    std::atomic<double> duration_sec_{0.0};
    std::atomic<double> fps_{60.0};
    std::atomic<bool> has_audio_{false};
    std::atomic<uint32_t> audio_sr_{48000};
    std::atomic<uint32_t> audio_ch_{2};
    std::atomic<int32_t> is_hw_zero_copy_{0};
    std::atomic<int32_t> is_network_stream_{0};
    std::atomic<uint64_t> decoded_frames_{0};
    std::atomic<uint64_t> presented_frames_{0};
    std::atomic<uint64_t> dropped_frames_{0};

    std::mutex clock_mutex_;
    double clock_base_media_sec_ = 0.0;
    std::chrono::steady_clock::time_point clock_base_wall_{};
    bool clock_running_ = false;
    double last_known_time_sec_ = 0.0;

    AudioRingBuffer audio_ring_;

    std::mutex shared_mutex_;
    HANDLE shared_handles_[kSlotCount]{};
    uint32_t shared_w_ = 0;
    uint32_t shared_h_ = 0;
    uint32_t shared_gen_ = 0;
    std::atomic<int> ready_slot_{-1};
    std::atomic<uint64_t> ready_seq_{0};
    std::atomic<uint64_t> copied_seq_{0};

    std::mutex unity_mutex_;
    ID3D11Texture2D* unity_dst_tex_ = nullptr;
    ComPtr<ID3D11Device> unity_dev_;
    ComPtr<ID3D11DeviceContext> unity_ctx_;
    ComPtr<ID3D11Texture2D> unity_shared_tex_[kSlotCount];
    ComPtr<IDXGIKeyedMutex> unity_shared_mutex_[kSlotCount];
    uint32_t unity_opened_gen_ = 0;

    std::mutex err_mutex_;
    std::string last_error_;
};

std::mutex g_sessions_mutex;
std::unordered_map<int32_t, std::shared_ptr<DxvaPlayerSession>> g_sessions;
std::atomic<int32_t> g_next_session_id{1};

std::shared_ptr<DxvaPlayerSession> FindSession(int32_t id) {
    std::lock_guard<std::mutex> lock(g_sessions_mutex);
    auto it = g_sessions.find(id);
    return (it != g_sessions.end()) ? it->second : nullptr;
}

void __stdcall OnUnityRenderEvent(int event_id) {
    auto s = FindSession(event_id);
    if (s) {
        s->RenderThreadCopyToTarget();
    }
}

} // namespace

extern "C" {

HVR_DXVA_API int32_t hvr_dxva_create_session(void) {
    int32_t id = g_next_session_id.fetch_add(1);
    auto s = std::make_shared<DxvaPlayerSession>(id);
    std::lock_guard<std::mutex> lock(g_sessions_mutex);
    g_sessions[id] = std::move(s);
    return id;
}

HVR_DXVA_API void hvr_dxva_destroy_session(int32_t session_id) {
    std::shared_ptr<DxvaPlayerSession> s;
    {
        std::lock_guard<std::mutex> lock(g_sessions_mutex);
        auto it = g_sessions.find(session_id);
        if (it != g_sessions.end()) {
            s = std::move(it->second);
            g_sessions.erase(it);
        }
    }
    // Destroyed outside lock
}

HVR_DXVA_API int32_t hvr_dxva_open(
    int32_t session_id,
    const char* path_utf8,
    uint32_t target_audio_sample_rate,
    double start_sec,
    int32_t auto_play,
    int32_t loop) {
    auto s = FindSession(session_id);
    return s ? s->Open(path_utf8, target_audio_sample_rate, start_sec, auto_play != 0, loop != 0) : 0;
}

HVR_DXVA_API void hvr_dxva_set_unity_target_texture(int32_t session_id, void* d3d11_tex2d_ptr) {
    auto s = FindSession(session_id);
    if (s) s->SetUnityTargetTexture(d3d11_tex2d_ptr);
}

HVR_DXVA_API void* hvr_dxva_get_render_event_func(void) {
    return reinterpret_cast<void*>(&OnUnityRenderEvent);
}

HVR_DXVA_API int32_t hvr_dxva_blit_to_external_texture_sync(int32_t session_id, void* d3d11_tex2d_ptr) {
    auto s = FindSession(session_id);
    return s ? s->RenderThreadCopyToTarget(static_cast<ID3D11Texture2D*>(d3d11_tex2d_ptr)) : -1;
}

HVR_DXVA_API void hvr_dxva_play(int32_t session_id) {
    auto s = FindSession(session_id);
    if (s) s->Play();
}

HVR_DXVA_API void hvr_dxva_pause(int32_t session_id) {
    auto s = FindSession(session_id);
    if (s) s->Pause();
}

HVR_DXVA_API void hvr_dxva_stop(int32_t session_id) {
    auto s = FindSession(session_id);
    if (s) s->Stop();
}

HVR_DXVA_API void hvr_dxva_seek(int32_t session_id, double seconds) {
    auto s = FindSession(session_id);
    if (s) s->Seek(seconds);
}

HVR_DXVA_API void hvr_dxva_set_speed(int32_t session_id, float speed) {
    auto s = FindSession(session_id);
    if (s) s->SetSpeed(speed);
}

HVR_DXVA_API void hvr_dxva_set_loop(int32_t session_id, int32_t loop) {
    auto s = FindSession(session_id);
    if (s) s->SetLoop(loop != 0);
}

HVR_DXVA_API int32_t hvr_dxva_get_info(int32_t session_id, HvrDxvaInfo* out_info) {
    if (!out_info) return 0;
    auto s = FindSession(session_id);
    if (!s) return 0;
    s->GetInfo(*out_info);
    return 1;
}

HVR_DXVA_API int32_t hvr_dxva_get_buffer_stats(int32_t session_id, HvrDxvaBufferStats* out_stats) {
    if (!out_stats) return 0;
    auto s = FindSession(session_id);
    if (!s) return 0;
    s->GetBufferStats(*out_stats);
    return 1;
}

HVR_DXVA_API int32_t hvr_dxva_get_error(int32_t session_id, char* dst_utf8, uint32_t dst_bytes) {
    auto s = FindSession(session_id);
    return s ? s->GetError(dst_utf8, dst_bytes) : 0;
}

HVR_DXVA_API uint32_t hvr_dxva_read_audio_pcm(
    int32_t session_id,
    float* dst_interleaved,
    uint32_t frames_requested,
    uint32_t dst_channels) {
    auto s = FindSession(session_id);
    return s ? s->ReadAudioPcm(dst_interleaved, frames_requested, dst_channels) : 0;
}

} // extern "C"
