#define HVR_DESKTOP_CAPTURE_EXPORTS

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <avrt.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi1_2.h>
#include <shellapi.h>
#include <wrl/client.h>

#include "../include/hvr_desktop_capture.h"

#include <immintrin.h>

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cmath>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {

template <typename T>
void SafeRelease(T*& p) {
    if (p) {
        p->Release();
        p = nullptr;
    }
}

std::string WideToUtf8(const wchar_t* ws) {
    if (!ws || ws[0] == L'\0') return {};
    int need = WideCharToMultiByte(CP_UTF8, 0, ws, -1, nullptr, 0, nullptr, nullptr);
    if (need <= 1) return {};
    std::string out(static_cast<size_t>(need - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, ws, -1, out.data(), need, nullptr, nullptr);
    return out;
}

bool IsHuaweiVrDisplayBounds(int w, int h) {
    return (w == 3200 && h == 1600);
}

// Fast AVX2 256-bit memory copy for high-refresh 2K/4K BGRA32 frame buffers
inline void CopyBytesAvx2(uint8_t* dst, const uint8_t* src, size_t count) {
    size_t i = 0;
    for (; i + 128 <= count; i += 128) {
        __m256i v0 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(src + i));
        __m256i v1 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(src + i + 32));
        __m256i v2 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(src + i + 64));
        __m256i v3 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(src + i + 96));
        _mm256_storeu_si256(reinterpret_cast<__m256i*>(dst + i), v0);
        _mm256_storeu_si256(reinterpret_cast<__m256i*>(dst + i + 32), v1);
        _mm256_storeu_si256(reinterpret_cast<__m256i*>(dst + i + 64), v2);
        _mm256_storeu_si256(reinterpret_cast<__m256i*>(dst + i + 96), v3);
    }
    for (; i + 32 <= count; i += 32) {
        __m256i v = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(src + i));
        _mm256_storeu_si256(reinterpret_cast<__m256i*>(dst + i), v);
    }
    if (i < count) {
        std::memcpy(dst + i, src + i, count - i);
    }
}

// Hardware GPU HDR (scRGB FP16 / HDR10 R10G10B10A2) & arbitrary scaling -> BGRA8 sRGB blit shaders
const char* kHdrConvertVsHlsl = R"(
struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
VSOut main(uint vid : SV_VertexID) {
    VSOut o;
    float2 p = float2((vid == 2) ? 3.0 : -1.0, (vid == 1) ? -3.0 : 1.0);
    o.pos = float4(p, 0.0, 1.0);
    o.uv  = float2(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5);
    return o;
}
)";

const char* kHdrConvertPsHlsl = R"(
cbuffer ConvCB : register(b0) {
    float4 mode_params; // x: 1=scRGB_FP16, 2=PQ_HDR10, 0=SDR_LinearOrSrgb; y: sdrWhiteScale
};
Texture2D srcTex : register(t0);
SamplerState linSamp : register(s0);

struct PSIn {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

float3 LinearToSrgb(float3 c) {
    c = max(c, 0.0);
    return lerp(12.92 * c, 1.055 * pow(c, 1.0 / 2.4) - 0.055, step(0.0031308, c));
}

// Preserves 100% accurate SDR [0..0.85] desktop colors while smoothly rolling off bright HDR highlights (>1.0)
float3 TonemapScRgbHighlightShoulder(float3 lin) {
    lin = max(lin * mode_params.y, 0.0);
    float peak = max(lin.r, max(lin.g, lin.b));
    if (peak <= 0.85) return lin;
    float excess = peak - 0.85;
    float compressed = 0.85 + (0.15 * excess) / (excess + 0.45);
    return lin * (compressed / max(peak, 1e-5));
}

float3 PqToLinear(float3 pq) {
    const float m1 = 0.1593017578125;
    const float m2 = 78.84375;
    const float c1 = 0.8359375;
    const float c2 = 18.8515625;
    const float c3 = 18.6875;
    float3 p = pow(max(pq, 0.0), 1.0 / m2);
    float3 num = max(p - c1, 0.0);
    float3 den = max(c2 - c3 * p, 1e-5);
    // 10000 nits / 203 nits SDR reference white
    return pow(num / den, 1.0 / m1) * (10000.0 / 203.0);
}

float4 main(PSIn i) : SV_TARGET {
    float3 c = srcTex.Sample(linSamp, i.uv).rgb;
    if (mode_params.x > 0.5 && mode_params.x < 1.5) {
        // Windows 11 HDR Desktop Duplication: DXGI_FORMAT_R16G16B16A16_FLOAT (scRGB linear, 1.0 = 80 nits)
        float3 mapped = TonemapScRgbHighlightShoulder(c);
        c = LinearToSrgb(mapped);
    } else if (mode_params.x >= 1.5) {
        // HDR10 PQ R10G10B10A2
        float3 mapped = TonemapScRgbHighlightShoulder(PqToLinear(c));
        c = LinearToSrgb(mapped);
    }
    return float4(saturate(c), 1.0);
}
)";

// Lightweight GPU hardware cursor overlay shader (6 vertices, <0.01ms) for Zero-Copy D3D11 desktop streaming
const char* kCursorOverlayVsHlsl = R"(
cbuffer CurCB : register(b0) {
    float4 rect_norm; // x0, y0, w, h in [0..1] top-down desktop coordinates
};
struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
VSOut main(uint vid : SV_VertexID) {
    float2 q = float2(
        (vid == 1 || vid == 4 || vid == 5) ? 1.0 : 0.0,
        (vid == 2 || vid == 3 || vid == 5) ? 1.0 : 0.0);
    float2 p = rect_norm.xy + q * rect_norm.zw;
    VSOut o;
    o.pos = float4(p.x * 2.0 - 1.0, 1.0 - p.y * 2.0, 0.0, 1.0);
    o.uv  = q;
    return o;
}
)";

const char* kCursorOverlayPsHlsl = R"(
Texture2D curTex : register(t0);
SamplerState ptSamp : register(s0);
struct PSIn {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
float4 main(PSIn i) : SV_TARGET {
    return curTex.SampleLevel(ptSamp, i.uv, 0);
}
)";

bool IsBgraCopyCompatible(DXGI_FORMAT fmt) {
    return fmt == DXGI_FORMAT_B8G8R8A8_UNORM ||
           fmt == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB ||
           fmt == DXGI_FORMAT_B8G8R8A8_TYPELESS;
}

ComPtr<ID3D11Texture2D> ResolveD3D11Tex2D(void* native_ptr) {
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

struct EnumTarget {
    HvrMonitorDesc desc{};
    UINT adapter_idx = 0;
    UINT output_idx = 0;
};

std::vector<EnumTarget> DiscoverAllOutputs() {
    std::vector<EnumTarget> results;
    IDXGIFactory1* factory = nullptr;
    if (FAILED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory))) || !factory) {
        return results;
    }

    int32_t flat_idx = 0;
    for (UINT a = 0;; ++a) {
        IDXGIAdapter1* adapter = nullptr;
        if (factory->EnumAdapters1(a, &adapter) == DXGI_ERROR_NOT_FOUND) break;
        if (!adapter) continue;

        for (UINT o = 0;; ++o) {
            IDXGIOutput* output = nullptr;
            if (adapter->EnumOutputs(o, &output) == DXGI_ERROR_NOT_FOUND) break;
            if (!output) continue;

            DXGI_OUTPUT_DESC od{};
            if (SUCCEEDED(output->GetDesc(&od)) && od.AttachedToDesktop) {
                EnumTarget t{};
                t.adapter_idx = a;
                t.output_idx = o;
                t.desc.index = flat_idx++;
                t.desc.left = od.DesktopCoordinates.left;
                t.desc.top = od.DesktopCoordinates.top;
                t.desc.width = od.DesktopCoordinates.right - od.DesktopCoordinates.left;
                t.desc.height = od.DesktopCoordinates.bottom - od.DesktopCoordinates.top;
                t.desc.is_primary = (t.desc.left == 0 && t.desc.top == 0) ? 1 : 0;
                t.desc.is_hmd_display = IsHuaweiVrDisplayBounds(t.desc.width, t.desc.height) ? 1 : 0;
                std::string name = WideToUtf8(od.DeviceName);
                std::strncpy(t.desc.device_name, name.c_str(), sizeof(t.desc.device_name) - 1);
                t.desc.device_name[sizeof(t.desc.device_name) - 1] = '\0';
                results.push_back(t);
            }
            output->Release();
        }
        adapter->Release();
    }

    factory->Release();
    return results;
}

