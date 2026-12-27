# HUAWEI VR Glass (CV10 + Par-CG012) 100% 自研底层驱动与 OpenXR 运行时架构

> 目标：**完全脱离 SteamVR（`vrserver` / `vrcompositor` / `vrdashboard`）与华为 PCVR 助手（`HwPCVRAssistant`）**，从 USB/DisplayPort 硬件驱动层到 OpenXR 1.0 运行时与 90Hz 光学畸变合成器全部由本仓库自主代码实现与长期维护。

---

## 一、 实测确认的硬件物理接口全景（已从本机 Windows PnP / EDID 验证）

| 子系统 | 硬件标识符 | 物理总线 / 驱动模型 | 自研驱动接管方式 |
| :--- | :--- | :--- | :--- |
| **双目微显示屏** | `DISPLAY\HWV0003` (`HUAWEIAV03`，EDID `22-F6 / 03-00`) | DisplayPort 1.4 (`3200×1600 @ 90.00Hz` & `70.00Hz`，单眼 `1600×1600`) | **双模直出合成器**：1) `Windows.Devices.Display.Core` Direct Mode 独占扫描输出（绕过 DWM）；2) DXGI Flip-Model (`DXGI_SWAP_EFFECT_FLIP_DISCARD`) 扩展屏直出；3) 无头显桌面预览窗口 |
| **头显本体传感器与控制** | `USB\VID_12D1&PID_1092` -> `MI_03` (`HIDClass`) | 标准 Windows `hidusb.sys`（免内核签名驱动！） | 自研 `SetupAPI` + `hid.dll` 异步重叠 I/O 传输层 + 1000Hz Madgwick AHRS 四元数融合 + 静态陀螺零偏校准 + 光子延迟姿态预测 |
| **头显扬声器 / 麦克风** | `VID_12D1&PID_1092&MI_00` & `HUAWEIAV03 (NVIDIA HD Audio)` | 标准 USB Audio / DP Audio | Windows 原生 WASAPI 直接播放，无需任何厂商服务 |
| **6DoF 定位器双目相机** | `USB\VID_12D1&PID_3A09` -> `MI_00` (`Camera`) | 标准 USB UVC (`Par-CG012`，`640×481 @ 45.0fps YUY2` = 原生 `1280×480` 8-bit 灰度双鱼眼 + 第 480 行硬件时间戳元数据；硬件交替输出 **15fps SLAM 帧** + **30fps IR 手柄红外帧**) | 自研 Media Foundation (`IMFSourceReader`) 零依赖采集 + 内置纯 C++20 **Stereo-VIO 6DoF 追踪引擎**（±21.5° 外展等距鱼眼双目三角化 + 3 层金字塔 KLT 光流 + RANSAC 3D 平移求解 + ZUPT），同时保留 `IHvrSlamTracker` C ABI 扩展口 |
| **6DoF 套件高速 IMU & 手柄通信** | `USB\VID_12D1&PID_3A09` -> `MI_02` (`HIDClass`) | 标准 Windows `hidusb.sys`（免内核签名驱动！） | 同上自研 HID 传输层，读取相机同步 1000Hz IMU 与双手柄姿态/按键状态 |

---

## 二、 为什么选择「自研标准 OpenXR 1.0 运行时 (`hvr_openxr_runtime.dll`)」？

```mermaid
flowchart TD
    subgraph Apps["上层应用层（Unity / Unreal / C++ 零改动，由 hvr-shell-host.ps1 无缝接力）"]
        HOME["vr-home.exe (VR 空间桌面 · 应用导航 + 实时 6DoF/光学标定)"]
        APP1["vr-player.exe (VR 视频播放器 · Unity OpenXR 1.14.3)"]
        APP2["vr-playground / 未来所有自研 OpenXR 应用"]
    end

    LOADER["Khronos openxr_loader.dll (XR_RUNTIME_JSON 切换，不污染系统注册表)"]

    subgraph Runtime["native/hvr-openxr-runtime (100% 自研 C++20 驱动与运行时)"]
        OXR["OpenXR 1.0 核心运行时 (hvr_openxr_runtime.dll)\nSession / Swapchain / Actions / Spaces / D3D11 / Telemetry"]
        COMP["D3D11 90Hz 光学畸变合成器\nSingle-Pass Texture2DArray + 左右眼 270°/90° 物理预旋 + R/G/B 色差校正"]
        FUSE["姿态融合与预测引擎\n1000Hz Madgwick AHRS + +11° 眉夹倾角补偿 + 11.1ms 预测"]
        HID["USB HID 传输层 (SetupAPI + hid.dll)\n12D1:3A09 (Par-CG012 纯大端 1000Hz IMU) & 12D1:1092 (CV10)"]
        UVC["UVC 双目采集 (MediaFoundation) + 内置 Stereo-VIO 6DoF\n15fps 双鱼眼三角化/KLT/RANSAC + 30fps IR 帧分离 + IHvrSlamTracker ABI"]
    end

    HOME --> LOADER
    APP1 --> LOADER
    APP2 --> LOADER
    LOADER --> OXR
    OXR --> COMP
    OXR --> FUSE
    FUSE --> HID
    FUSE --> UVC
    COMP -->|"DP 3200x1600@90Hz"| HMD["HUAWEI VR Glass (HWV0003)"]
    HID <-->|"USB HID"| HMD
    UVC <-->|"USB UVC"| KIT["6DoF Kit (Par-CG012)"]
```

