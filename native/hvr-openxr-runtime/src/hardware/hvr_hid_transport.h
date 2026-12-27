#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace hvr {

struct HidDeviceInfo {
    std::string device_path;
    std::string product_name;
    std::string manufacturer;
    std::string serial_number;
    uint16_t vendor_id = 0;
    uint16_t product_id = 0;
    uint16_t version_number = 0;
    uint16_t usage_page = 0;
    uint16_t usage = 0;
    uint16_t input_report_bytes = 0;
    uint16_t output_report_bytes = 0;
    uint16_t feature_report_bytes = 0;
};

// Native Windows SetupAPI + hid.dll overlapped async USB HID transport (zero kernel driver needed)
class HidTransport {
public:
    HidTransport() = default;
    ~HidTransport();

    HidTransport(const HidTransport&) = delete;
    HidTransport& operator=(const HidTransport&) = delete;

    // Enumerate HID devices matching vendor_id (0 = any) and product_id (0 = any)
    static std::vector<HidDeviceInfo> Enumerate(uint16_t vendor_id = 0, uint16_t product_id = 0);

    bool Open(const std::string& device_path);
    void CancelPendingIo();
    void Close();
    bool IsOpen() const;

    const HidDeviceInfo& Info() const { return info_; }

    // Overlapped non-blocking read with timeout (returns bytes read, 0 on timeout, -1 on error)
    int ReadReport(uint8_t* buffer, size_t max_bytes, uint32_t timeout_ms);
    bool WriteReport(const uint8_t* data, size_t len);
    bool SetFeature(const uint8_t* data, size_t len);
    bool GetFeature(uint8_t* data, size_t len);

private:
    void* handle_ = nullptr; // HANDLE
    void* read_event_ = nullptr; // HANDLE
    HidDeviceInfo info_{};
};

} // namespace hvr
