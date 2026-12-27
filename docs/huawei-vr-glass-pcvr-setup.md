# 华为 VR Glass 连接电脑 (PCVR + SteamVR + OpenXR) 配置与避坑指南

本文档汇总了使用 **HUAWEI VR Glass** 在 Windows 10/11 电脑上进行 PCVR 开发与真机测试的完整链路及常见问题排查方案。

---

## 一、 硬件与电脑端驱动准备

### 1. 物理线缆要求
- **手机随附的普通 C-to-C 线无法直接把无全功能 Type-C 的台式机显卡接入眼镜**。
- **推荐方案 A（台式机/独显笔记本通用）**：使用 **贝尔金（Belkin）华为 VR Glass 专用计算机连接线**（一端接显卡 `DisplayPort` + 主板两个 `USB-A 3.0`，另一端接眼镜 `Type-C`）。
- **推荐方案 B（带直连独显全功能 Type-C / VirtualLink 的笔记本）**：确认笔记本 Type-C 口支持 **DP Alt Mode 直连独立显卡**（而非核显）。
- 若使用 **6DoF 游戏套件**：确保头显顶部的 6DoF 定位器与散热背夹供电线连接稳固，双手柄电量充足。

### 2. 安装并启动【华为 PCVR 助手】(`HwPCVRAssistant`)
1. 安装并打开 **华为 PCVR 助手**（安装包可归档至工作区 `sdks/` 目录）。
2. 连接眼镜后，确认助手内识别出设备，分辨率为 **`3200 × 1600`**，刷新率处于 **`90Hz`**（若显卡接口带宽受限降为 70Hz，本框架的 `HvrDisplayGovernor` 也会自动同步物理步长至 `1/70s`）。
3. 屈光度调节：佩戴眼镜后旋转左右镜筒的 `0~700°` 屈光度调节环，直至中心文字边缘锐利无重影。

### 3. 配置 SteamVR 为全局 OpenXR 运行时
1. 在 Steam 中安装并启动 **SteamVR**。
2. 打开 `SteamVR 设置` -> 切到 **`OpenXR`**（或 `开发者`）选项卡。
3. 检查 **“当前 OpenXR 运行时 (Current OpenXR Runtime)”** 是否显示为 **`SteamVR`**。如果不是，点击 **“将 SteamVR 设为 OpenXR 运行时”** 按钮。

---

## 二、 Unity 工程内 OpenXR 配置清单

每次使用 `.\tools\new-vr-app.ps1` 新开案并在 Unity 中打开工程后：

1. 点击顶部菜单 **`HVR Glass -> 1. 一键应用华为 VR Glass PCVR 推荐配置`**。
2. 点击顶部菜单 **`HVR Glass -> 2. 安装或更新 Unity OpenXR 官方插件`**。
3. 在弹出的 **`Edit -> Project Settings -> XR Plug-in Management`** 面板（Windows/PC 图标选项卡）中：
   - 勾选 **`OpenXR`**。
   - 展开左侧 `XR Plug-in Management -> OpenXR`：
     - **Render Mode**：选择 `Single Pass Instanced`（单通道实例化立体渲染，GPU 性能开销最低，最易稳住 90Hz 满帧）。
     - **Interaction Profiles（交互配置文件）** 点击 `+` 号添加以下三项，以兼顾华为 6DoF 套件与 3DoF 简单手柄映射：
       1. `Oculus Touch Controller Profile`（华为 6DoF 双手柄按键布局与摇杆/扳机/侧握键主要映射标准）
       2. `HTC Vive Controller Profile`（兼容部分早期 SteamVR 驱动映射模式）
       3. `Khronos Simple Controller Profile`（3DoF 基础扳机/菜单键兜底映射）

---

## 三、 常见避坑指南（Troubleshooting）

| 现象 | 原因分析 | 解决方案 |
| :--- | :--- | :--- |
| **点击 Unity Play 后眼镜里没有画面，只在电脑屏幕动** | 未启动 SteamVR，或 `XR Plug-in Management` 未勾选 `OpenXR`，框架自动进入了桌面键鼠模拟模式 | 先启动 **华为 PCVR 助手** 和 **SteamVR**，确认 `Project Settings -> XR Plug-in Management` 已勾选 `OpenXR`；观察 `F12` 诊断面板上 `OpenXR 头显状态` 是否变为绿色“已连接激活”。 |
| **切换电脑窗口后眼镜内画面卡死冻结** | Unity 默认失去焦点暂停渲染 | 运行菜单 `HVR Glass -> 1. 一键应用推荐配置`（会自动开启 `PlayerSettings.runInBackground = true`）。 |
| **3K 屏幕里近处 UI 文字边缘发虚或需要斜眼看** | UI 放在了屏幕四角（超出折叠光学甜区）或离相机过近（`< 0.8m`） | World Space Canvas 保持约 `1.8m` 距离，挂载 `HvrSweetSpotCanvasFollow` 将核心信息约束在中心 `±25°` 光学甜区内；必要时在 `HvrDeviceProfile` 中将 `EyeRenderResolutionScale` 提升至 `1.15 ~ 1.25`。 |
| **移动物体或挥动手柄激光时有轻微果冻/重影抖动** | Unity 默认物理步长 `0.02s (50Hz)` 与华为 VR Glass `90Hz` 不同步 | 框架 `HvrDisplayGovernor` 已默认开启 `SyncPhysicsTimestepToRefreshRate` 自动将 `fixedDeltaTime` 锁定为 `1/90s (0.0111s)`，请勿在业务脚本中改回 `0.02f`。 |
| **只连了眼镜没开手柄，如何测试 UI 点击？** | 0 手柄在线时框架自动切入 `ThreeDofGaze` 头瞄模式 | 转动头部用画面中心准星对准按钮，按电脑 **空格键 / 回车键 / 鼠标左键** 即可触发确认点击；或者按 **`F2`** 切回纯桌面键鼠模拟。 |
