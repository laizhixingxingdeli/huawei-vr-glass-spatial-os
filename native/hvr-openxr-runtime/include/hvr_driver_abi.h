#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

// =============================================================================
// hvr_driver_abi.h
// HUAWEI VR Glass 自研底层驱动与 6DoF SLAM/追踪插件统一 C ABI
//
// 设计原则：
// - 纯 C99 稳定二进制接口，可用于热插拔开源 6DoF VIO/SLAM 插件（如 Basalt VIO / ORB-SLAM3）
//   以及外部控制器/IMU 数据源，与 OpenXR 运行时主体彻底解耦。
// - 坐标系严格遵循 OpenXR 右手系：+X 向右，+Y 向上，-Z 朝前，四元数 (x, y, z, w)。
// =============================================================================

#define HVR_DRIVER_ABI_VERSION 1u

typedef struct HvrQuat {
    float x;
    float y;
    float z;
    float w;
} HvrQuat;

typedef struct HvrVec3 {
    float x;
    float y;
    float z;
} HvrVec3;

typedef struct HvrPose {
    HvrQuat orientation;
    HvrVec3 position;
    HvrVec3 angular_velocity;   // rad/s (head-local)
    HvrVec3 linear_velocity;    // m/s (world-space)
    int64_t timestamp_ns;       // QueryPerformanceCounter-derived monotonic nanoseconds
    uint32_t valid_flags;       // bit0=orientation, bit1=position, bit2=ang_vel, bit3=lin_vel
} HvrPose;

enum HvrPoseValidFlags {
    HVR_POSE_ORIENTATION_VALID = 1u << 0,
    HVR_POSE_POSITION_VALID    = 1u << 1,
    HVR_POSE_ANG_VEL_VALID     = 1u << 2,
    HVR_POSE_LIN_VEL_VALID     = 1u << 3
};

typedef struct HvrImuSample {
    int64_t timestamp_ns;
    float gyro_rad_s[3];        // (gx, gy, gz) in rad/s
    float accel_m_s2[3];        // (ax, ay, az) in m/s^2
    float mag_ut[3];            // optional magnetometer in microtesla
    uint8_t has_mag;
    uint8_t reserved[3];
} HvrImuSample;

typedef struct HvrStereoFrameView {
    int64_t timestamp_ns;
    uint32_t width;
    uint32_t height;
    uint32_t stride_bytes;
    uint32_t pixel_format;      // 0 = Gray8, 1 = YUY2, 2 = NV12, 3 = BGRA32
    const uint8_t* left_data;
    const uint8_t* right_data;  // NULL if packed side-by-side in left_data
} HvrStereoFrameView;

typedef struct HvrControllerState {
    uint8_t connected;
    uint8_t handedness;         // 0 = Left, 1 = Right
    uint8_t battery_percent;
    uint8_t reserved;
    HvrPose pose;
    float trigger;              // [0..1]
    float grip;                 // [0..1]
    float thumbstick_x;         // [-1..1]
    float thumbstick_y;         // [-1..1]
    uint32_t buttons_mask;      // bit0=Primary(A/X), bit1=Secondary(B/Y), bit2=Menu, bit3=ThumbClick, bit4=TriggerClick, bit5=GripClick
} HvrControllerState;

enum HvrControllerButtons {
    HVR_BTN_PRIMARY     = 1u << 0,
    HVR_BTN_SECONDARY   = 1u << 1,
    HVR_BTN_MENU        = 1u << 2,
    HVR_BTN_THUMB_CLICK = 1u << 3,
    HVR_BTN_TRIG_CLICK  = 1u << 4,
    HVR_BTN_GRIP_CLICK  = 1u << 5
};

// Optional external 6DoF VIO / SLAM tracker DLL plugin interface (e.g. Basalt VIO wrapper).
// A plugin DLL exports `hvr_slam_plugin_get_vtable` returning this table.
typedef struct HvrSlamPluginVTable {
    uint32_t abi_version;
    const char* plugin_name;
    void* (*create)(const char* calibration_json_path);
    void  (*destroy)(void* handle);
    void  (*push_imu)(void* handle, const HvrImuSample* sample);
    void  (*push_stereo_frame)(void* handle, const HvrStereoFrameView* frame);
    int   (*get_head_pose)(void* handle, int64_t target_time_ns, HvrPose* out_pose);
    int   (*get_controller_state)(void* handle, uint8_t hand_index, int64_t target_time_ns, HvrControllerState* out_state);
    void  (*recenter)(void* handle);
} HvrSlamPluginVTable;

typedef const HvrSlamPluginVTable* (*PFN_hvr_slam_plugin_get_vtable)(void);

#ifdef __cplusplus
}
#endif
