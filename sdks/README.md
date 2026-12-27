# 外部驱动与第三方 SDK 存放目录 (`sdks/`)

本目录用于归档开发和运行 **HUAWEI VR Glass (PCVR 模式)** 所需的本地驱动、安装包或可选扩展包（大体积二进制文件默认已被 `.gitignore` 忽略，不会污染 Git 仓库）。

## 必备电脑端软件清单

1. **华为 PCVR 助手 (`HwPCVRAssistant`)**
   - **作用**：连接华为 VR Glass 与 Windows 10/11 电脑的核心驱动桥梁，负责 3200×1600 @ 90Hz 画面输出、虚拟显示器驱动以及 3DoF/6DoF 套件与 SteamVR 的桥接。
   - **获取方式**：前往华为官网 / 华为消费者业务支持页面搜索 **“HUAWEI VR Glass PCVR 助手”** 下载安装（建议将下载好的 `.exe` 安装包备份在本目录以便团队共享）。
   - **物理连接要求**：需使用支持电脑 PCVR 模式的专用连接线（如贝尔金 VR 计算机连接线：DP + 双 USB-A 转 Type-C，或显卡直连全功能 Type-C VR 接口）。

2. **Steam 与 SteamVR**
   - **作用**：提供标准 PCVR 合成器与 **OpenXR Runtime**。
   - **关键设置**：打开 SteamVR -> `设置` -> `开发者` (或 `OpenXR`) -> 确认 **当前 OpenXR 运行时** 已设为 **SteamVR**。

3. **（可选）6DoF 游戏套件驱动 / NOLO 助手**
   - 若使用华为 VR Glass 6DoF 游戏套件（头部定位器 + 双 6DoF 手柄），按华为 PCVR 助手引导完成固件配对即可自动映射至 SteamVR。
   - 若仅使用出厂标配 **3DoF 单手柄** 或无手柄（头瞄 + 键鼠），本仓库的 `com.hvrglass.input` 框架会自动检测并平滑降级至 3DoF 肘部运动学射线或桌面键鼠模拟模式，无需额外插件。

4. **（可选）HUAWEI VR Audio Plugin**
   - 如后续项目对空间音频有深度定制需求，可从华为开发者联盟下载 `HUAWEI VR Audio Plugin` 的 `.unitypackage` 备份于此，按需导入具体 `apps/<项目名>`。
