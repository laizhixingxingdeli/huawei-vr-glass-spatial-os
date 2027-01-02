# 空间主页与全局控制中心

`vr-home` 空间桌面大厅，以及跨 `vr-home` 与 `vr-player` 完全共享的底部悬浮 Dock、一级快捷控制浮岛、二级 5 分类设置面板与中文软键盘。

## 子功能
- `spatial-home-dashboard`：空间大厅错落磨砂玻璃主卡（在线影院浏览器 / 本地 3D 影院 / 电脑曲面屏 / 空间钢琴，支持交错入场与 ±3.2° 光学安全 3D 微倾）、空气顶栏呼吸脉冲状态点、滑入轻提示、继续观看胶片横栏与应用目录发现。
- `unified-system-dock`：底部 7 胶囊共享 Dock（主页 / 影院 / 3D / 电脑 | 语音 / 透视 / 控制），跨主页、浏览器、电脑屏、播放器一致，支持冰蓝共享滑动指示器与轻度邻近放大联动。
- `quick-control-island`：一级快捷控制浮岛（影院熄灯、实景透视、躺看模式、唤醒词开关 2×2 磁贴交错浮现 + 亮度/音量滑块 + 重居中/软键盘/双目标定入口）。
- `five-category-settings`：二级 5 分类设置面板（显示与舒适 / 屏幕与空间 / 3D 与立体 / 语音与 AI / 硬件与标定），支持左侧分类滑动指示器、平滑手风琴折叠「高级微调」与惯性拖拽滚动。
- `spatial-glass-optics`：共享暗色磨砂玻璃着色器与影院穹顶（指针局部聚焦描边、点击命中点波纹扩散、语音/AI 聆听与思考态流转彩边、大厅低亮度暗夜极光光幕，熄灯即隐且严格防 Pancake 眩光）。
- `virtual-soft-keyboard`：磨砂玻璃中文拼音候选 + 英文/数字符号虚拟软键盘，支持语音直填、鼠标、遥控器与双手柄双光束输入。
- `embedded-3d-cinema`：同进程原地热切 3D 影院模式（基于 `com.hvrglass.player` + `VrHomeEmbeddedCinemaHost`），通过 ~160ms 空间微淡过渡切换，全程不退进程、不断开 OpenXR/6DoF/语音 WebSocket；从内置浏览器进入时后台静音保活 WebView2，退出影院立即释放解码器并秒回原网页或空间主页。
- `app-handoff`：通过 `VrHomeAppCatalog` 自动发现 `builds\<游戏名>\<游戏名>.exe` 与 `builds\vr-home-apps.json` 外部 OpenXR 游戏，离开前保存当前浏览视图/URL（`VrHomeSessionSnapshot`）并 60ms 短淡黑退出，由 `hvr-shell-host.ps1`（40ms 快速交接）注入 `XR_RUNTIME_JSON` 启动并在退出后自动返回恢复视图。

## 用户怎么用
- **启动入口**：运行 `启动VR空间桌面.bat` 进入空间主页。
- **底部 Dock 与主卡片**：点击主卡或底部 Dock 对应图标进入「影院（内置浏览器）」「3D（同进程热切 3D 影院）」「电脑（曲面桌面屏）」或打开「控制」浮岛。
- **主页快捷键（`vr-home`）**：
  - **鼠标中键短按（< 0.42s）**：统一显隐空间 UI / Dock；
  - `Home`：从浏览器/电脑屏/同进程 3D 影院一键返回；
  - `Esc`：按优先级依次关闭：AI 语音播报 → 选片器 → 控制中心 → 浏览器/电脑屏 → 退出桌面；
  - `1`：原地热切进入同进程 3D 影院；`2`：进入内置影院浏览器；`3`：启动 `vr-piano` 空间钢琴；
  - `O`：打开 VR 内选片器选片原地切入 3D 影院；`V`：读取剪贴板链接原地切入 3D 影院；
  - `C`：直达控制中心「硬件与标定」；`U`：切换平躺模式；`R`：重居中；`F5`：刷新应用与最近观看列表；`F12`：诊断 HUD。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `.\tools\build-vr-home.ps1 -RunSelfTest` → 冒烟测试全部通过并产出 `builds\vr-home\vr-home.exe`，且构建与自测前后 `Assets/_App/Scenes/VrHomeMain.unity` 保持零文件改动（幂等复用已有主场景，不产生随机 `fileID` 噪音）。
- 启动 `vr-home`：检查应用状态处在主页大厅；按 `2` 切入内置浏览器，按 `Home` 回到主页大厅；按 `C` 打开控制中心「硬件与标定」，按 `Esc` 关闭控制中心。
- 截取桌面镜像窗口：可见暗色磨砂玻璃主界面、底部 7 图标 Dock 及展开的一级浮岛/二级设置面板。
### 需要戴头显验证
- 面板在默认约 1.8m 距离、±25° 光学甜区内的文字锐度，小幅扫视静止、大幅转头平滑跟随是否自然。
- 暗色磨砂玻璃与 3 套环境主题（暗夜影院光晕 / 静谧星空 / 纯黑熄灯）在 Pancake 镜片中有无高白眩光。
### 前置条件
- 构建需安装 Unity `2022.3 LTS`；跨应用接力返回需通过 `启动VR空间桌面.bat` / `hvr-shell-host.ps1` 启动（单跑 `vr-home.exe` 退出时不会自动拉起接力目标）。

## 坑点
- 当内置网页输入框或软键盘处于文本输入焦点时（`SuppressKeyboardSelect = true`），字母/空格/回车键会交给输入法打字，此时不要误以为单键快捷键失灵（`Home` / `Esc` 仍可随时退回）。
- `BuildVrHomeBatchMode` 与冒烟自测默认通过 `EnsureVrHomeMainScene()` 幂等复用磁盘已有 `VrHomeMain.unity`；若需在编辑器内强制从代码重新生成主场景资产，请点击顶部菜单 `HVR Glass -> VR 空间桌面 -> 1. 一键生成 VR 空间桌面主场景 (VrHomeMain.unity)`。

相关代码：`apps/vr-home/Assets/_App/Scripts/AppController.cs`（及 `.ControlCenter.cs` / `.Voice.cs` / `.AiAgent.cs`）、`Cinema/VrHomeEmbeddedCinemaHost.cs`、`Cinema/VrSpatialTransitionFader.cs`、`Launcher/VrHomeSessionSnapshot.cs`、`Editor/VrHomeSceneCreator.cs`、`UI/VrHomeDashboardPanel.cs`、`packages/com.hvrglass.player/`、`packages/com.hvrglass.ui/Runtime/Resources/Shaders/HvrSpatialGlassUI.shader`、`HvrAmbientCinemaDome.shader`、`Controls/HvrSlidingPillIndicator.cs`、`Controls/HvrStaggeredRevealGroup.cs`、`Controls/HvrSpatialButton.cs`、`Controls/HvrGlassScrollView.cs`、`Controls/HvrGlassDisclosureGroup.cs`、`System/HvrUnifiedSystemDock.cs`、`HvrControlCenterPanel.cs`、`HvrSpatialVirtualKeyboard.cs`