核心优势：
1. **彻底取代 SteamVR**：`vr-player.exe` 启动时只需设置环境变量 `XR_RUNTIME_JSON=...hvr_openxr_runtime.json`，即可绕过 SteamVR 全部进程（无 Dashboard 弹窗、无 Standby 闪烁、无 Steam 账号依赖）。
2. **彻底取代华为 PCVR 助手**：直接用 Windows 原生 `hid.dll` + `DXGI` / `DisplayCore` + `MediaFoundation` 控制硬件，不依赖 `HwPCVRAssistant.exe` 与任何闭源后台服务，且完全保留 `C:\tools\HwPCVR Assistant\` 原样不动作为应急回退。
3. **不写内核态驱动，永久免签可维护**：CV10 与 Par-CG012 的传感接口均是标准 USB HID 与 UVC，显示是标准 DP (`HWV0003`)，全部在用户态 C++ 完成，Windows 10/11 任意更新均不蓝屏、不掉驱动签名。
4. **外置 JSON 配置化调优**：光学畸变系数 (`hvr_optics_profile.json`)、HID 字节协议映射 (`hvr_hid_protocol.json`)、双目相机与手柄标定 (`hvr_calibration_default.json`) 全部热可配置，无需修改代码即可迭代。

---

## 三、 实机接入与协议锁定流程（插上眼镜后 2 分钟完成）

由于华为从未公开 `VID_12D1&PID_1092`（CV10）与 `VID_12D1&PID_3A09`（Par-CG012）的私有 HID 报文内部字节偏移，本工程内置了自研硬件探测与自动偏移分析工具 **`hvr-hw-probe.exe`**：

1. **插上 HUAWEI VR Glass（与可选的 Par-CG012 6DoF 套件）**，关闭 SteamVR 与华为 PCVR 助手。
2. 运行硬件探测工具：
   ```powershell
   .\native\hvr-openxr-runtime\build\hvr-hw-probe.exe --all --sniff 5
   ```
3. 工具将自动完成以下诊断并生成报告：
   - 枚举所有 `VID_12D1` HID 接口，打印精确的 `UsagePage`、`InputReportByteLength`、`OutputReportByteLength`、`FeatureReportByteLength`；
   - 连续采集 5 秒原始 HID 报文，自动扫描所有 2/4 字节对齐位置，通过重力向量模长（`|a| ≈ 1g`）、静止陀螺零偏与单位四元数特征（`|q| ≈ 1.0`）定位 IMU 字节偏移与采样率，输出可直接填入 `config/hvr_hid_protocol.json` 的映射建议；
   - 检测 `DISPLAY\HWV0003 (HUAWEIAV03)` 当前处于 **DXGI 扩展直出模式** 还是 **WinRT `DisplayCore` Direct Mode**，打印 `3200×1600 @ 90Hz / 70Hz` 可用模式；
   - 检测 `Par-CG012` UVC 相机支持的分辨率与帧率（如 `640×480` / `1280×480`）并实测真实抓帧 FPS。
4. 运行自研驱动直连启动脚本（不启动 SteamVR，也不启动华为 PCVR 助手）：
   ```powershell
   .\tools\launch-vr-player-direct.ps1
   ```
   （无头显调试时自动或通过 `-CompositorMode preview` 打开双目光学畸变桌面预览窗）。

---

## 四、 6DoF 完全自研演进路线（从 3DoF 直出到 100% 开源 6DoF SLAM）

| 阶段 | 能力范围 | 当前状态 |
| :--- | :--- | :--- |
| **Stage 1（已落地可运行）** | 自研 OpenXR 1.0 运行时 + D3D11 90Hz 光学畸变合成器 + 1000Hz Madgwick AHRS + HID 传输引擎 + OpenTrack UDP 6DoF 桥接 + `hvr-hw-probe.exe` | **已完成并验证通过** |
| **Stage 2（真机协议与双屏实测闭环）** | 实机破译 `Par-CG012` (`12D1:3A09`) 纯大端 1000.000Hz HID 报文（`[12..19]` 大端硬件 ns 时间戳、`[20]=0x00` + `[21..26]` 大端 `±8g` 加速度计、`[27]=0x01` + `[28..33]` 大端陀螺仪）；实机锁定 `HWV0003` 双 LCD 对置旋转（左眼预旋 `270°`、右眼预旋 `90°`）与温和短焦畸变热重载 | **已实机点亮并经真机佩戴验证通过（0 SteamVR / 0 华为助手 / 90.00Hz）** |
| **Stage 3（内置 6DoF Stereo-VIO 与 VR 空间桌面）** | 实机逆向破译 `Par-CG012` `640×481 @ 45fps YUY2` 帧格式（`1280×480` 8-bit 灰度双鱼眼 + Row-480 硬件时间戳 + 15fps SLAM / 30fps IR 帧交替机制）；实现零外部依赖 C++20 **Stereo-VIO 6DoF 引擎**（±21.5° 外展等距鱼眼三角化 + 3 层金字塔 KLT + RANSAC 平移求解，真机帧耗时 ~1.25ms）；上线实时遥测 `hvr_runtime_telemetry.json`、配置热重载（6DoF 开关 & `recenter_nonce`）、**`apps/vr-home` VR 空间桌面** 与 **`tools/hvr-shell-host.ps1` Home ↔ 应用无缝切换宿主** | **已完成并经 44 项 C++ 合成/真机流测试 + Unity 自动化测试 + CV10 真机实测验证** |
| **Stage 4（未来可选增强）** | 基于已分离的 30fps IR 短曝光帧（`vio_ir_frames` / `vio_ir_blobs`）补全 Par-CG012 6DoF 双手柄 IR LED 星座 PnP 追踪，或通过 `IHvrSlamTracker` 挂接重定位闭环 SLAM | 30fps IR 帧分离管线与 C ABI 插件接口已就绪 |
