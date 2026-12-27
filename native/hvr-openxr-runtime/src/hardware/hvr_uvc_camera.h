#pragma once

#include "../../include/hvr_driver_abi.h"

#include <cstdint>
#include <functional>
#include <string>
#include <vector>

namespace hvr {

struct UvcFormatInfo {
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t fps_num = 0;
    uint32_t fps_den = 1;
    std::string subtype_name;
};

struct UvcCameraInfo {
    std::string friendly_name;
    std::string symbolic_link;
    std::vector<UvcFormatInfo> formats;
};

// Native Windows Media Foundation UVC Stereo Camera capture (targets Par-CG012 VID_12D1&PID_3A09)
class UvcStereoCamera {
public:
    using FrameCallback = std::function<void(const HvrStereoFrameView&)>;

    UvcStereoCamera() = default;
    ~UvcStereoCamera();

    UvcStereoCamera(const UvcStereoCamera&) = delete;
    UvcStereoCamera& operator=(const UvcStereoCamera&) = delete;

    static std::vector<UvcCameraInfo> EnumerateCameras(const std::string& filter_substr = "", bool query_formats = true);

    bool Start(const std::string& symbolic_link, FrameCallback callback);
    void Stop();
    bool IsRunning() const;
    uint64_t FramesCaptured() const;

private:
    struct Impl;
    Impl* impl_ = nullptr;
};

} // namespace hvr
