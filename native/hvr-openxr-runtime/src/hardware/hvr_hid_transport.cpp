#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <setupapi.h>
#include <hidsdi.h>

#include "hvr_hid_transport.h"
#include "../core/hvr_logger.h"

#include <cstring>

namespace hvr {

namespace {

std::string WideToUtf8(const wchar_t* wstr) {
    if (!wstr || wstr[0] == L'\0') return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 1) return {};
    std::string out(static_cast<size_t>(needed - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wstr, -1, out.data(), needed, nullptr, nullptr);
    return out;
}

bool PopulateHidDeviceInfo(HANDLE h, const std::string& path, HidDeviceInfo& out) {
    out = HidDeviceInfo{};
    out.device_path = path;

    HIDD_ATTRIBUTES attrs{};
    attrs.Size = sizeof(attrs);
    if (!HidD_GetAttributes(h, &attrs)) {
        return false;
    }
    out.vendor_id = attrs.VendorID;
    out.product_id = attrs.ProductID;
    out.version_number = attrs.VersionNumber;

    PHIDP_PREPARSED_DATA preparsed = nullptr;
    if (HidD_GetPreparsedData(h, &preparsed) && preparsed) {
        HIDP_CAPS caps{};
        if (HidP_GetCaps(preparsed, &caps) == HIDP_STATUS_SUCCESS) {
            out.usage_page = caps.UsagePage;
            out.usage = caps.Usage;
            out.input_report_bytes = caps.InputReportByteLength;
            out.output_report_bytes = caps.OutputReportByteLength;
            out.feature_report_bytes = caps.FeatureReportByteLength;
        }
        HidD_FreePreparsedData(preparsed);
    }

    wchar_t wbuf[128]{};
    if (HidD_GetProductString(h, wbuf, sizeof(wbuf))) {
        out.product_name = WideToUtf8(wbuf);
    }
    wbuf[0] = L'\0';
    if (HidD_GetManufacturerString(h, wbuf, sizeof(wbuf))) {
        out.manufacturer = WideToUtf8(wbuf);
    }
    wbuf[0] = L'\0';
    if (HidD_GetSerialNumberString(h, wbuf, sizeof(wbuf))) {
        out.serial_number = WideToUtf8(wbuf);
    }
    return true;
}

} // namespace

HidTransport::~HidTransport() {
    Close();
}

std::vector<HidDeviceInfo> HidTransport::Enumerate(uint16_t vendor_id, uint16_t product_id) {
    std::vector<HidDeviceInfo> result;

    GUID hid_guid{};
    HidD_GetHidGuid(&hid_guid);

    HDEVINFO dev_info = SetupDiGetClassDevsA(
        &hid_guid, nullptr, nullptr, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
    if (dev_info == INVALID_HANDLE_VALUE) {
        return result;
    }

    SP_DEVICE_INTERFACE_DATA iface_data{};
    iface_data.cbSize = sizeof(iface_data);

    for (DWORD idx = 0; SetupDiEnumDeviceInterfaces(dev_info, nullptr, &hid_guid, idx, &iface_data); ++idx) {
        DWORD req_size = 0;
        SetupDiGetDeviceInterfaceDetailA(dev_info, &iface_data, nullptr, 0, &req_size, nullptr);
        if (req_size == 0) continue;

        std::vector<uint8_t> detail_buf(req_size);
        auto* detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_A*>(detail_buf.data());
        detail->cbSize = sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_A);

        if (!SetupDiGetDeviceInterfaceDetailA(dev_info, &iface_data, detail, req_size, nullptr, nullptr)) {
            continue;
        }

        std::string dev_path = detail->DevicePath;
        HANDLE h = CreateFileA(
            dev_path.c_str(),
            0, // Query-only access works even on exclusive system HID devices
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr,
            OPEN_EXISTING,
            0,
            nullptr);
        if (h == INVALID_HANDLE_VALUE) {
            continue;
        }

        HidDeviceInfo info{};
        if (PopulateHidDeviceInfo(h, dev_path, info)) {
            bool vid_ok = (vendor_id == 0 || info.vendor_id == vendor_id);
            bool pid_ok = (product_id == 0 || info.product_id == product_id);
            if (vid_ok && pid_ok) {
                result.push_back(std::move(info));
            }
        }
        CloseHandle(h);
    }

    SetupDiDestroyDeviceInfoList(dev_info);
    return result;
}

bool HidTransport::Open(const std::string& device_path) {
    Close();
    if (device_path.empty()) return false;

    HANDLE h = CreateFileA(
        device_path.c_str(),
        GENERIC_READ | GENERIC_WRITE,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED,
        nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        // Fallback to read-only if another app holds write lock
        h = CreateFileA(
            device_path.c_str(),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            nullptr);
    }
    if (h == INVALID_HANDLE_VALUE) {
        HVR_LOG_WARN("HID", "Failed to open '%s' (Win32 err=%lu)", device_path.c_str(), GetLastError());
        return false;
    }

    if (!PopulateHidDeviceInfo(h, device_path, info_)) {
        CloseHandle(h);
        return false;
    }

    // Increase Windows HID input ring buffer for 1000Hz IMU reports
    HidD_SetNumInputBuffers(h, 128);

    HANDLE ev = CreateEventA(nullptr, TRUE, FALSE, nullptr);
    if (!ev) {
        CloseHandle(h);
        return false;
    }

    handle_ = h;
    read_event_ = ev;
    HVR_LOG_INFO("HID", "Opened VID=0x%04X PID=0x%04X UsagePage=0x%04X In=%u Out=%u Feat=%u (%s)",
                 info_.vendor_id, info_.product_id, info_.usage_page,
                 info_.input_report_bytes, info_.output_report_bytes, info_.feature_report_bytes,
                 info_.product_name.c_str());
    return true;
}

void HidTransport::CancelPendingIo() {
    HANDLE h = static_cast<HANDLE>(handle_);
    if (h && h != INVALID_HANDLE_VALUE) {
        CancelIoEx(h, nullptr);
    }
}

void HidTransport::Close() {
    if (handle_) {
        CancelIoEx(static_cast<HANDLE>(handle_), nullptr);
        CloseHandle(static_cast<HANDLE>(handle_));
        handle_ = nullptr;
    }
    if (read_event_) {
        CloseHandle(static_cast<HANDLE>(read_event_));
        read_event_ = nullptr;
    }
    info_ = HidDeviceInfo{};
}

bool HidTransport::IsOpen() const {
    return handle_ != nullptr;
}

int HidTransport::ReadReport(uint8_t* buffer, size_t max_bytes, uint32_t timeout_ms) {
    if (!handle_ || !read_event_ || !buffer || max_bytes == 0) return -1;

    ResetEvent(static_cast<HANDLE>(read_event_));
    OVERLAPPED ov{};
    ov.hEvent = static_cast<HANDLE>(read_event_);

    DWORD read_len = 0;
    BOOL ok = ReadFile(
        static_cast<HANDLE>(handle_),
        buffer,
        static_cast<DWORD>(max_bytes),
        &read_len,
        &ov);
    if (!ok) {
        DWORD err = GetLastError();
        if (err != ERROR_IO_PENDING) {
            return -1;
        }
        DWORD wait = WaitForSingleObject(static_cast<HANDLE>(read_event_), timeout_ms);
        if (wait == WAIT_TIMEOUT) {
            CancelIoEx(static_cast<HANDLE>(handle_), &ov);
            DWORD dummy = 0;
            GetOverlappedResult(static_cast<HANDLE>(handle_), &ov, &dummy, TRUE);
            return 0;
        }
        if (wait != WAIT_OBJECT_0) {
            CancelIoEx(static_cast<HANDLE>(handle_), &ov);
            DWORD dummy = 0;
            GetOverlappedResult(static_cast<HANDLE>(handle_), &ov, &dummy, TRUE);
            return -1;
        }
        if (!GetOverlappedResult(static_cast<HANDLE>(handle_), &ov, &read_len, FALSE)) {
            return -1;
        }
    }
    return static_cast<int>(read_len);
}

bool HidTransport::WriteReport(const uint8_t* data, size_t len) {
    if (!handle_ || !data || len == 0) return false;
    OVERLAPPED ov{};
    ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent) return false;

