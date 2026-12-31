# 播放器 · 片库、选片与续播记忆

提供不摘镜的纯 VR 内片库浏览、最近观看续播（最多 8 部同步至主页横栏）、同目录播放列表与 A-B 片段循环。

## 子功能
- `in-vr-media-browser`：纯 VR 内滚轮顺滑片库面板（`vr-player` 内置片库抽屉 + `vr-home` 内置 `HvrInVrMediaPickerPanel` 选片器），全程无需摘眼镜回桌面。
- `async-desktop-file-picker`：非阻塞 Windows 原生选片对话框（独立线程打开，VR 头显保持 90Hz 不卡死）。
- `resume-memory-store`：每 8 秒自动持久化播放进度、立体/投影模式与字幕偏好；重新打开自动断点续播，并同步最近 8 部影片到 `vr-home`「继续观看」横栏。
- `playlist-and-ab-loop`：自动构建同目录上下集播放列表，支持 A-B 区间片段循环。

## 用户怎么用
- **命令行直开视频**：`.\tools\launch-vr-player-direct.ps1 -VideoPath "D:\Movies\demo.mp4"`。
- **在 `vr-home` 空间主页选片**：
  - 按 `O` 或点击「本地 3D 影院」选片入口打开纯 VR 内选片面板，点选视频即无缝切入 `vr-player`；
  - 点击主页「继续观看」横栏卡片，或语音说「继续播放上一部 / 播放第 2 部」。
- **在 `vr-player` 播放器内选片与切集**：
  - 按 `B`（或点击播控栏片库按钮 / 语音「打开片库」）开关纯 VR 内片库抽屉；
  - 按 `O` 打开非阻塞电脑桌面文件选择框；
  - 按 `N` / `P`（或语音「下一集 / 上一集」）切换同目录下一部/上一部；
  - 播控设置或语音「A-B 循环 / 取消循环」控制片段循环。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `.\tools\build-vr-player.ps1 -RunSelfTest` → 10 项冒烟测试（含片库抽屉开关）通过并产出 `builds\vr-player\vr-player.exe`。
- 启动 `vr-player` 后按 `B` → 应用状态中抽屉打开（`HasOpenDrawer: true`），桌面镜像窗口截图可见片库列表；按 `Esc` 关闭抽屉。
- 播放本地视频超过 10 秒后重开同一视频 → 自动恢复上次进度与投影/分屏模式。
### 需要戴头显验证
- 片库列表用鼠标滚轮或手柄摇杆长列表滚动时是否顺滑、中文片名排版与缩略信息是否清晰易点。
### 前置条件
- 本地磁盘中准备至少 1～2 个测试视频文件（如 `.mp4` / `.mkv`）以验证列表切集与断点续播。

## 坑点
- 在 `vr-player` 中 `B` 是纯 VR 内片库抽屉，`O` 是弹出 Windows 桌面原生文件框（AI 自动化自验不要在无人值守时按 `O` 阻塞等待人工点选文件，应通过 `-VideoPath` 启动参数或 `B` 片库抽屉驱动）。

相关代码：`apps/vr-player/Assets/_App/Scripts/UI/VrMediaBrowserPanel.cs`、`Media/VrVideoMemoryStore.cs`、`Media/VrPlaylistManager.cs`、`packages/com.hvrglass.ui/Runtime/System/HvrInVrMediaPickerPanel.cs`