class DesktopCaptureSession {
public:
    explicit DesktopCaptureSession(int32_t monitor_index, int32_t session_id = 0)
        : session_id_(session_id), requested_monitor_(monitor_index) {}

    ~DesktopCaptureSession() {
        Stop();
        ReleaseUnityMirror();
    }

    int32_t SessionId() const { return session_id_; }

    bool IsZeroCopyActive() const {
        return zero_copy_bound_.load(std::memory_order_relaxed) &&
               !zero_copy_failed_.load(std::memory_order_relaxed);
    }

    void SetUnityTargetTexture(void* d3d11_tex_ptr) {
        std::lock_guard<std::mutex> ulock(unity_mutex_);
        if (unity_dst_ptr_ != d3d11_tex_ptr) {
            unity_dst_ptr_ = d3d11_tex_ptr;
            unity_opened_gen_ = 0;
            unity_shared_mutex_[0].Reset();
            unity_shared_mutex_[1].Reset();
            unity_shared_tex_[0].Reset();
            unity_shared_tex_[1].Reset();
            unity_ctx_.Reset();
            unity_dev_.Reset();
            gpu_copied_seq_.store(0, std::memory_order_relaxed);
            zero_copy_failed_.store(false, std::memory_order_relaxed);
        }
        zero_copy_bound_.store(d3d11_tex_ptr != nullptr, std::memory_order_relaxed);
    }

    void ReleaseUnityMirror() {
        std::lock_guard<std::mutex> ulock(unity_mutex_);
        unity_shared_mutex_[0].Reset();
        unity_shared_mutex_[1].Reset();
        unity_shared_tex_[0].Reset();
        unity_shared_tex_[1].Reset();
        unity_ctx_.Reset();
        unity_dev_.Reset();
        unity_dst_ptr_ = nullptr;
        unity_opened_gen_ = 0;
        zero_copy_bound_.store(false, std::memory_order_relaxed);
    }

    int32_t RenderThreadCopyToTarget(void* explicit_target = nullptr) {
        std::lock_guard<std::mutex> ulock(unity_mutex_);
        void* raw_target = explicit_target ? explicit_target : unity_dst_ptr_;
        if (!raw_target) return 0;

        uint64_t seq = gpu_ready_seq_.load(std::memory_order_acquire);
        if (seq == 0 || seq == gpu_copied_seq_.load(std::memory_order_relaxed)) {
            return 0;
        }
        int slot = ready_slot_.load(std::memory_order_acquire);
        if (slot < 0 || slot > 1) return 0;

        HANDLE h0 = nullptr, h1 = nullptr;
        uint32_t gen = 0, sw = 0, sh = 0;
        {
            std::lock_guard<std::mutex> slock(shared_mutex_);
            h0 = shared_handles_[0];
            h1 = shared_handles_[1];
            gen = shared_gen_;
            sw = shared_w_;
            sh = shared_h_;
        }
        if (!h0 || !h1 || gen == 0 || sw == 0 || sh == 0) return 0;

        ComPtr<ID3D11Texture2D> dst = ResolveD3D11Tex2D(raw_target);
        if (!dst) {
            zero_copy_failed_.store(true, std::memory_order_relaxed);
            return -2;
        }
        D3D11_TEXTURE2D_DESC dstDesc{};
        dst->GetDesc(&dstDesc);
        if (dstDesc.Width != sw || dstDesc.Height != sh) {
            return 0;
        }
        if (!IsBgraCopyCompatible(dstDesc.Format)) {
            zero_copy_failed_.store(true, std::memory_order_relaxed);
            return -2;
        }

        if (!unity_dev_ || !unity_ctx_ || unity_opened_gen_ != gen || !unity_shared_tex_[slot]) {
            unity_shared_mutex_[0].Reset();
            unity_shared_mutex_[1].Reset();
            unity_shared_tex_[0].Reset();
            unity_shared_tex_[1].Reset();
            unity_ctx_.Reset();
            unity_dev_.Reset();

            dst->GetDevice(&unity_dev_);
            if (!unity_dev_) {
                zero_copy_failed_.store(true, std::memory_order_relaxed);
                return -1;
            }
            unity_dev_->GetImmediateContext(&unity_ctx_);
            if (!unity_ctx_) {
                zero_copy_failed_.store(true, std::memory_order_relaxed);
                return -1;
            }

            if (FAILED(unity_dev_->OpenSharedResource(h0, IID_PPV_ARGS(&unity_shared_tex_[0]))) ||
                FAILED(unity_dev_->OpenSharedResource(h1, IID_PPV_ARGS(&unity_shared_tex_[1])))) {
                unity_shared_tex_[0].Reset();
                unity_shared_tex_[1].Reset();
                zero_copy_failed_.store(true, std::memory_order_relaxed);
                return -1;
            }
            unity_shared_tex_[0].As(&unity_shared_mutex_[0]);
            unity_shared_tex_[1].As(&unity_shared_mutex_[1]);
            unity_opened_gen_ = gen;
        }

        if (unity_shared_mutex_[slot]) {
            HRESULT khr = unity_shared_mutex_[slot]->AcquireSync(1, 0);
            if (khr != S_OK) {
                return 0;
            }
            unity_ctx_->CopyResource(dst.Get(), unity_shared_tex_[slot].Get());
            unity_shared_mutex_[slot]->ReleaseSync(0);
        } else {
            unity_ctx_->CopyResource(dst.Get(), unity_shared_tex_[slot].Get());
        }
        gpu_copied_seq_.store(seq, std::memory_order_release);
        return 1;
    }

    bool Start() {
        Stop();
        running_.store(true);
        worker_ = std::thread(&DesktopCaptureSession::CaptureLoop, this);
        return true;
    }

    void Stop() {
        running_.store(false);
        if (worker_.joinable()) {
            worker_.join();
        }
    }

    bool SelectMonitor(int32_t monitor_index) {
        requested_monitor_.store(monitor_index);
        reinit_requested_.store(true);
        return true;
    }

    bool GetInfo(HvrDesktopFrameInfo& out_info) const {
        std::lock_guard<std::mutex> lock(buf_mutex_);
        if (info_.width == 0 || info_.height == 0) return false;
        out_info = info_;
        return true;
    }

    int32_t CopyLatestBgra(
        uint8_t* dst,
        uint32_t dst_cap,
        uint64_t last_seen_seq,
        HvrDesktopFrameInfo* out_info) const {
        std::lock_guard<std::mutex> lock(buf_mutex_);
        if (info_.width == 0 || info_.height == 0 || latest_bgra_.empty()) {
            return 0;
        }
        if (out_info) {
            *out_info = info_;
        }
        if (last_seen_seq != 0 && info_.frame_sequence == last_seen_seq) {
            return 0;
        }
        const uint32_t need = static_cast<uint32_t>(latest_bgra_.size());
        if (!dst || dst_cap < need) {
            return -1;
        }
        CopyBytesAvx2(dst, latest_bgra_.data(), need);
        return 1;
    }

    void InjectMouseMove(float norm_u, float norm_v) const {
        int32_t left = 0, top = 0, w = 0, h = 0;
        {
            std::lock_guard<std::mutex> lock(buf_mutex_);
            left = desktop_rect_left_;
            top = desktop_rect_top_;
            w = desktop_rect_w_;
            h = desktop_rect_h_;
        }
        if (w <= 0 || h <= 0) return;

        float u = std::clamp(norm_u, 0.0f, 1.0f);
        float v = std::clamp(norm_v, 0.0f, 1.0f);
        int px = left + static_cast<int>(u * static_cast<float>(w - 1));
        int py = top + static_cast<int>(v * static_cast<float>(h - 1));

        // DPI-immune absolute virtual-desktop SendInput injection
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw > 1 && vh > 1) {
            INPUT inp{};
            inp.type = INPUT_MOUSE;
            inp.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
            inp.mi.dx = static_cast<LONG>(((static_cast<int64_t>(px - vx) * 65535LL) + (vw - 1) / 2) / (vw - 1));
            inp.mi.dy = static_cast<LONG>(((static_cast<int64_t>(py - vy) * 65535LL) + (vh - 1) / 2) / (vh - 1));
            SendInput(1, &inp, sizeof(INPUT));
        } else {
            SetCursorPos(px, py);
        }
    }