    DWORD written = 0;
    BOOL ok = WriteFile(static_cast<HANDLE>(handle_), data, static_cast<DWORD>(len), &written, &ov);
    if (!ok && GetLastError() == ERROR_IO_PENDING) {
        if (WaitForSingleObject(ov.hEvent, 200) == WAIT_OBJECT_0) {
            ok = GetOverlappedResult(static_cast<HANDLE>(handle_), &ov, &written, FALSE);
        } else {
            CancelIoEx(static_cast<HANDLE>(handle_), &ov);
            DWORD dummy = 0;
            GetOverlappedResult(static_cast<HANDLE>(handle_), &ov, &dummy, TRUE);
            ok = FALSE;
        }
    }
    CloseHandle(ov.hEvent);
    return ok == TRUE;
}

bool HidTransport::SetFeature(const uint8_t* data, size_t len) {
    if (!handle_ || !data || len == 0) return false;
    return HidD_SetFeature(static_cast<HANDLE>(handle_), const_cast<uint8_t*>(data), static_cast<ULONG>(len)) == TRUE;
}

bool HidTransport::GetFeature(uint8_t* data, size_t len) {
    if (!handle_ || !data || len == 0) return false;
    return HidD_GetFeature(static_cast<HANDLE>(handle_), data, static_cast<ULONG>(len)) == TRUE;
}

} // namespace hvr
