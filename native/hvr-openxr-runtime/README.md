# HvrGlass Direct OpenXR Runtime & Hardware Driver (`native/hvr-openxr-runtime`)

面向 **HUAWEI VR Glass (CV10, `VID_12D1:PID_1092`, `DISPLAY\HWV0003`)** 与 **6DoF 游戏套件 (`Par-CG012`, `VID_12D1:PID_3A09`)** 的 **100% 自研 C++20 底层驱动 + 标准 Khronos OpenXR 1.0 运行时**。

- **零 SteamVR 依赖**：直接被 Unity / Unreal / C++ OpenXR 应用通过 `XR_RUNTIME_JSON` 加载，无需 `vrserver` / `vrcompositor` / `vrdashboard`。
- **零华为 PCVR 助手依赖**：纯用户态调用 Windows 原生 `SetupAPI + hid.dll`、`DisplayConfig + DXGI + D3D11`、`MediaFoundation`，免内核签名驱动，永久自主可控。

---

## 目录结构

- `include/hvr_driver_abi.h` — 稳定 C99 驱动与 6DoF VIO/SLAM 插件 ABI（支持热插拔开源 Basalt VIO / ORB-SLAM3）
- `config/hvr_optics_profile.json` — CV10 光学参数（`3200×1600@90Hz`、`61.5mm` IPD、R/G/B Brown-Conrady 桶形畸变与色差系数、渐晕边界）
- `config/hvr_hid_protocol.json` — USB HID 报文声明式解码规则（支持 `imu_int16` / `imu_float32` / `quat_float32` / `quat_int16` 与轴映射）
- `config/hvr_calibration_default.json` — Par-CG012 双目鱼眼相机内参/外参/IMU 噪声标定 Schema
- `src/core/` — 右手系四元数与位姿预测、1000Hz Madgwick AHRS（含静止陀螺零偏自动收敛）、零依赖 JSON 配置器、高精度 QPC 日志
- `src/hardware/` — 原生 Windows USB HID 异步传输、多源融合追踪器（SLAM 插件 > HID IMU > OpenTrack UDP 4242 > 模拟兜底）、MediaFoundation UVC 双目相机采集
- `src/compositor/` — `HWV0003` EDID 显示探测与 D3D11 90Hz 光学畸变 + R/G/B 色差校正合成器（支持 Single Pass Instanced `Texture2DArray`）
- `src/openxr/` — 完整 Khronos OpenXR 1.0.34 D3D11 运行时 (`hvr_openxr_runtime.dll`)
- `tools/hvr_hw_probe.cpp` — 实机 USB HID / 显示 EDID / UVC 相机一键探测与 IMU 字节偏移自动分析工具 (`hvr-hw-probe.exe`)
- `tests/hvr_runtime_tests.cpp` — 全自动 C++ 单元测试 + 真实 Khronos `openxr_loader.dll` 端到端集成测试 (`hvr-runtime-tests.exe`)

---

## 编译与验证

```powershell
# 1. 一键 MSVC x64 编译并运行全套 C++ 与 OpenXR 集成自测
.\tools\build-hvr-runtime.ps1 -RunTests

# 2. 插上眼镜后探测真实 HID 报文、显示 EDID 与 Par-CG012 UVC 相机
.\native\hvr-openxr-runtime\build\hvr-hw-probe.exe --all --sniff 5

# 3. 无 SteamVR、无华为 PCVR 助手直连启动 VR 视频播放器
.\tools\launch-vr-player-direct.ps1
```

详细架构与真机标定流程见：[docs/hvr-native-driver-architecture.md](../../docs/hvr-native-driver-architecture.md)。