private:
    struct CursorShape {
        std::vector<uint8_t> data;
        DXGI_OUTDUPL_POINTER_SHAPE_INFO info{};
        bool valid = false;
    };

    struct SavedCursorPatch {
        int x = 0, y = 0, w = 0, h = 0;
        std::vector<uint8_t> pixels;
        bool active = false;
    };

    struct GpuConverterState {
        ID3D11VertexShader* vs = nullptr;
        ID3D11PixelShader* ps = nullptr;
        ID3D11SamplerState* samp = nullptr;
        ID3D11Buffer* cb = nullptr;
        ID3D11Texture2D* rt_tex = nullptr;
        ID3D11RenderTargetView* rtv = nullptr;
        ID3D11Texture2D* cached_src = nullptr;
        ID3D11ShaderResourceView* cached_srv = nullptr;
        uint32_t rt_w = 0, rt_h = 0;

        void ReleaseAll() {
            SafeRelease(cached_srv);
            cached_src = nullptr;
            SafeRelease(rtv);
            SafeRelease(rt_tex);
            SafeRelease(cb);
            SafeRelease(samp);
            SafeRelease(ps);
            SafeRelease(vs);
            rt_w = 0;
            rt_h = 0;
        }
    };

    struct GpuZeroCopyState {
        ID3D11Texture2D* clean_desktop = nullptr;
        ID3D11Texture2D* shared_tex[2] = {nullptr, nullptr};
        IDXGIKeyedMutex* shared_mutex[2] = {nullptr, nullptr};
        ID3D11RenderTargetView* shared_rtv[2] = {nullptr, nullptr};
        bool shared_has_unread[2] = {false, false};
        int write_slot = 0;
        uint32_t alloc_w = 0;
        uint32_t alloc_h = 0;

        ID3D11VertexShader* cur_vs = nullptr;
        ID3D11PixelShader* cur_ps = nullptr;
        ID3D11Buffer* cur_cb = nullptr;
        ID3D11SamplerState* cur_samp = nullptr;
        ID3D11BlendState* cur_blend = nullptr;
        ID3D11RasterizerState* cur_rs = nullptr;
        ID3D11Texture2D* cur_tex = nullptr;
        ID3D11ShaderResourceView* cur_srv = nullptr;
        uint32_t cur_w = 0;
        uint32_t cur_h = 0;

        void ReleaseAll() {
            SafeRelease(cur_srv);
            SafeRelease(cur_tex);
            SafeRelease(cur_rs);
            SafeRelease(cur_blend);
            SafeRelease(cur_samp);
            SafeRelease(cur_cb);
            SafeRelease(cur_ps);
            SafeRelease(cur_vs);
            for (int i = 0; i < 2; ++i) {
                SafeRelease(shared_rtv[i]);
                SafeRelease(shared_mutex[i]);
                SafeRelease(shared_tex[i]);
                shared_has_unread[i] = false;
            }
            SafeRelease(clean_desktop);
            alloc_w = 0;
            alloc_h = 0;
            cur_w = 0;
            cur_h = 0;
            write_slot = 0;
        }
    };

    bool EnsureZeroCopyGpu(ID3D11Device* dev, uint32_t w, uint32_t h, GpuZeroCopyState& zc) {
        if (!dev || w == 0 || h == 0) return false;

        if (!zc.cur_vs || !zc.cur_ps) {
            ID3DBlob* vsb = nullptr;
            ID3DBlob* psb = nullptr;
            if (SUCCEEDED(D3DCompile(kCursorOverlayVsHlsl, std::strlen(kCursorOverlayVsHlsl), nullptr, nullptr, nullptr,
                                     "main", "vs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &vsb, nullptr)) &&
                SUCCEEDED(D3DCompile(kCursorOverlayPsHlsl, std::strlen(kCursorOverlayPsHlsl), nullptr, nullptr, nullptr,
                                     "main", "ps_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psb, nullptr))) {
                dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), nullptr, &zc.cur_vs);
                dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), nullptr, &zc.cur_ps);
            }
            SafeRelease(vsb);
            SafeRelease(psb);

            D3D11_BUFFER_DESC cbd{};
            cbd.ByteWidth = 16;
            cbd.Usage = D3D11_USAGE_DYNAMIC;
            cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
            cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
            dev->CreateBuffer(&cbd, nullptr, &zc.cur_cb);

            D3D11_SAMPLER_DESC sd{};
            sd.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;
            sd.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
            sd.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
            sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
            dev->CreateSamplerState(&sd, &zc.cur_samp);

            D3D11_BLEND_DESC bd{};
            bd.RenderTarget[0].BlendEnable = TRUE;
            bd.RenderTarget[0].SrcBlend = D3D11_BLEND_SRC_ALPHA;
            bd.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
            bd.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
            bd.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
            bd.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
            bd.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
            bd.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
            dev->CreateBlendState(&bd, &zc.cur_blend);

            D3D11_RASTERIZER_DESC rsd{};
            rsd.FillMode = D3D11_FILL_SOLID;
            rsd.CullMode = D3D11_CULL_NONE;
            dev->CreateRasterizerState(&rsd, &zc.cur_rs);
        }

        if (zc.clean_desktop && zc.shared_tex[0] && zc.shared_tex[1] && zc.alloc_w == w && zc.alloc_h == h) {
            return true;
        }

        {
            std::lock_guard<std::mutex> slock(shared_mutex_);
            shared_handles_[0] = nullptr;
            shared_handles_[1] = nullptr;
            shared_w_ = 0;
            shared_h_ = 0;
            shared_gen_++;
        }
        for (int i = 0; i < 2; ++i) {
            SafeRelease(zc.shared_rtv[i]);
            SafeRelease(zc.shared_mutex[i]);
            SafeRelease(zc.shared_tex[i]);
            zc.shared_has_unread[i] = false;
        }
        SafeRelease(zc.clean_desktop);
        zc.alloc_w = 0;
        zc.alloc_h = 0;

        D3D11_TEXTURE2D_DESC td{};
        td.Width = w;
        td.Height = h;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        if (FAILED(dev->CreateTexture2D(&td, nullptr, &zc.clean_desktop)) || !zc.clean_desktop) {
            return false;
        }

        D3D11_TEXTURE2D_DESC shd = td;
        shd.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
        HANDLE handles[2] = {nullptr, nullptr};
        for (int i = 0; i < 2; ++i) {
            if (FAILED(dev->CreateTexture2D(&shd, nullptr, &zc.shared_tex[i])) || !zc.shared_tex[i]) return false;
            if (FAILED(dev->CreateRenderTargetView(zc.shared_tex[i], nullptr, &zc.shared_rtv[i])) || !zc.shared_rtv[i]) return false;
            if (FAILED(zc.shared_tex[i]->QueryInterface(IID_PPV_ARGS(&zc.shared_mutex[i]))) || !zc.shared_mutex[i]) return false;
            ComPtr<IDXGIResource> dxgi_res;
            if (FAILED(zc.shared_tex[i]->QueryInterface(IID_PPV_ARGS(&dxgi_res))) ||
                FAILED(dxgi_res->GetSharedHandle(&handles[i])) || !handles[i]) {
                return false;
            }
        }

        zc.alloc_w = w;
        zc.alloc_h = h;
        zc.write_slot = 0;
        {
            std::lock_guard<std::mutex> slock(shared_mutex_);
            shared_handles_[0] = handles[0];
            shared_handles_[1] = handles[1];
            shared_w_ = w;
            shared_h_ = h;
            shared_gen_++;
        }
        return true;
    }

    static void UploadCursorShapeToGpu(ID3D11Device* dev, const CursorShape& shape, GpuZeroCopyState& zc) {
        if (!dev || !shape.valid || shape.data.empty() || shape.info.Width == 0 || shape.info.Height == 0) return;

        const uint32_t sw = shape.info.Width;
        const uint32_t sh = (shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME)
            ? (shape.info.Height / 2u)
            : shape.info.Height;
        if (sw == 0 || sh == 0 || sw > 512 || sh > 512) return;

        std::vector<uint8_t> rgba(static_cast<size_t>(sw) * sh * 4u, 0);
        const uint32_t pitch = shape.info.Pitch;
        const size_t buf_sz = shape.data.size();

        if (shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME) {
            for (uint32_t y = 0; y < sh; ++y) {
                for (uint32_t x = 0; x < sw; ++x) {
                    uint8_t mask_bit = 0x80u >> (x & 7u);
                    size_t and_off = static_cast<size_t>(y) * pitch + (x >> 3u);
                    size_t xor_off = static_cast<size_t>(y + sh) * pitch + (x >> 3u);
                    if (and_off >= buf_sz || xor_off >= buf_sz) continue;
                    bool and_v = (shape.data[and_off] & mask_bit) != 0;
                    bool xor_v = (shape.data[xor_off] & mask_bit) != 0;
                    uint8_t* p = rgba.data() + (static_cast<size_t>(y) * sw + x) * 4u;
                    if (!and_v && !xor_v) {
                        p[0] = 0; p[1] = 0; p[2] = 0; p[3] = 255;
                    } else if (!and_v && xor_v) {
                        p[0] = 255; p[1] = 255; p[2] = 255; p[3] = 255;
                    } else if (and_v && xor_v) {
                        p[0] = 240; p[1] = 250; p[2] = 255; p[3] = 220;
                    }
                }
            }
        } else if (shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR) {
            for (uint32_t y = 0; y < sh; ++y) {
                size_t row_off = static_cast<size_t>(y) * pitch;
                if (row_off + static_cast<size_t>(sw) * 4u > buf_sz) break;
                std::memcpy(rgba.data() + static_cast<size_t>(y) * sw * 4u, shape.data.data() + row_off, static_cast<size_t>(sw) * 4u);
            }
        } else if (shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR) {
            for (uint32_t y = 0; y < sh; ++y) {
                size_t row_off = static_cast<size_t>(y) * pitch;
                if (row_off + static_cast<size_t>(sw) * 4u > buf_sz) break;
                const uint8_t* src_row = shape.data.data() + row_off;
                uint8_t* dst_row = rgba.data() + static_cast<size_t>(y) * sw * 4u;
                for (uint32_t x = 0; x < sw; ++x) {
                    const uint8_t* s = src_row + x * 4u;
                    uint8_t* d = dst_row + x * 4u;
                    if (s[3] != 0) {
                        bool any = (s[0] | s[1] | s[2]) != 0;
                        d[0] = any ? 255 : 0; d[1] = any ? 255 : 0; d[2] = any ? 255 : 0; d[3] = any ? 235 : 0;
                    } else {
                        d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; d[3] = 255;
                    }
                }
            }
        }

        SafeRelease(zc.cur_srv);
        SafeRelease(zc.cur_tex);
        D3D11_TEXTURE2D_DESC ctd{};
        ctd.Width = sw;
        ctd.Height = sh;
        ctd.MipLevels = 1;
        ctd.ArraySize = 1;
        ctd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        ctd.SampleDesc.Count = 1;
        ctd.Usage = D3D11_USAGE_IMMUTABLE;
        ctd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA init{};
        init.pSysMem = rgba.data();
        init.SysMemPitch = sw * 4u;
        if (SUCCEEDED(dev->CreateTexture2D(&ctd, &init, &zc.cur_tex)) && zc.cur_tex) {
            if (SUCCEEDED(dev->CreateShaderResourceView(zc.cur_tex, nullptr, &zc.cur_srv)) && zc.cur_srv) {
                zc.cur_w = sw;
                zc.cur_h = sh;
            }
        }
    }

    bool PublishZeroCopyFrame(
        ID3D11DeviceContext* ctx,
        GpuZeroCopyState& zc,
        uint32_t phys_w,
        uint32_t phys_h,
        bool cur_vis,
        int32_t cur_x,
        int32_t cur_y) {
        if (!ctx || !zc.clean_desktop || !zc.shared_tex[0] || !zc.shared_tex[1]) return false;

        int slot = zc.write_slot;
        HRESULT acq = zc.shared_mutex[slot]->AcquireSync(0, 0);
        if (acq != S_OK && zc.shared_has_unread[slot]) {
            acq = zc.shared_mutex[slot]->AcquireSync(1, 0);
        }
        if (acq != S_OK) {
            int alt = slot ^ 1;
            acq = zc.shared_mutex[alt]->AcquireSync(0, 0);
            if (acq != S_OK && zc.shared_has_unread[alt]) {
                acq = zc.shared_mutex[alt]->AcquireSync(1, 0);
            }
            if (acq == S_OK) {
                slot = alt;
            } else {
                acq = zc.shared_mutex[slot]->AcquireSync(0, 8);
                if (acq != S_OK) return false;
            }
        }

        ctx->CopyResource(zc.shared_tex[slot], zc.clean_desktop);

        if (cur_vis && zc.cur_srv && zc.cur_vs && zc.cur_ps && zc.cur_cb && zc.cur_w > 0 && zc.cur_h > 0) {
            D3D11_MAPPED_SUBRESOURCE cm{};
            if (SUCCEEDED(ctx->Map(zc.cur_cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &cm))) {
                float rect[4] = {
                    static_cast<float>(cur_x) / static_cast<float>(phys_w),
                    static_cast<float>(cur_y) / static_cast<float>(phys_h),
                    static_cast<float>(zc.cur_w) / static_cast<float>(phys_w),
                    static_cast<float>(zc.cur_h) / static_cast<float>(phys_h)
                };
                std::memcpy(cm.pData, rect, sizeof(rect));
                ctx->Unmap(zc.cur_cb, 0);
            }
            D3D11_VIEWPORT vp{0.0f, 0.0f, static_cast<float>(phys_w), static_cast<float>(phys_h), 0.0f, 1.0f};
            ctx->OMSetRenderTargets(1, &zc.shared_rtv[slot], nullptr);
            ctx->RSSetViewports(1, &vp);
            ctx->RSSetState(zc.cur_rs);
            ctx->OMSetBlendState(zc.cur_blend, nullptr, 0xFFFFFFFFu);
            ctx->IASetInputLayout(nullptr);
            ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(zc.cur_vs, nullptr, 0);
            ctx->VSSetConstantBuffers(0, 1, &zc.cur_cb);
            ctx->PSSetShader(zc.cur_ps, nullptr, 0);
            ctx->PSSetSamplers(0, 1, &zc.cur_samp);
            ctx->PSSetShaderResources(0, 1, &zc.cur_srv);
            ctx->Draw(6, 0);
            ID3D11ShaderResourceView* null_srv = nullptr;
            ctx->PSSetShaderResources(0, 1, &null_srv);
            ID3D11RenderTargetView* null_rtv = nullptr;
            ctx->OMSetRenderTargets(1, &null_rtv, nullptr);
            ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFFu);
        }

        zc.shared_mutex[slot]->ReleaseSync(1);
        zc.shared_has_unread[slot] = true;
        ready_slot_.store(slot, std::memory_order_release);
        gpu_ready_seq_.fetch_add(1, std::memory_order_release);
        zc.write_slot = slot ^ 1;
        return true;
    }

    static bool EnsureGpuConverter(ID3D11Device* dev, uint32_t out_w, uint32_t out_h, GpuConverterState& gs) {
        if (!gs.vs || !gs.ps) {
            ID3DBlob* vsb = nullptr;
            ID3DBlob* psb = nullptr;
            if (FAILED(D3DCompile(kHdrConvertVsHlsl, std::strlen(kHdrConvertVsHlsl), nullptr, nullptr, nullptr,
                                  "main", "vs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &vsb, nullptr)) ||
                FAILED(D3DCompile(kHdrConvertPsHlsl, std::strlen(kHdrConvertPsHlsl), nullptr, nullptr, nullptr,
                                  "main", "ps_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psb, nullptr))) {
                SafeRelease(vsb);
                SafeRelease(psb);
                return false;
            }
            HRESULT hr1 = dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), nullptr, &gs.vs);
            HRESULT hr2 = dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), nullptr, &gs.ps);
            SafeRelease(vsb);
            SafeRelease(psb);
            if (FAILED(hr1) || FAILED(hr2)) return false;

            D3D11_SAMPLER_DESC sd{};
            sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
            sd.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
            sd.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
            sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
            sd.MaxLOD = D3D11_FLOAT32_MAX;
            if (FAILED(dev->CreateSamplerState(&sd, &gs.samp))) return false;

            D3D11_BUFFER_DESC cbd{};
            cbd.ByteWidth = 16;
            cbd.Usage = D3D11_USAGE_DYNAMIC;
            cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
            cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
            if (FAILED(dev->CreateBuffer(&cbd, nullptr, &gs.cb))) return false;
        }

        if (!gs.rt_tex || gs.rt_w != out_w || gs.rt_h != out_h) {
            SafeRelease(gs.rtv);
            SafeRelease(gs.rt_tex);
            D3D11_TEXTURE2D_DESC td{};
            td.Width = out_w;
            td.Height = out_h;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET;
            if (FAILED(dev->CreateTexture2D(&td, nullptr, &gs.rt_tex)) ||
                FAILED(dev->CreateRenderTargetView(gs.rt_tex, nullptr, &gs.rtv))) {
                return false;
            }
            gs.rt_w = out_w;
            gs.rt_h = out_h;
        }
        return true;
    }

    static bool ConvertTextureToBgraGpu(
        ID3D11Device* dev,
        ID3D11DeviceContext* ctx,
        ID3D11Texture2D* src_tex,
        const D3D11_TEXTURE2D_DESC& src_desc,
        uint32_t out_w,
        uint32_t out_h,
        GpuConverterState& gs) {
        if (!EnsureGpuConverter(dev, out_w, out_h, gs)) return false;

        if (gs.cached_src != src_tex || !gs.cached_srv) {
            SafeRelease(gs.cached_srv);
            gs.cached_src = nullptr;

            D3D11_SHADER_RESOURCE_VIEW_DESC srvd{};
            srvd.Format = src_desc.Format;
            if (srvd.Format == DXGI_FORMAT_B8G8R8A8_TYPELESS) srvd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            else if (srvd.Format == DXGI_FORMAT_R8G8B8A8_TYPELESS) srvd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            else if (srvd.Format == DXGI_FORMAT_R16G16B16A16_TYPELESS) srvd.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
            else if (srvd.Format == DXGI_FORMAT_R10G10B10A2_TYPELESS) srvd.Format = DXGI_FORMAT_R10G10B10A2_UNORM;
            srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            srvd.Texture2D.MipLevels = 1;
            if (FAILED(dev->CreateShaderResourceView(src_tex, &srvd, &gs.cached_srv))) return false;
            gs.cached_src = src_tex;
        }

        float mode = 0.0f;
        float scale = 1.0f;
        if (src_desc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT ||
            src_desc.Format == DXGI_FORMAT_R16G16B16A16_TYPELESS) {
            mode = 1.0f;
            scale = 0.55f; // Windows scRGB desktop white (typically ~160-200 nits = 2.0-2.5) normalized cleanly to sRGB
        } else if (src_desc.Format == DXGI_FORMAT_R10G10B10A2_UNORM ||
                   src_desc.Format == DXGI_FORMAT_R10G10B10A2_TYPELESS) {
            mode = 2.0f;
            scale = 1.0f;
        }

        D3D11_MAPPED_SUBRESOURCE cb_map{};
        if (SUCCEEDED(ctx->Map(gs.cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &cb_map))) {
            float params[4] = {mode, scale, 0.0f, 0.0f};
            std::memcpy(cb_map.pData, params, sizeof(params));
            ctx->Unmap(gs.cb, 0);
        }

        D3D11_VIEWPORT vp{0.0f, 0.0f, static_cast<float>(out_w), static_cast<float>(out_h), 0.0f, 1.0f};
        ctx->OMSetRenderTargets(1, &gs.rtv, nullptr);
        ctx->RSSetViewports(1, &vp);
        ctx->IASetInputLayout(nullptr);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(gs.vs, nullptr, 0);
        ctx->PSSetShader(gs.ps, nullptr, 0);
        ctx->PSSetConstantBuffers(0, 1, &gs.cb);
        ctx->PSSetSamplers(0, 1, &gs.samp);
        ctx->PSSetShaderResources(0, 1, &gs.cached_srv);
        ctx->Draw(3, 0);

        ID3D11ShaderResourceView* null_srv = nullptr;
        ctx->PSSetShaderResources(0, 1, &null_srv);
        return true;
    }

    static void SaveCursorUnderPatch(
        const uint8_t* bgra, uint32_t width, uint32_t height,
        const CursorShape& shape, int32_t cx, int32_t cy, SavedCursorPatch& patch) {
        patch.active = false;
        if (!shape.valid || shape.info.Width == 0 || shape.info.Height == 0) return;
        const int sh = static_cast<int>(shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME
                                            ? (shape.info.Height / 2)
                                            : shape.info.Height);
        const int sw = static_cast<int>(shape.info.Width);
        int x0 = std::max(0, cx);
        int y0 = std::max(0, cy);
        int x1 = std::min(static_cast<int>(width), cx + sw);
        int y1 = std::min(static_cast<int>(height), cy + sh);
        if (x1 <= x0 || y1 <= y0) return;

        patch.x = x0;
        patch.y = y0;
        patch.w = x1 - x0;
        patch.h = y1 - y0;
        const size_t row_bytes = static_cast<size_t>(patch.w) * 4;
        patch.pixels.resize(row_bytes * static_cast<size_t>(patch.h));
        for (int r = 0; r < patch.h; ++r) {
            const uint8_t* src = bgra + (static_cast<size_t>(y0 + r) * width + static_cast<size_t>(x0)) * 4;
            std::memcpy(patch.pixels.data() + static_cast<size_t>(r) * row_bytes, src, row_bytes);
        }
        patch.active = true;
    }

    static void RestoreCursorUnderPatch(uint8_t* bgra, uint32_t width, uint32_t height, SavedCursorPatch& patch) {
        if (!patch.active) return;
        if (patch.x >= 0 && patch.y >= 0 &&
            patch.x + patch.w <= static_cast<int>(width) &&
            patch.y + patch.h <= static_cast<int>(height)) {
            const size_t row_bytes = static_cast<size_t>(patch.w) * 4;
            for (int r = 0; r < patch.h; ++r) {
                uint8_t* dst = bgra + (static_cast<size_t>(patch.y + r) * width + static_cast<size_t>(patch.x)) * 4;
                std::memcpy(dst, patch.pixels.data() + static_cast<size_t>(r) * row_bytes, row_bytes);
            }
        }
        patch.active = false;
    }

    static void CompositeCursor(
        uint8_t* bgra,
        uint32_t width,
        uint32_t height,
        const CursorShape& shape,
        int32_t cx,
        int32_t cy) {
        if (!shape.valid || shape.data.empty() || shape.info.Width == 0 || shape.info.Height == 0) {
            return;
        }

        const uint32_t sw = shape.info.Width;
        const uint32_t pitch = shape.info.Pitch;
        const size_t buf_sz = shape.data.size();

        if (shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME) {
            const uint32_t sh = shape.info.Height / 2;
            for (uint32_t y = 0; y < sh; ++y) {
                int dy = cy + static_cast<int>(y);
                if (dy < 0 || dy >= static_cast<int>(height)) continue;
                uint8_t* dst_row = bgra + static_cast<size_t>(dy) * width * 4;
                for (uint32_t x = 0; x < sw; ++x) {
                    int dx = cx + static_cast<int>(x);
                    if (dx < 0 || dx >= static_cast<int>(width)) continue;
                    uint8_t mask_bit = 0x80u >> (x & 7u);
                    size_t and_off = static_cast<size_t>(y) * pitch + (x >> 3u);
                    size_t xor_off = static_cast<size_t>(y + sh) * pitch + (x >> 3u);
                    if (and_off >= buf_sz || xor_off >= buf_sz) continue;
                    bool and_v = (shape.data[and_off] & mask_bit) != 0;
                    bool xor_v = (shape.data[xor_off] & mask_bit) != 0;
                    uint8_t* p = dst_row + static_cast<size_t>(dx) * 4;
                    if (!and_v && !xor_v) {
                        p[0] = 0; p[1] = 0; p[2] = 0; p[3] = 255;
                    } else if (!and_v && xor_v) {
                        p[0] = 255; p[1] = 255; p[2] = 255; p[3] = 255;
                    } else if (and_v && xor_v) {
                        p[0] ^= 0xFF; p[1] ^= 0xFF; p[2] ^= 0xFF; p[3] = 255;
                    }
                }
            }
        } else if (shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR) {
            const uint32_t sh = shape.info.Height;
            for (uint32_t y = 0; y < sh; ++y) {
                int dy = cy + static_cast<int>(y);
                if (dy < 0 || dy >= static_cast<int>(height)) continue;
                size_t row_off = static_cast<size_t>(y) * pitch;
                if (row_off + static_cast<size_t>(sw) * 4 > buf_sz) break;
                uint8_t* dst_row = bgra + static_cast<size_t>(dy) * width * 4;
                const uint8_t* src_row = shape.data.data() + row_off;
                for (uint32_t x = 0; x < sw; ++x) {
                    int dx = cx + static_cast<int>(x);
                    if (dx < 0 || dx >= static_cast<int>(width)) continue;
                    const uint8_t* s = src_row + static_cast<size_t>(x) * 4;
                    uint8_t a = s[3];
                    if (a == 0) continue;
                    uint8_t* p = dst_row + static_cast<size_t>(dx) * 4;
                    if (a == 255) {
                        p[0] = s[0]; p[1] = s[1]; p[2] = s[2]; p[3] = 255;
                    } else {
                        uint32_t inv = 255u - a;
                        p[0] = static_cast<uint8_t>((s[0] * a + p[0] * inv) / 255u);
                        p[1] = static_cast<uint8_t>((s[1] * a + p[1] * inv) / 255u);
                        p[2] = static_cast<uint8_t>((s[2] * a + p[2] * inv) / 255u);
                        p[3] = 255;
                    }
                }
            }
        } else if (shape.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR) {
            const uint32_t sh = shape.info.Height;
            for (uint32_t y = 0; y < sh; ++y) {
                int dy = cy + static_cast<int>(y);
                if (dy < 0 || dy >= static_cast<int>(height)) continue;
                size_t row_off = static_cast<size_t>(y) * pitch;
                if (row_off + static_cast<size_t>(sw) * 4 > buf_sz) break;
                uint8_t* dst_row = bgra + static_cast<size_t>(dy) * width * 4;
                const uint8_t* src_row = shape.data.data() + row_off;
                for (uint32_t x = 0; x < sw; ++x) {
                    int dx = cx + static_cast<int>(x);
                    if (dx < 0 || dx >= static_cast<int>(width)) continue;
                    const uint8_t* s = src_row + static_cast<size_t>(x) * 4;
                    uint8_t* p = dst_row + static_cast<size_t>(dx) * 4;
                    if (s[3] != 0) {
                        p[0] ^= s[0]; p[1] ^= s[1]; p[2] ^= s[2]; p[3] = 255;
                    } else {
                        p[0] = s[0]; p[1] = s[1]; p[2] = s[2]; p[3] = 255;
                    }
                }
            }
        }
    }

    bool InitDuplication(
        ID3D11Device*& dev,
        ID3D11DeviceContext*& ctx,
        IDXGIOutputDuplication*& dupl,
        ID3D11Texture2D* staging[2],
        HvrMonitorDesc& active_mon,
        uint32_t& out_phys_w,
        uint32_t& out_phys_h) {
        SafeRelease(staging[0]);
        SafeRelease(staging[1]);
        SafeRelease(dupl);
        SafeRelease(ctx);
        SafeRelease(dev);

        auto targets = DiscoverAllOutputs();
        if (targets.empty()) return false;

        int32_t req = requested_monitor_.load();
        int chosen = -1;
        if (req >= 0) {
            for (size_t i = 0; i < targets.size(); ++i) {
                if (targets[i].desc.index == req) {
                    chosen = static_cast<int>(i);
                    break;
                }
            }
        }
        if (chosen < 0) {
            for (size_t i = 0; i < targets.size(); ++i) {
                if (!targets[i].desc.is_hmd_display && targets[i].desc.is_primary) {
                    chosen = static_cast<int>(i);
                    break;
                }
            }
        }
        if (chosen < 0) {
            for (size_t i = 0; i < targets.size(); ++i) {
                if (!targets[i].desc.is_hmd_display) {
                    chosen = static_cast<int>(i);
                    break;
                }
            }
        }
        if (chosen < 0) chosen = 0;

        const EnumTarget& tgt = targets[static_cast<size_t>(chosen)];
        active_mon = tgt.desc;

        IDXGIFactory1* factory = nullptr;
        IDXGIAdapter1* adapter = nullptr;
        IDXGIOutput* output = nullptr;
        IDXGIOutput1* output1 = nullptr;

        HRESULT hr = CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory));
        if (FAILED(hr) || !factory) return false;

        hr = factory->EnumAdapters1(tgt.adapter_idx, &adapter);
        if (SUCCEEDED(hr) && adapter) {
            D3D_FEATURE_LEVEL fl{};
            hr = D3D11CreateDevice(
                adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0, nullptr, 0,
                D3D11_SDK_VERSION, &dev, &fl, &ctx);
            if (SUCCEEDED(hr) && dev && ctx) {
                hr = adapter->EnumOutputs(tgt.output_idx, &output);
                if (SUCCEEDED(hr) && output) {
                    hr = output->QueryInterface(__uuidof(IDXGIOutput1), reinterpret_cast<void**>(&output1));
                    if (SUCCEEDED(hr) && output1) {
                        hr = output1->DuplicateOutput(dev, &dupl);
                    }
                }
            }
        }

        SafeRelease(output1);
        SafeRelease(output);
        SafeRelease(adapter);
        SafeRelease(factory);

        if (FAILED(hr) || !dupl) {
            SafeRelease(dupl);
            SafeRelease(ctx);
            SafeRelease(dev);
            return false;
        }

        // Use physical ModeDesc resolution (immune to DPI virtualization!)
        DXGI_OUTDUPL_DESC dd{};
        dupl->GetDesc(&dd);
        out_phys_w = dd.ModeDesc.Width > 0 ? dd.ModeDesc.Width : static_cast<uint32_t>(active_mon.width);
        out_phys_h = dd.ModeDesc.Height > 0 ? dd.ModeDesc.Height : static_cast<uint32_t>(active_mon.height);

        D3D11_TEXTURE2D_DESC td{};
        td.Width = out_phys_w;
        td.Height = out_phys_h;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_STAGING;
        td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        for (int s = 0; s < 2; ++s) {
            if (FAILED(dev->CreateTexture2D(&td, nullptr, &staging[s])) || !staging[s]) {
                SafeRelease(staging[0]);
                SafeRelease(staging[1]);
                SafeRelease(dupl);
                SafeRelease(ctx);
                SafeRelease(dev);
                return false;
            }
        }

        {
            std::lock_guard<std::mutex> lock(buf_mutex_);
            desktop_rect_left_ = active_mon.left;
            desktop_rect_top_ = active_mon.top;
            desktop_rect_w_ = active_mon.width;
            desktop_rect_h_ = active_mon.height;
        }

        return true;
    }

    void CaptureLoop() {
        DWORD mmcss_idx = 0;
        HANDLE mmcss_h = AvSetMmThreadCharacteristicsW(L"Games", &mmcss_idx);
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);

        ID3D11Device* dev = nullptr;
        ID3D11DeviceContext* ctx = nullptr;
        IDXGIOutputDuplication* dupl = nullptr;
        ID3D11Texture2D* staging[2] = {nullptr, nullptr};
        GpuConverterState gpu_conv{};
        GpuZeroCopyState zc_gpu{};
        HvrMonitorDesc active_mon{};
        uint32_t phys_w = 0, phys_h = 0;

        CursorShape cursor{};
        SavedCursorPatch saved_patch{};
        int32_t cur_x = 0, cur_y = 0;
        bool cur_vis = false;
        uint64_t seq = 0;

        int staging_write_idx = 0;
        bool staging_valid[2] = {false, false};
        bool has_valid_desktop = false;
        bool has_gpu_desktop = false;
        std::vector<uint8_t> work_bgra;

        auto readback_staging_slot = [&](int slot, bool allow_wait) -> bool {
            if (!staging_valid[slot] || !staging[slot]) return false;
            D3D11_MAPPED_SUBRESOURCE mapped{};
            UINT map_flags = allow_wait ? 0u : D3D11_MAP_FLAG_DO_NOT_WAIT;
            HRESULT mhr = ctx->Map(staging[slot], 0, D3D11_MAP_READ, map_flags, &mapped);
            if (mhr == DXGI_ERROR_WAS_STILL_DRAWING) {
                return false;
            }
            if (FAILED(mhr) || !mapped.pData) {
                return false;
            }

            saved_patch.active = false; // Full desktop buffer is being refreshed cleanly
            const uint32_t row_bytes = phys_w * 4u;
            if (mapped.RowPitch == row_bytes) {
                CopyBytesAvx2(work_bgra.data(), static_cast<const uint8_t*>(mapped.pData),
                              static_cast<size_t>(row_bytes) * phys_h);
            } else {
                const uint8_t* src = static_cast<const uint8_t*>(mapped.pData);
                for (uint32_t y = 0; y < phys_h; ++y) {
                    CopyBytesAvx2(work_bgra.data() + static_cast<size_t>(y) * row_bytes,
                                  src + static_cast<size_t>(y) * mapped.RowPitch,
                                  row_bytes);
                }
            }
            ctx->Unmap(staging[slot], 0);
            staging_valid[slot] = false;
            has_valid_desktop = true;
            return true;
        };

        while (running_.load()) {
            if (!dupl || reinit_requested_.exchange(false)) {
                zc_gpu.ReleaseAll();
                gpu_conv.ReleaseAll();
                cursor.valid = false;
                saved_patch.active = false;
                staging_valid[0] = false;
                staging_valid[1] = false;
                staging_write_idx = 0;
                has_valid_desktop = false;
                has_gpu_desktop = false;

                if (!InitDuplication(dev, ctx, dupl, staging, active_mon, phys_w, phys_h)) {
                    std::this_thread::sleep_for(std::chrono::milliseconds(150));
                    continue;
                }
                const size_t bytes = static_cast<size_t>(phys_w) * phys_h * 4u;
                work_bgra.assign(bytes, 0);
            }

            IDXGIResource* res = nullptr;
            DXGI_OUTDUPL_FRAME_INFO fi{};
            HRESULT hr = dupl->AcquireNextFrame(8, &fi, &res);

            if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
                // Drain any pending async GPU staging slot while desktop is momentarily idle
                int pending_slot = staging_write_idx ^ 1;
                if (staging_valid[pending_slot] && readback_staging_slot(pending_slot, false)) {
                    if (cur_vis && cursor.valid) {
                        SaveCursorUnderPatch(work_bgra.data(), phys_w, phys_h, cursor, cur_x, cur_y, saved_patch);
                        CompositeCursor(work_bgra.data(), phys_w, phys_h, cursor, cur_x, cur_y);
                    }
                    ++seq;
                    std::lock_guard<std::mutex> lock(buf_mutex_);
                    if (latest_bgra_.size() != work_bgra.size()) latest_bgra_.resize(work_bgra.size());
                    CopyBytesAvx2(latest_bgra_.data(), work_bgra.data(), work_bgra.size());
                    info_.width = phys_w;
                    info_.height = phys_h;
                    info_.stride_bytes = phys_w * 4u;
                    info_.frame_sequence = seq;
                    info_.cursor_x = cur_x;
                    info_.cursor_y = cur_y;
                    info_.cursor_visible = cur_vis ? 1 : 0;
                    info_.monitor_left = active_mon.left;
                    info_.monitor_top = active_mon.top;
                }
                continue;
            }
            if (hr == DXGI_ERROR_ACCESS_LOST || FAILED(hr)) {
                SafeRelease(res);
                zc_gpu.ReleaseAll();
                gpu_conv.ReleaseAll();
                SafeRelease(staging[0]);
                SafeRelease(staging[1]);
                SafeRelease(dupl);
                SafeRelease(ctx);
                SafeRelease(dev);
                std::this_thread::sleep_for(std::chrono::milliseconds(80));
                continue;
            }

            const bool zero_copy_only = zero_copy_bound_.load(std::memory_order_relaxed) &&
                                        !zero_copy_failed_.load(std::memory_order_relaxed);
            bool has_new_desktop = false;
            bool has_new_gpu_desktop = false;
            if (fi.LastPresentTime.QuadPart != 0 && res) {
                ID3D11Texture2D* tex = nullptr;
                if (SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&tex))) && tex) {
                    D3D11_TEXTURE2D_DESC sd{};
                    tex->GetDesc(&sd);

                    ID3D11Texture2D* bgra_src = nullptr;
                    if ((sd.Format == DXGI_FORMAT_B8G8R8A8_UNORM || sd.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB) &&
                        sd.Width == phys_w && sd.Height == phys_h) {
                        bgra_src = tex;
                    } else if (ConvertTextureToBgraGpu(dev, ctx, tex, sd, phys_w, phys_h, gpu_conv)) {
                        bgra_src = gpu_conv.rt_tex;
                    }

                    if (bgra_src) {
                        // Always update GPU clean_desktop (~0.06ms VRAM-to-VRAM) for instant zero-copy availability
                        if (EnsureZeroCopyGpu(dev, phys_w, phys_h, zc_gpu)) {
                            ctx->CopyResource(zc_gpu.clean_desktop, bgra_src);
                            has_gpu_desktop = true;
                            has_new_gpu_desktop = true;
                        }

                        // Skip 14.7MB GPU->CPU staging readback + AVX2 memcpy completely when Unity Zero-Copy is active!
                        if (!zero_copy_only) {
                            const int cur_slot = staging_write_idx;
                            const int prev_slot = cur_slot ^ 1;
                            ctx->CopyResource(staging[cur_slot], bgra_src);
                            staging_valid[cur_slot] = true;
                            ctx->Flush();
                            staging_write_idx = prev_slot;

                            if (staging_valid[prev_slot] && readback_staging_slot(prev_slot, false)) {
                                has_new_desktop = true;
                            } else if (!has_valid_desktop && readback_staging_slot(cur_slot, true)) {
                                has_new_desktop = true;
                            } else if (readback_staging_slot(cur_slot, false)) {
                                has_new_desktop = true;
                            }
                        }
                    }
                    tex->Release();
                }
            }

            bool cursor_changed = false;
            if (fi.LastMouseUpdateTime.QuadPart != 0) {
                float scale_x = (active_mon.width > 0) ? (static_cast<float>(phys_w) / static_cast<float>(active_mon.width)) : 1.0f;
                float scale_y = (active_mon.height > 0) ? (static_cast<float>(phys_h) / static_cast<float>(active_mon.height)) : 1.0f;
                cur_x = static_cast<int32_t>(std::lround(fi.PointerPosition.Position.x * scale_x));
                cur_y = static_cast<int32_t>(std::lround(fi.PointerPosition.Position.y * scale_y));
                cur_vis = fi.PointerPosition.Visible != FALSE;
                cursor_changed = true;

                if (fi.PointerShapeBufferSize > 0) {
                    if (!zero_copy_only && !has_new_desktop && has_valid_desktop) {
                        RestoreCursorUnderPatch(work_bgra.data(), phys_w, phys_h, saved_patch);
                    }
                    cursor.data.resize(fi.PointerShapeBufferSize);
                    UINT req_sz = 0;
                    if (SUCCEEDED(dupl->GetFramePointerShape(
                            fi.PointerShapeBufferSize, cursor.data.data(), &req_sz, &cursor.info))) {
                        cursor.valid = true;
                        UploadCursorShapeToGpu(dev, cursor, zc_gpu);
                    }
                }
            }

            SafeRelease(res);
            dupl->ReleaseFrame();

            if (has_gpu_desktop && (has_new_gpu_desktop || cursor_changed)) {
                PublishZeroCopyFrame(ctx, zc_gpu, phys_w, phys_h, cur_vis, cur_x, cur_y);
                if (zero_copy_only) {
                    ++seq;
                    std::lock_guard<std::mutex> lock(buf_mutex_);
                    info_.width = phys_w;
                    info_.height = phys_h;
                    info_.stride_bytes = phys_w * 4u;
                    info_.frame_sequence = seq;
                    info_.cursor_x = cur_x;
                    info_.cursor_y = cur_y;
                    info_.cursor_visible = cur_vis ? 1 : 0;
                    info_.monitor_left = active_mon.left;
                    info_.monitor_top = active_mon.top;
                }
            }

            if (!zero_copy_only && has_valid_desktop && (has_new_desktop || cursor_changed)) {
                RestoreCursorUnderPatch(work_bgra.data(), phys_w, phys_h, saved_patch);
                if (cur_vis && cursor.valid) {
                    SaveCursorUnderPatch(work_bgra.data(), phys_w, phys_h, cursor, cur_x, cur_y, saved_patch);
                    CompositeCursor(work_bgra.data(), phys_w, phys_h, cursor, cur_x, cur_y);
                }

                ++seq;
                std::lock_guard<std::mutex> lock(buf_mutex_);
                if (latest_bgra_.size() != work_bgra.size()) {
                    latest_bgra_.resize(work_bgra.size());
                }
                CopyBytesAvx2(latest_bgra_.data(), work_bgra.data(), work_bgra.size());
                info_.width = phys_w;
                info_.height = phys_h;
                info_.stride_bytes = phys_w * 4u;
                info_.frame_sequence = seq;
                info_.cursor_x = cur_x;
                info_.cursor_y = cur_y;
                info_.cursor_visible = cur_vis ? 1 : 0;
                info_.monitor_left = active_mon.left;
                info_.monitor_top = active_mon.top;
            }
        }

        {
            std::lock_guard<std::mutex> slock(shared_mutex_);
            shared_handles_[0] = nullptr;
            shared_handles_[1] = nullptr;
            shared_w_ = 0;
            shared_h_ = 0;
            shared_gen_++;
        }
        zc_gpu.ReleaseAll();
        gpu_conv.ReleaseAll();
        SafeRelease(staging[0]);
        SafeRelease(staging[1]);
        SafeRelease(dupl);
        SafeRelease(ctx);
        SafeRelease(dev);
        if (mmcss_h) {
            AvRevertMmThreadCharacteristics(mmcss_h);
        }
    }

    int32_t session_id_ = 0;
    std::atomic<int32_t> requested_monitor_{-1};
    std::atomic<bool> reinit_requested_{false};
    std::atomic<bool> running_{false};
    std::thread worker_;

    mutable std::mutex buf_mutex_;
    std::vector<uint8_t> latest_bgra_;
    HvrDesktopFrameInfo info_{};
    int32_t desktop_rect_left_ = 0;
    int32_t desktop_rect_top_ = 0;
    int32_t desktop_rect_w_ = 0;
    int32_t desktop_rect_h_ = 0;

    std::mutex shared_mutex_;
    HANDLE shared_handles_[2] = {nullptr, nullptr};
    uint32_t shared_w_ = 0;
    uint32_t shared_h_ = 0;
    uint32_t shared_gen_ = 0;
    std::atomic<int> ready_slot_{-1};
    std::atomic<uint64_t> gpu_ready_seq_{0};
    std::atomic<uint64_t> gpu_copied_seq_{0};
    std::atomic<bool> zero_copy_bound_{false};
    std::atomic<bool> zero_copy_failed_{false};

    std::mutex unity_mutex_;
    void* unity_dst_ptr_ = nullptr;
    ComPtr<ID3D11Device> unity_dev_;
    ComPtr<ID3D11DeviceContext> unity_ctx_;
    ComPtr<ID3D11Texture2D> unity_shared_tex_[2];
    ComPtr<IDXGIKeyedMutex> unity_shared_mutex_[2];
    uint32_t unity_opened_gen_ = 0;
};

