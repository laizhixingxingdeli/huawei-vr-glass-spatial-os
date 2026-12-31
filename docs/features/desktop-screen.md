# 90Hz 零拷贝曲面电脑巨幕

通过 DXGI Desktop Duplication 将 Windows 物理显示器零拷贝投射为 VR 空间中的高清曲面巨幕，叠加 GPU 硬件光标且不抢占桌面窗口焦点。

## 子功能
- `dxgi-zero-copy-duplication`：`hvr_desktop_capture.dll` 直接在显卡显存内捕获桌面纹理并通过 D3D11 KeyedMutex 共享给 Unity，0 PCIe 回读。
- `gpu-hardware-cursor`：6 顶点 GPU 硬件光标独立叠加，保留高刷指针跟手度。
- `hdr-and-multimonitor`：支持多显示器枚举切换与 HDR 桌面色彩映射。
- `top-pill-and-hotkeys`：极简顶部胶囊（控鼠开关、「剪贴板进 3D」、回主页）+ visionOS 窗口拖移抓手 + 桌面观影全局热键。
- `clean-mirror-zorder`：进入电脑屏时自动把 Unity 桌面镜像窗口置底（`HWND_BOTTOM`），避免桌面上拍出“画中画无限套娃”。

## 用户怎么用
- **打开电脑屏**：在 `vr-home` 主界面点击「电脑曲面屏」主卡、点击底部 Dock「电脑」图标，或语音说「打开电脑屏幕 / 桌面投屏」。
- **日常操作**：直接使用物理键鼠在熟悉的 Windows 桌面办公、写代码或操作任意 PC 软件；通过二级设置「屏幕与空间」可调节屏幕距离（1.45–8.0m）、尺寸预设与曲率（平直 / 曲面）。
- **电脑屏专属全局热键**（焦点在其它 Windows 软件时依然生效）：
  - `F4`（不按 Alt）：空间重居中；
  - `F6`（或 `Home`）：退回 VR 空间主页；
  - `F7`：一键切换影院熄灯模式；
  - `F8`（或点击顶栏「剪贴板进 3D」）：读取剪贴板中的视频链接直接拉起 `vr-player` 播放。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `.\tools\build-hvr-desktop-capture.ps1 -RunTests` → C++ 桌面捕获与多显示器枚举测试通过。
- 启动 `vr-home` 并切入电脑屏 → 状态显示当前激活槽位为 `DesktopMirror`，日志无 `[VrCurvedDesktopScreen] D3D11 共享纹理零拷贝降级` 警告；按 `F6` 或 `Home` 可正常退回空间主页。
### 需要戴头显验证
- 高分屏 IDE 代码小字、浏览器细字在曲面巨幕上的锐度，移动物理鼠标时 GPU 光标是否零延迟、无双光标重影。
- 物理显示器开启 Windows HDR 时，投屏画面明暗与色彩是否正常、无过曝发白。
### 前置条件
- 显卡驱动支持 DXGI Desktop Duplication（Windows 11 D3D11 独显环境）；笔记本混合显卡需确保 Unity 与桌面输出在同一适配器上以启用零拷贝路径。

## 坑点
- **严禁在电脑屏激活时将 `vr-home` 窗口最小化（`SW_MINIMIZE`）**：最小化 Unity D3D11 OpenXR 窗口会导致渲染交换链挂起或黑帧，代码专门采用置底（`HWND_BOTTOM`）代替最小化。
- 当头显本身作为 Windows 扩展屏接入时，切换显示器注意不要选到头显自身的 `HUAWEIAV03` 显示输出。

相关代码：`native/hvr-desktop-capture/src/hvr_desktop_capture.cpp`、`apps/vr-home/Assets/_App/Scripts/Desktop/VrCurvedDesktopScreen.cs`
