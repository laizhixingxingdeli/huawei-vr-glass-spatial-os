# VR 空间桌面 (`apps/vr-home`)

面向 **HUAWEI VR Glass (CV10) + Par-CG012 6DoF 游戏套件** 的自研 VR 空间 OS 主桌面与硬件标定中枢，**完全脱离 SteamVR 与华为 PCVR 助手**，通过工作区自研 C++20 OpenXR 1.0 运行时（`native/hvr-openxr-runtime`）直连运行。

## 核心能力
1. **原生内置 WebView2 VR 影院浏览器 (`VrEmbeddedBrowserScreen` + `native/hvr-vr-browser`)**
   - 直接在 VR 曲面巨幕内原生渲染纯网页（**零 Windows 桌面、零任务栏、零复制链接等下载**），开机即可在 VR 内直接刷播 **Bilibili**（支持 4K 大会员、实时弹幕、持久化登录与同页直开视频）和 **YouTube**（含 VR180/360°）。
   - 支持一键 **`▶ 3D影院播此片`** 直接读取当前网页地址送入 `vr-player` 秒开流播（无需手动 Ctrl+C）。
2. **无手柄「VR 空间鼠标」极简交互 (`HvrUnifiedInputManager` + `native/hvr-raw-mouse`)**
   - 通过 Win32 `WM_INPUT (RIDEV_INPUTSINK)` 全局采集硬件鼠标，在无 VR 手柄时无需扭脖子头瞄、不惧窗口丢焦点：轻移物理鼠标即可在 VR 巨幕与按钮上平滑指点，**左键点击、滚轮翻页、右键隐藏/唤出控制栏、中键一键重居中**，零快捷键记忆负担。
3. **4× 硬件 MSAA + 4-Tap RGSS + sRGB CAS + 实时护眼调优 (`hvr_d3d11_compositor.cpp`)**
   - 自研 OpenXR 合成器支持 4× 硬件 MSAA Resolve、4 点旋转网格超采样滤波与感知 sRGB 空间 AMD CAS 锐化；头显内随时打开 **`画质/护眼`** 浮窗，**0.3 秒实时热调** CV10 光学亮度补偿、双目瞳距 IPD (56–72mm)、锐化强度、短焦反畸变开关与影院熄灯。
4. **低眩光 6DoF 空间大厅 + 应用桌面与硬件标定 (`VrHomeHallEnvironment` / `VrHomeDashboardPanel` / `VrHomeCalibrationPanel`)**
   - 自动扫描 `builds/<app>/<app>.exe` 与 `vr-player-memory.json` 最近续播影片，实时展示 1000Hz IMU、15fps Stereo-VIO 6DoF 特征点与 90Hz 合成帧率，并通过 `tools/hvr-shell-host.ps1` 完成 Home ↔ 子应用无缝接力。

## 一键构建与启动
```powershell
# 1. 编译自研驱动、全局 Raw Mouse 与内置 WebView2 VR 浏览器插件
.\tools\build-hvr-runtime.ps1 -RunTests
.\tools\build-hvr-raw-mouse.ps1
.\tools\build-hvr-vr-browser.ps1 -RunTests

# 2. 运行自动化单元测试并构建 builds/vr-home/vr-home.exe
.\tools\build-vr-home.ps1 -RunSelfTest

# 3. 启动 VR 空间桌面（或直接双击根目录【启动VR空间桌面.bat】/ 桌面【VR空间桌面】快捷方式）
.\tools\hvr-shell-host.ps1
```

## 极简操作（无需记快捷键）
- **移动鼠标**：直接平滑控制 VR 悬浮光标（无需扭脖子瞄准）
- **鼠标左键**：点击 B站/YouTube 视频、网页链接、底部按钮或拖拽滑块
- **鼠标滚轮**：顺滑滚动网页（在播放器中调节音量）
- **鼠标右键**：一键隐藏 / 唤出悬浮导航栏（纯享巨幕观影）
- **鼠标中键（按滚轮）**：一键重居中屏幕与鼠标光标