std::mutex g_cap_sessions_mutex;
std::unordered_map<int32_t, std::shared_ptr<DesktopCaptureSession>> g_cap_sessions_by_id;
std::unordered_map<void*, std::shared_ptr<DesktopCaptureSession>> g_cap_sessions_by_ptr;
std::atomic<int32_t> g_next_cap_session_id{1};

std::shared_ptr<DesktopCaptureSession> FindCapSessionById(int32_t id) {
    std::lock_guard<std::mutex> lock(g_cap_sessions_mutex);
    auto it = g_cap_sessions_by_id.find(id);
    return (it != g_cap_sessions_by_id.end()) ? it->second : nullptr;
}

void __stdcall OnCapUnityRenderEvent(int event_id) {
    auto s = FindCapSessionById(event_id);
    if (s) {
        s->RenderThreadCopyToTarget();
    }
}

bool HasHttpOrHttpsScheme(const char* s) {
    if (!s) return false;
    auto ieq = [](const char* a, const char* b, size_t n) {
        for (size_t i = 0; i < n; ++i) {
            if (a[i] == '\0') return false;
            if (std::tolower(static_cast<unsigned char>(a[i])) != b[i]) return false;
        }
        return true;
    };
    if (!ieq(s, "https://", 8) && !ieq(s, "http://", 7)) return false;
    for (const char* p = s; *p != '\0'; ++p) {
        unsigned char c = static_cast<unsigned char>(*p);
        if (c < 0x20 || c == '"' || c == '`') return false;
    }
    return true;
}

} // namespace

