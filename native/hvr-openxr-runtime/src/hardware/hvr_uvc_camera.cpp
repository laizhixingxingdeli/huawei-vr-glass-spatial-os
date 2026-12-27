#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <dshow.h>
#include <dvdmedia.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>

#include "hvr_uvc_camera.h"
#include "../core/hvr_logger.h"

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cstring>
#include <thread>

namespace hvr {

namespace {

std::string WideToUtf8Local(const wchar_t* wstr) {
    if (!wstr || wstr[0] == L'\0') return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 1) return {};
    std::string out(static_cast<size_t>(needed - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wstr, -1, out.data(), needed, nullptr, nullptr);
    return out;
}

std::string ToLowerAscii(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

std::string SubtypeToString(const GUID& g) {
    if (g == MFVideoFormat_YUY2) return "YUY2";
    if (g == MFVideoFormat_NV12) return "NV12";
    if (g == MFVideoFormat_MJPG) return "MJPG";
    if (g == MFVideoFormat_RGB24) return "RGB24";
    if (g == MFVideoFormat_RGB32) return "RGB32";
    if (g == MFVideoFormat_I420) return "I420";
    char fourcc[5] = {
        static_cast<char>(g.Data1 & 0xFF),
        static_cast<char>((g.Data1 >> 8) & 0xFF),
        static_cast<char>((g.Data1 >> 16) & 0xFF),
        static_cast<char>((g.Data1 >> 24) & 0xFF),
        '\0'
    };
    bool printable = true;
    for (int i = 0; i < 4; ++i) {
        if (fourcc[i] < 32 || fourcc[i] > 126) printable = false;
    }
    return printable ? std::string(fourcc) : "UNKNOWN";
}

struct MfScopeGuard {
    bool com_ok = false;
    bool mf_ok = false;
    MfScopeGuard() {
        HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        com_ok = SUCCEEDED(hr);
        mf_ok = SUCCEEDED(MFStartup(MF_VERSION, MFSTARTUP_LITE));
    }
    ~MfScopeGuard() {
        if (mf_ok) MFShutdown();
        if (com_ok) CoUninitialize();
    }
};

void FreeMediaTypeLocal(AM_MEDIA_TYPE& mt) {
    if (mt.cbFormat != 0 && mt.pbFormat) {
        CoTaskMemFree(mt.pbFormat);
        mt.cbFormat = 0;
        mt.pbFormat = nullptr;
    }
    if (mt.pUnk) {
        mt.pUnk->Release();
        mt.pUnk = nullptr;
    }
}

HRESULT CopyMediaTypeLocal(AM_MEDIA_TYPE* dst, const AM_MEDIA_TYPE* src) {
    if (!dst || !src) return E_POINTER;
    *dst = *src;
    if (src->cbFormat != 0 && src->pbFormat) {
        dst->pbFormat = static_cast<BYTE*>(CoTaskMemAlloc(src->cbFormat));
        if (!dst->pbFormat) return E_OUTOFMEMORY;
        std::memcpy(dst->pbFormat, src->pbFormat, src->cbFormat);
    } else {
        dst->pbFormat = nullptr;
        dst->cbFormat = 0;
    }
    if (dst->pUnk) dst->pUnk->AddRef();
    return S_OK;
}

// ============================================================================
// Self-contained DirectShow zero-copy raw sample sink (no qedit.h dependency!)
// Required because Par-CG012 outputs 640x481 (odd height) YUY2 @ 45fps, which
// Windows Media Foundation FrameServer rejects while DirectShow KS streams cleanly.
// ============================================================================

class RawDShowSinkFilter;

class SinglePinEnum final : public IEnumPins {
public:
    explicit SinglePinEnum(IPin* pin, ULONG pos = 0) : ref_(1), pin_(pin), pos_(pos) {
        if (pin_) pin_->AddRef();
    }
    ~SinglePinEnum() {
        if (pin_) pin_->Release();
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumPins) {
            *ppv = static_cast<IEnumPins*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++ref_); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(--ref_);
        if (r == 0) delete this;
        return r;
    }

    HRESULT STDMETHODCALLTYPE Next(ULONG cPins, IPin** ppPins, ULONG* pcFetched) override {
        if (!ppPins) return E_POINTER;
        ULONG fetched = 0;
        if (pos_ == 0 && cPins > 0 && pin_) {
            ppPins[0] = pin_;
            pin_->AddRef();
            pos_ = 1;
            fetched = 1;
        }
        if (pcFetched) *pcFetched = fetched;
        return (fetched == cPins) ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Skip(ULONG cPins) override {
        if (cPins == 0) return S_OK;
        if (pos_ == 0 && cPins == 1) { pos_ = 1; return S_OK; }
        pos_ = 1;
        return S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Reset() override { pos_ = 0; return S_OK; }
    HRESULT STDMETHODCALLTYPE Clone(IEnumPins** ppEnum) override {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new SinglePinEnum(pin_, pos_);
        return S_OK;
    }

private:
    std::atomic<long> ref_;
    IPin* pin_;
    ULONG pos_;
};

class RawDShowInputPin final : public IPin, public IMemInputPin {
public:
    RawDShowInputPin(
        RawDShowSinkFilter* filter,
        std::atomic<bool>* running_flag,
        std::atomic<uint64_t>* frame_counter,
        UvcStereoCamera::FrameCallback* callback)
        : ref_(1),
          filter_(filter),
          running_(running_flag),
          frame_counter_(frame_counter),
          callback_(callback) {
        std::memset(&mt_, 0, sizeof(mt_));
    }

    ~RawDShowInputPin() {
        if (connected_pin_) connected_pin_->Release();
        FreeMediaTypeLocal(mt_);
    }

    void DetachFilter() { filter_ = nullptr; }
    uint32_t Width() const { return width_; }
    uint32_t Height() const { return height_; }
    uint32_t Stride() const { return stride_; }

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IPin) {
            *ppv = static_cast<IPin*>(this);
            AddRef();
            return S_OK;
        }
        if (riid == IID_IMemInputPin) {
            *ppv = static_cast<IMemInputPin*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++ref_); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(--ref_);
        if (r == 0) delete this;
        return r;
    }

    // IPin
    HRESULT STDMETHODCALLTYPE Connect(IPin*, const AM_MEDIA_TYPE*) override { return E_NOTIMPL; }

    HRESULT STDMETHODCALLTYPE ReceiveConnection(IPin* pConnector, const AM_MEDIA_TYPE* pmt) override {
        if (!pConnector || !pmt) return E_POINTER;
        if (connected_pin_) return VFW_E_ALREADY_CONNECTED;
        if (QueryAccept(pmt) != S_OK) return VFW_E_TYPE_NOT_ACCEPTED;

        FreeMediaTypeLocal(mt_);
        CopyMediaTypeLocal(&mt_, pmt);
        ExtractVideoDims(pmt);

        connected_pin_ = pConnector;
        connected_pin_->AddRef();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Disconnect() override {
        if (!connected_pin_) return S_FALSE;
        connected_pin_->Release();
        connected_pin_ = nullptr;
        FreeMediaTypeLocal(mt_);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE ConnectedTo(IPin** pPin) override {
        if (!pPin) return E_POINTER;
        if (!connected_pin_) {
            *pPin = nullptr;
            return VFW_E_NOT_CONNECTED;
        }
        *pPin = connected_pin_;
        connected_pin_->AddRef();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE ConnectionMediaType(AM_MEDIA_TYPE* pmt) override {
        if (!pmt) return E_POINTER;
        if (!connected_pin_) return VFW_E_NOT_CONNECTED;
        return CopyMediaTypeLocal(pmt, &mt_);
    }

    HRESULT STDMETHODCALLTYPE QueryPinInfo(PIN_INFO* pInfo) override;

    HRESULT STDMETHODCALLTYPE QueryDirection(PIN_DIRECTION* pPinDir) override {
        if (!pPinDir) return E_POINTER;
        *pPinDir = PINDIR_INPUT;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE QueryId(LPWSTR* Id) override {
        if (!Id) return E_POINTER;
        const wchar_t* name = L"In";
        size_t bytes = (std::wcslen(name) + 1) * sizeof(wchar_t);
        *Id = static_cast<LPWSTR>(CoTaskMemAlloc(bytes));
        if (!*Id) return E_OUTOFMEMORY;
        std::memcpy(*Id, name, bytes);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE QueryAccept(const AM_MEDIA_TYPE* pmt) override {
        if (!pmt) return E_POINTER;
        if (pmt->majortype != MEDIATYPE_Video) return S_FALSE;
        // Reject compressed MJPG/H264 so DirectShow negotiates uncompressed YUY2/UYVY raw stereo buffer
        if (pmt->subtype != MEDIASUBTYPE_YUY2 &&
            pmt->subtype != MEDIASUBTYPE_UYVY &&
            pmt->subtype != MEDIASUBTYPE_NV12 &&
            pmt->subtype != GUID_NULL) {
            return S_FALSE;
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE EnumMediaTypes(IEnumMediaTypes** ppEnum) override {
        if (ppEnum) *ppEnum = nullptr;
        return E_NOTIMPL;
    }
    HRESULT STDMETHODCALLTYPE QueryInternalConnections(IPin**, ULONG*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE EndOfStream() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE BeginFlush() override { flushing_.store(true); return S_OK; }
    HRESULT STDMETHODCALLTYPE EndFlush() override { flushing_.store(false); return S_OK; }
    HRESULT STDMETHODCALLTYPE NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return S_OK; }

    // IMemInputPin
    HRESULT STDMETHODCALLTYPE GetAllocator(IMemAllocator** ppAllocator) override {
        if (ppAllocator) *ppAllocator = nullptr;
        return VFW_E_NO_ALLOCATOR;
    }
    HRESULT STDMETHODCALLTYPE NotifyAllocator(IMemAllocator*, BOOL) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE GetAllocatorRequirements(ALLOCATOR_PROPERTIES*) override { return E_NOTIMPL; }

    HRESULT STDMETHODCALLTYPE Receive(IMediaSample* pSample) override {
        if (!pSample) return E_POINTER;
        if (flushing_.load() || !running_ || !running_->load()) return S_FALSE;

        BYTE* ptr = nullptr;
        long len = pSample->GetActualDataLength();
        if (SUCCEEDED(pSample->GetPointer(&ptr)) && ptr && len > 0) {
            if (frame_counter_) frame_counter_->fetch_add(1);
            if (callback_ && *callback_) {
                HvrStereoFrameView view{};
                view.timestamp_ns = GetMonotonicTimeNs();
                view.width = width_;
                view.height = height_;
                view.stride_bytes = (height_ > 0 && stride_ == 0)
                    ? static_cast<uint32_t>(len / static_cast<long>(height_))
                    : stride_;
                if (height_ > 0 && static_cast<uint32_t>(len) >= height_ * 1280u && view.stride_bytes < 1280u) {
                    view.stride_bytes = static_cast<uint32_t>(len / static_cast<long>(height_));
                }
                // Strict buffer bounds check before passing raw pointer to AVX2 Stereo-VIO
                const size_t min_bytes = static_cast<size_t>(view.height) * static_cast<size_t>(view.stride_bytes);
                if (view.width == 0 || view.height == 0 || view.stride_bytes == 0 ||
                    static_cast<size_t>(len) < min_bytes) {
                    return S_OK;
                }
                view.pixel_format = 1; // YUY2 packed
                view.left_data = ptr;
                view.right_data = nullptr;
                (*callback_)(view);
            }
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE ReceiveMultiple(IMediaSample** pSamples, long nSamples, long* nSamplesProcessed) override {
        long done = 0;
        for (long i = 0; i < nSamples; ++i) {
            if (Receive(pSamples[i]) != S_OK) break;
            ++done;
        }
        if (nSamplesProcessed) *nSamplesProcessed = done;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE ReceiveCanBlock() override { return S_FALSE; }

private:
    void ExtractVideoDims(const AM_MEDIA_TYPE* pmt) {
        width_ = 640;
        height_ = 481;
        stride_ = 1280;
        if (!pmt || !pmt->pbFormat) return;

        if (pmt->formattype == FORMAT_VideoInfo && pmt->cbFormat >= sizeof(VIDEOINFOHEADER)) {
            const auto* vih = reinterpret_cast<const VIDEOINFOHEADER*>(pmt->pbFormat);
            width_ = static_cast<uint32_t>(std::abs(vih->bmiHeader.biWidth));
            height_ = static_cast<uint32_t>(std::abs(vih->bmiHeader.biHeight));
            uint32_t bpp = vih->bmiHeader.biBitCount > 0 ? vih->bmiHeader.biBitCount : 16;
            stride_ = width_ * (bpp / 8);
        } else if (pmt->formattype == FORMAT_VideoInfo2 && pmt->cbFormat >= sizeof(VIDEOINFOHEADER2)) {
            const auto* vih2 = reinterpret_cast<const VIDEOINFOHEADER2*>(pmt->pbFormat);
            width_ = static_cast<uint32_t>(std::abs(vih2->bmiHeader.biWidth));
            height_ = static_cast<uint32_t>(std::abs(vih2->bmiHeader.biHeight));
            uint32_t bpp = vih2->bmiHeader.biBitCount > 0 ? vih2->bmiHeader.biBitCount : 16;
            stride_ = width_ * (bpp / 8);
        }
    }

    std::atomic<long> ref_;
    RawDShowSinkFilter* filter_;
    IPin* connected_pin_ = nullptr;
    AM_MEDIA_TYPE mt_;
    std::atomic<bool> flushing_{false};
    std::atomic<bool>* running_;
    std::atomic<uint64_t>* frame_counter_;
    UvcStereoCamera::FrameCallback* callback_;
    uint32_t width_ = 640;
    uint32_t height_ = 481;
    uint32_t stride_ = 1280;
};

class RawDShowSinkFilter final : public IBaseFilter {
public:
    RawDShowSinkFilter(
        std::atomic<bool>* running_flag,
        std::atomic<uint64_t>* frame_counter,
        UvcStereoCamera::FrameCallback* callback)
        : ref_(1),
          pin_(new RawDShowInputPin(this, running_flag, frame_counter, callback)) {}

    ~RawDShowSinkFilter() {
        if (pin_) {
            pin_->DetachFilter();
            pin_->Release();
        }
        if (clock_) clock_->Release();
    }

    RawDShowInputPin* InputPin() const { return pin_; }

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IPersist || riid == IID_IMediaFilter || riid == IID_IBaseFilter) {
            *ppv = static_cast<IBaseFilter*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++ref_); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(--ref_);
        if (r == 0) delete this;
        return r;
    }

    // IPersist
    HRESULT STDMETHODCALLTYPE GetClassID(CLSID* pClassID) override {
        if (!pClassID) return E_POINTER;
        *pClassID = CLSID_NULL;
        return S_OK;
    }

    // IMediaFilter
    HRESULT STDMETHODCALLTYPE Stop() override { state_ = State_Stopped; return S_OK; }
    HRESULT STDMETHODCALLTYPE Pause() override { state_ = State_Paused; return S_OK; }
    HRESULT STDMETHODCALLTYPE Run(REFERENCE_TIME) override { state_ = State_Running; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetState(DWORD, FILTER_STATE* State) override {
        if (!State) return E_POINTER;
        *State = state_;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetSyncSource(IReferenceClock* pClock) override {
        if (clock_) clock_->Release();
        clock_ = pClock;
        if (clock_) clock_->AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetSyncSource(IReferenceClock** pClock) override {
        if (!pClock) return E_POINTER;
        *pClock = clock_;
        if (clock_) clock_->AddRef();
        return S_OK;
    }

    // IBaseFilter
    HRESULT STDMETHODCALLTYPE EnumPins(IEnumPins** ppEnum) override {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new SinglePinEnum(pin_);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE FindPin(LPCWSTR Id, IPin** ppPin) override {
        if (!ppPin) return E_POINTER;
        if (Id && std::wcscmp(Id, L"In") == 0 && pin_) {
            *ppPin = pin_;
            pin_->AddRef();
            return S_OK;
        }
        *ppPin = nullptr;
        return VFW_E_NOT_FOUND;
    }
    HRESULT STDMETHODCALLTYPE QueryFilterInfo(FILTER_INFO* pInfo) override {
        if (!pInfo) return E_POINTER;
        std::wcscpy(pInfo->achName, name_.c_str());
        pInfo->pGraph = graph_;
        if (pInfo->pGraph) pInfo->pGraph->AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE JoinFilterGraph(IFilterGraph* pGraph, LPCWSTR pName) override {
        graph_ = pGraph; // Weak reference per DirectShow specification
        name_ = pName ? pName : L"HvrRawSink";
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE QueryVendorInfo(LPWSTR* pVendorInfo) override {
        if (pVendorInfo) *pVendorInfo = nullptr;
        return E_NOTIMPL;
    }

private:
    std::atomic<long> ref_;
    RawDShowInputPin* pin_;
    FILTER_STATE state_ = State_Stopped;
    IReferenceClock* clock_ = nullptr;
    IFilterGraph* graph_ = nullptr;
    std::wstring name_ = L"HvrRawSink";
};

HRESULT STDMETHODCALLTYPE RawDShowInputPin::QueryPinInfo(PIN_INFO* pInfo) {
    if (!pInfo) return E_POINTER;
    pInfo->pFilter = filter_;
    if (filter_) filter_->AddRef();
    pInfo->dir = PINDIR_INPUT;
    std::wcscpy(pInfo->achName, L"In");
    return S_OK;
}

IBaseFilter* BindDShowCaptureDevice(const std::string& target_link_or_name) {
    ICreateDevEnum* dev_enum = nullptr;
    if (FAILED(CoCreateInstance(CLSID_SystemDeviceEnum, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&dev_enum))) || !dev_enum) {
        return nullptr;
    }

    IEnumMoniker* enum_mon = nullptr;
    IBaseFilter* matched_filter = nullptr;
    if (SUCCEEDED(dev_enum->CreateClassEnumerator(CLSID_VideoInputDeviceCategory, &enum_mon, 0)) && enum_mon) {
        std::string needle = ToLowerAscii(target_link_or_name);
        IMoniker* mon = nullptr;
        while (enum_mon->Next(1, &mon, nullptr) == S_OK && mon) {
            IPropertyBag* prop_bag = nullptr;
            if (SUCCEEDED(mon->BindToStorage(nullptr, nullptr, IID_PPV_ARGS(&prop_bag))) && prop_bag) {
                VARIANT var_path{}, var_name{};
                VariantInit(&var_path);
                VariantInit(&var_name);
                std::string dev_path;
                std::string friendly;
                if (SUCCEEDED(prop_bag->Read(L"DevicePath", &var_path, nullptr)) && var_path.vt == VT_BSTR) {
                    dev_path = ToLowerAscii(WideToUtf8Local(var_path.bstrVal));
                }
                if (SUCCEEDED(prop_bag->Read(L"FriendlyName", &var_name, nullptr)) && var_name.vt == VT_BSTR) {
                    friendly = ToLowerAscii(WideToUtf8Local(var_name.bstrVal));
                }
                VariantClear(&var_path);
                VariantClear(&var_name);
                prop_bag->Release();

                bool is_match = false;
                if (!needle.empty()) {
                    if (!dev_path.empty() && (dev_path == needle || dev_path.find(needle) != std::string::npos || needle.find(dev_path) != std::string::npos)) {
                        is_match = true;
                    } else if (!friendly.empty() && (friendly.find(needle) != std::string::npos || needle.find(friendly) != std::string::npos)) {
                        is_match = true;
                    } else if (needle.find("3a09") != std::string::npos &&
                               (dev_path.find("3a09") != std::string::npos || friendly.find("cg012") != std::string::npos)) {
                        is_match = true;
                    }
                }

                if (is_match) {
                    if (SUCCEEDED(mon->BindToObject(nullptr, nullptr, IID_PPV_ARGS(&matched_filter))) && matched_filter) {
                        mon->Release();
                        break;
                    }
                }
            }
            mon->Release();
        }
        enum_mon->Release();
    }
    dev_enum->Release();
    return matched_filter;
}

IPin* FindFirstOutputPin(IBaseFilter* filter) {
    if (!filter) return nullptr;
    IEnumPins* enum_pins = nullptr;
    if (FAILED(filter->EnumPins(&enum_pins)) || !enum_pins) return nullptr;
    IPin* found = nullptr;
    IPin* pin = nullptr;
    while (enum_pins->Next(1, &pin, nullptr) == S_OK && pin) {
        PIN_DIRECTION dir{};
        if (SUCCEEDED(pin->QueryDirection(&dir)) && dir == PINDIR_OUTPUT) {
            found = pin;
            break;
        }
        pin->Release();
    }
    enum_pins->Release();
    return found;
}

} // namespace

struct UvcStereoCamera::Impl {
    std::atomic<bool> running{false};
    std::atomic<uint64_t> frame_count{0};
    std::thread worker;
    std::string sym_link;
    FrameCallback callback;
};

UvcStereoCamera::~UvcStereoCamera() {
    Stop();
}

std::vector<UvcCameraInfo> UvcStereoCamera::EnumerateCameras(const std::string& filter_substr, bool query_formats) {
    std::vector<UvcCameraInfo> cameras;
    MfScopeGuard mf;
    if (!mf.mf_ok) return cameras;

    IMFAttributes* attrs = nullptr;
    if (FAILED(MFCreateAttributes(&attrs, 1))) return cameras;
    attrs->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);

    IMFActivate** devices = nullptr;
    UINT32 count = 0;
    if (SUCCEEDED(MFEnumDeviceSources(attrs, &devices, &count))) {
        std::string needle = ToLowerAscii(filter_substr);
        for (UINT32 i = 0; i < count; ++i) {
            WCHAR* wname = nullptr;
            WCHAR* wlink = nullptr;
            UINT32 name_len = 0, link_len = 0;
            devices[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &wname, &name_len);
            devices[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, &wlink, &link_len);

            UvcCameraInfo info{};
            info.friendly_name = WideToUtf8Local(wname);
            info.symbolic_link = WideToUtf8Local(wlink);
            if (wname) CoTaskMemFree(wname);
            if (wlink) CoTaskMemFree(wlink);

            bool match = needle.empty() ||
                         ToLowerAscii(info.friendly_name).find(needle) != std::string::npos ||
                         ToLowerAscii(info.symbolic_link).find(needle) != std::string::npos;

            if (match) {
                if (query_formats) {
                    IMFMediaSource* source = nullptr;
                    if (SUCCEEDED(devices[i]->ActivateObject(IID_PPV_ARGS(&source))) && source) {
                        IMFSourceReader* reader = nullptr;
                        if (SUCCEEDED(MFCreateSourceReaderFromMediaSource(source, nullptr, &reader)) && reader) {
                            for (DWORD m = 0; m < 64; ++m) {
                                IMFMediaType* mt = nullptr;
                                if (FAILED(reader->GetNativeMediaType(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), m, &mt))) {
                                    break;
                                }
                                UvcFormatInfo fi{};
                                UINT32 w = 0, h = 0, fn = 0, fd = 1;
                                GUID sub{};
                                MFGetAttributeSize(mt, MF_MT_FRAME_SIZE, &w, &h);
                                MFGetAttributeRatio(mt, MF_MT_FRAME_RATE, &fn, &fd);
                                mt->GetGUID(MF_MT_SUBTYPE, &sub);
                                fi.width = w;
                                fi.height = h;
                                fi.fps_num = fn;
                                fi.fps_den = fd > 0 ? fd : 1;
                                fi.subtype_name = SubtypeToString(sub);
                                info.formats.push_back(fi);
                                mt->Release();
                            }
                            reader->Release();
                        }
                        source->Shutdown();
                        source->Release();
                    }
                }
                cameras.push_back(std::move(info));
            }
            devices[i]->Release();
        }
        CoTaskMemFree(devices);
    }

    attrs->Release();
    return cameras;
}

bool UvcStereoCamera::Start(const std::string& symbolic_link, FrameCallback callback) {
    Stop();
    if (symbolic_link.empty()) return false;

    impl_ = new Impl();
    impl_->sym_link = symbolic_link;
    impl_->callback = std::move(callback);
    impl_->running.store(true);

    impl_->worker = std::thread([this]() {
        HRESULT hr_com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        bool com_ok = SUCCEEDED(hr_com);

        IGraphBuilder* graph = nullptr;
        IMediaControl* media_ctrl = nullptr;
        IBaseFilter* src_filter = nullptr;
        RawDShowSinkFilter* sink_filter = nullptr;
        IPin* out_pin = nullptr;

        HRESULT hr = CoCreateInstance(CLSID_FilterGraph, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&graph));
        if (SUCCEEDED(hr) && graph) {
            src_filter = BindDShowCaptureDevice(impl_->sym_link);
            if (src_filter) {
                sink_filter = new RawDShowSinkFilter(&impl_->running, &impl_->frame_count, &impl_->callback);
                graph->AddFilter(src_filter, L"ParCG012Capture");
                graph->AddFilter(sink_filter, L"HvrRawSink");

                out_pin = FindFirstOutputPin(src_filter);
                if (out_pin) {
                    hr = graph->ConnectDirect(out_pin, sink_filter->InputPin(), nullptr);
                    if (SUCCEEDED(hr)) {
                        hr = graph->QueryInterface(IID_PPV_ARGS(&media_ctrl));
                        if (SUCCEEDED(hr) && media_ctrl) {
                            hr = media_ctrl->Run();
                            if (SUCCEEDED(hr)) {
                                HVR_LOG_INFO("UVC", "Started DirectShow stereo UVC stream %ux%u (stride=%u)",
                                             sink_filter->InputPin()->Width(),
                                             sink_filter->InputPin()->Height(),
                                             sink_filter->InputPin()->Stride());
                                while (impl_->running.load()) {
                                    std::this_thread::sleep_for(std::chrono::milliseconds(15));
                                }
                                media_ctrl->Stop();
                            } else {
                                HVR_LOG_WARN("UVC", "DirectShow IMediaControl::Run failed hr=0x%08X", static_cast<unsigned>(hr));
                            }
                        }
                    } else {
                        HVR_LOG_WARN("UVC", "DirectShow ConnectDirect failed hr=0x%08X", static_cast<unsigned>(hr));
                    }
                } else {
                    HVR_LOG_WARN("UVC", "DirectShow capture filter has no output pin");
                }
            } else {
                HVR_LOG_WARN("UVC", "Failed to bind DirectShow capture device '%s'", impl_->sym_link.c_str());
            }
        } else {
            HVR_LOG_WARN("UVC", "CoCreateInstance(CLSID_FilterGraph) failed hr=0x%08X", static_cast<unsigned>(hr));
        }

        if (media_ctrl) media_ctrl->Release();
        if (out_pin) {
            if (graph) graph->Disconnect(out_pin);
            out_pin->Release();
        }
        if (sink_filter) {
            if (graph) graph->Disconnect(sink_filter->InputPin());
            sink_filter->Release();
        }
        if (src_filter) src_filter->Release();
        if (graph) graph->Release();
        if (com_ok) CoUninitialize();

        impl_->running.store(false);
    });
    return true;
}

void UvcStereoCamera::Stop() {
    if (!impl_) return;
    impl_->running.store(false);
    if (impl_->worker.joinable()) {
        impl_->worker.join();
    }
    delete impl_;
    impl_ = nullptr;
}

bool UvcStereoCamera::IsRunning() const {
    return impl_ && impl_->running.load();
}

uint64_t UvcStereoCamera::FramesCaptured() const {
    return impl_ ? impl_->frame_count.load() : 0;
}

} // namespace hvr