extern "C" {

HVR_CAP_API int32_t hvr_cap_enumerate_monitors(HvrMonitorDesc* out_monitors, int32_t max_count) {
    auto targets = DiscoverAllOutputs();
    if (!out_monitors || max_count <= 0) {
        return static_cast<int32_t>(targets.size());
    }
    int32_t n = std::min<int32_t>(static_cast<int32_t>(targets.size()), max_count);
    for (int32_t i = 0; i < n; ++i) {
        out_monitors[i] = targets[static_cast<size_t>(i)].desc;
    }
    return n;
}

HVR_CAP_API void* hvr_cap_create(int32_t monitor_index) {
    int32_t sid = g_next_cap_session_id.fetch_add(1);
    auto sess = std::make_shared<DesktopCaptureSession>(monitor_index, sid);
    if (!sess->Start()) {
        return nullptr;
    }
    DesktopCaptureSession* raw = sess.get();
    {
        std::lock_guard<std::mutex> lock(g_cap_sessions_mutex);
        g_cap_sessions_by_id[sid] = sess;
        g_cap_sessions_by_ptr[raw] = std::move(sess);
    }
    return raw;
}

HVR_CAP_API void hvr_cap_destroy(void* handle) {
    if (!handle) return;
    std::shared_ptr<DesktopCaptureSession> owned;
    {
        std::lock_guard<std::mutex> lock(g_cap_sessions_mutex);
        auto it = g_cap_sessions_by_ptr.find(handle);
        if (it != g_cap_sessions_by_ptr.end()) {
            owned = std::move(it->second);
            g_cap_sessions_by_id.erase(owned->SessionId());
            g_cap_sessions_by_ptr.erase(it);
        }
    }
    if (owned) {
        owned->ReleaseUnityMirror();
        owned->Stop();
    } else {
        delete static_cast<DesktopCaptureSession*>(handle);
    }
}

HVR_CAP_API int32_t hvr_cap_select_monitor(void* handle, int32_t monitor_index) {
    if (!handle) return 0;
    auto* sess = static_cast<DesktopCaptureSession*>(handle);
    return sess->SelectMonitor(monitor_index) ? 1 : 0;
}

HVR_CAP_API int32_t hvr_cap_get_info(void* handle, HvrDesktopFrameInfo* out_info) {
    if (!handle || !out_info) return 0;
    auto* sess = static_cast<DesktopCaptureSession*>(handle);
    return sess->GetInfo(*out_info) ? 1 : 0;
}

HVR_CAP_API int32_t hvr_cap_copy_latest_bgra(
    void* handle,
    uint8_t* dst_bgra,
    uint32_t dst_capacity_bytes,
    uint64_t last_seen_sequence,
    HvrDesktopFrameInfo* out_info) {
    if (!handle) return -1;
    auto* sess = static_cast<DesktopCaptureSession*>(handle);
    return sess->CopyLatestBgra(dst_bgra, dst_capacity_bytes, last_seen_sequence, out_info);
}

HVR_CAP_API void hvr_cap_inject_mouse_move(void* handle, float norm_u, float norm_v) {
    if (!handle) return;
    auto* sess = static_cast<DesktopCaptureSession*>(handle);
    sess->InjectMouseMove(norm_u, norm_v);
}

HVR_CAP_API void hvr_cap_inject_mouse_button(int32_t button, int32_t is_down) {
    INPUT inp{};
    inp.type = INPUT_MOUSE;
    if (button == 0) {
        inp.mi.dwFlags = is_down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
    } else if (button == 1) {
        inp.mi.dwFlags = is_down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
    } else if (button == 2) {
        inp.mi.dwFlags = is_down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
    } else {
        return;
    }
    SendInput(1, &inp, sizeof(INPUT));
}

HVR_CAP_API void hvr_cap_inject_mouse_wheel(int32_t delta) {
    if (delta == 0) return;
    INPUT inp{};
    inp.type = INPUT_MOUSE;
    inp.mi.dwFlags = MOUSEEVENTF_WHEEL;
    inp.mi.mouseData = static_cast<DWORD>(delta);
    SendInput(1, &inp, sizeof(INPUT));
}

HVR_CAP_API int32_t hvr_cap_open_url(const char* utf8_url) {
    if (!HasHttpOrHttpsScheme(utf8_url)) return 0;
    int need = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8_url, -1, nullptr, 0);
    if (need <= 1) return 0;
    std::wstring wurl(static_cast<size_t>(need - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8_url, -1, wurl.data(), need);
    HINSTANCE res = ShellExecuteW(nullptr, L"open", wurl.c_str(), nullptr, nullptr, SW_SHOWNORMAL);
    return (reinterpret_cast<INT_PTR>(res) > 32) ? 1 : 0;
}

HVR_CAP_API int32_t hvr_cap_get_session_id(void* handle) {
    if (!handle) return 0;
    return static_cast<DesktopCaptureSession*>(handle)->SessionId();
}

HVR_CAP_API void hvr_cap_set_unity_target_texture(void* handle, void* d3d11_tex_ptr) {
    if (!handle) return;
    static_cast<DesktopCaptureSession*>(handle)->SetUnityTargetTexture(d3d11_tex_ptr);
}

HVR_CAP_API void* hvr_cap_get_render_event_func(void) {
    return reinterpret_cast<void*>(&OnCapUnityRenderEvent);
}

HVR_CAP_API int32_t hvr_cap_blit_to_external_texture_sync(void* handle, void* d3d11_tex_ptr) {
    if (!handle) return -1;
    return static_cast<DesktopCaptureSession*>(handle)->RenderThreadCopyToTarget(d3d11_tex_ptr);
}

HVR_CAP_API int32_t hvr_cap_is_zero_copy_active(void* handle) {
    if (!handle) return 0;
    return static_cast<DesktopCaptureSession*>(handle)->IsZeroCopyActive() ? 1 : 0;
}

} // extern "C"
