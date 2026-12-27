# VR视频播放器 (`vr-player` · V2)

面向 **HUAWEI VR Glass（CV10，PCVR 模式 `3200×1600 @ 90Hz`）** 开发的自研独立 Unity PCVR 视频播放器。全面复用 `c:\program1\VR\packages\com.hvrglass.*` 共享底层框架，支持 **PC 桌面键鼠模拟 / 3DoF 头瞄 + 鼠标 / 6DoF 双手柄** 三模无缝切换；V2 版本对标 **HereSphere / SKYBOX VR / 4XVR / DeoVR** 商业级方案完成了光学清晰度、立体舒适度、自动格式识别与沉浸播放体验全面升级。

> 行业竞品调研与 V2 架构设计详见：[docs/vr-player-market-research.md](../../docs/vr-player-market-research.md)

---

## 一、 核心架构与 V2 特性

### 1. 解耦的视频解码抽象层 (`IVrVideoBackend`)
- 核心接口：[IVrVideoBackend.cs](Assets/_App/Scripts/Playback/IVrVideoBackend.cs)（统一打开、播放/暂停、Seek、音量、静音、倍速、循环、时长、当前帧纹理与错误回调）。
- **默认后端**：[UnityVideoPlayerBackend.cs](Assets/_App/Scripts/Playback/UnityVideoPlayerBackend.cs)（基于 Unity 原生 WMF GPU 硬解 → `sRGB RenderTexture` + `AudioSource`，开启 `skipOnDrop` 保障 RTX 4070 SUPER 上 4K60 HEVC 稳跑 90Hz / ~1.4ms GPU）。
- **libVLC 8K/MKV/SMB 扩展模板**：[LibVlcVideoBackendTemplate.cs](Assets/_App/Scripts/Playback/Adapters/LibVlcVideoBackendTemplate.cs) 已内置实现 `IVrVideoBackend` + `IVrVideoBackendProvider` 与自动注册钩子（通过 `#if HVR_ENABLE_LIBVLC` 条件编译）；未来导入 `VLC-Unity` 即可零改动替换解码内核。

### 2. 投影、画质锐化与防斗鸡眼立体光学（对标 HereSphere / SKYBOX）
- **单 Pass 投影 + AMD FidelityFX CAS 锐化着色器**：[HvrVrVideoProjection.shader](Assets/_App/Resources/Shaders/HvrVrVideoProjection.shader)
  - 完整支持 OpenXR **`Single Pass Instanced`** 双眼渲染与分屏边界防渗色钳位；
  - **5 种投影模式**：`2D 平面/曲面巨幕` / `180° 半球` / `360° 全景` / `180° 双鱼眼 (MKX200 / RF5.2 / VRCA220)` / **`YouTube EAC 360°`（等角立方体贴图，移植自 MIT `mpv360`）**；
  - **立体控制**：`Mono` / `SBS 左右` / `TB 上下` + `眼序互换 (L/R ↔ R/L)` + **`防晕单眼 2D 模式`（强行双目输出左眼，彻底消除劣质/极近 3D 视差不适）**；
  - **AMD FidelityFX CAS 对比度自适应锐化**：在不放大压缩噪点且不产生立体分屏接缝的前提下，大幅提升折叠短焦镜片下的画面通透度与边缘清晰度（默认 `30%`，`F9`/`F10` 实时调节）；
  - **实时画质调节**：感知亮度 (`Brightness`) / 对比度 (`Contrast`) / 饱和度 (`Saturation`) / Gamma + **渲染超采样清晰度**（`1.00x / 1.15x / 1.25x / 1.40x`，默认 `1.20x`）。
- **实时视线中心 NCC 自动防斗鸡眼对焦（HereSphere 同款核心技术）**：[VrStereoAutofocusEngine.cs](Assets/_App/Scripts/Projection/VrStereoAutofocusEngine.cs) + [HvrStereoDisparityStrip.shader](Assets/_App/Resources/Shaders/HvrStereoDisparityStrip.shader)
  - 每 ~160ms 通过 GPU 异步回读 (`AsyncGPUReadback`) 零阻塞采样当前视线中心的 `128×16` 左右眼亮度条带，使用归一化互相关 (NCC) 估算出当前注视物体的水平视差，平滑叠加到 `_StereoConvergenceRad`；
  - 当视线移向近景人物/物体时自动推远汇聚角、放松双眼内聚，彻底缓解 VR180 近景斗鸡眼与聚焦疲劳（快捷键 `F6` 或播控栏 `自动对焦` 一键开关）。
- **全自由度视角基准调校**：支持俯仰角（`-60° ~ +60°`，支持不低头看下半画面及半躺观影）、偏航角（`±180°`）、地平线滚转校正（`±15°`）、立体汇聚（`±12°`）、眼高微调（`±4°`）与穹顶缩放（`0.70x ~ 1.40x`）。

### 3. 容器级自动识别、单片记忆与媒体工作流
- **零依赖 MP4 `sv3d`/`st3d`/XMP 二进制解析器**：[Mp4VrMetadataParser.cs](Assets/_App/Scripts/Playback/Mp4VrMetadataParser.cs)
  - 毫秒级流式读取 MP4/MOV/M4V 的 Google Spatial Media V2 (`st3d` + `sv3d` -> `equi`/`cbmp`/`mshp`) 与 V1 XMP (`GSpherical`) 原子盒，跳过 `mdat` 媒体块（4GB 大片 `< 2ms` 解析完成）；
  - 结合 [VrVideoFormatDetector.cs](Assets/_App/Scripts/Playback/VrVideoFormatDetector.cs) 实现四级识别：`单片记忆 > MP4 容器元数据 > 文件名关键词 (含 EAC / MKX200 / RF52 / VRCA220) > 2:1 / 1:1 分辨率启发式`。
- **单片参数记忆、断点续播与最近播放**：[VrVideoMemoryStore.cs](Assets/_App/Scripts/Media/VrVideoMemoryStore.cs)
  - 自动持久化至 `%USERPROFILE%\AppData\LocalLow\HvrGlassWorkspace\VR视频播放器\vr-player-memory.json`；
  - 自动记录每部视频的投影/立体/防斗鸡眼/仰角/亮度/锐化配置与播放进度（每 8 秒及暂停/退出时保存，下次打开自动断点续播）；片库内置 **`最近播放`** 列表与进度百分比。
- **多格式外挂字幕引擎与甜区字幕层**：[VrSubtitleEngine.cs](Assets/_App/Scripts/Media/VrSubtitleEngine.cs) + [VrSubtitleOverlay.cs](Assets/_App/Scripts/UI/VrSubtitleOverlay.cs)
  - 纯 C# 解析 `.srt` / `.vtt` / `.ass` / `.ssa`，智能兼容 UTF-8 / UTF-16 / GBK 中文编码，同目录自动匹配（`.zh.srt` / `.chs.srt` / 同名 `.srt` 等）；
  - 独立甜区 World Space Canvas（`1.95m` 光学舒适区，零射线遮挡，高对比描边文字）。
- **同目录自动播放列表 & A-B 片段循环**：[VrPlaylistManager.cs](Assets/_App/Scripts/Media/VrPlaylistManager.cs)，支持上一部/下一部 (`P`/`N`) 与三态 A-B 循环。

### 4. 华为 VR Glass `±25°` 光学甜区 UI 与防误触交互
- 复用 `HvrSweetSpotCanvasFollow` 与 `HvrWorldCanvasPointerBridge`，主播控栏与 14 项滑块设置抽屉全部位于中心 `±25°` 光学清晰区；
- 修复华为驱动虚空静止手柄抢占头瞄与单帧姿态丢帧跳变；隐藏播控栏 (`H` / 鼠标右键) 时激光与准星同步彻底隐藏，不干扰沉浸观影；
- 内置 4 个一键光学预设：`近景防斗鸡眼`、`超清锐化(CAS)`、`半躺仰看(+28°)`、`恢复默认`。

---

## 二、 一键启动与一键打包

- **日常一键启动**：直接双击桌面 **`VR视频播放器`** 快捷方式（或把本地视频直接拖拽到快捷方式图标上），脚本 `tools\launch-vr-player.ps1` 会自动静默拉起华为 PCVR 助手与 SteamVR，并以 `1280×720` 桌面镜像窗口启动头显直出。
- **命令行无界面一键打包**：
  ```powershell
  .\tools\build-vr-player.ps1
  ```
  自动应用 PCVR 推荐配置、启用 OpenXR `Single Pass Instanced`、生成场景并输出 `c:\program1\VR\builds\vr-player\vr-player.exe`。

---

## 三、 操作指南与快捷键全表

| 功能 | VR 手柄 / 头瞄 + 鼠标 | 键盘快捷键 |
| :--- | :--- | :--- |
| 显隐播控栏（激光同步隐藏） | 空白处点击 / **鼠标右键**（头显内） / 侧握键 | **`H`** |
| 播放 / 暂停 | 点击 `播放` / **鼠标中键**（头显内） | **`Space`**（桌面） |
| 快退 / 快进 10 秒 | 摇杆左 / 右 | **`←` / `→`** |
| 音量调节 | 摇杆上 / 下 / **鼠标滚轮** | **`↑` / `↓`** |
| 打开片库 / 系统选片 | 点击 **`片库`** / **`选片`** | **`B`** / **`O`** |
| 上一部 / 下一部 | 点击 **`上一部` / `下一部`** | **`P`** / **`N`** |
| A-B 片段循环 | 点击 **`A-B循环`**（设 A → 设 B → 取消） | — |
| 开关外挂字幕 | 点击 **`字幕`** | **`C`** |
| 切换投影模式 | 点击 `2D` / `180°` / `360°` / `鱼眼` / `EAC` | **`1`** / **`2`** / **`3`** / **`4`** / **`9`** |
| 切换立体 / 防晕单眼 / 互换眼序 | 点击 `单目` / `SBS` / `TB` / `防晕单眼` / `眼序` | **`5`** / **`6`** / **`7`** / **`8`** / **`0`** |
| 自动防斗鸡眼对焦 (NCC) | 点击 **`自动对焦`** | **`F6`** |
| 手动防斗鸡眼汇聚微调 | 设置抽屉 `防斗鸡眼汇聚` 滑块 | **`+` (`=`)** 推远 / **`-`** 拉近 |
| 视野缩放（放大/缩小） | 设置抽屉 `视野缩放` 滑块 | **`PgUp`** / **`PgDn`** |
| 画面高低 / 水平基准（看下半画面/躺看） | 设置抽屉 `高低倾角` / `水平偏航` / `地平滚转` | **`I`/`K`** 或 `Ctrl+↑/↓`（高低）、**`J`/`L`** 或 `Ctrl+←/→`（左右） |
| 按当前视线（含上下倾角）设新基准 | — | **`U`** |
| 恢复水平正前方重居中 | 点击 **`重居中`** | **`R`** |
| 重置防斗鸡眼、缩放与基准 | 设置抽屉 `恢复默认` | **`Backspace`** |
| 实时调节亮度 | 设置抽屉 `画面亮度` 滑块 | **`F7`** 降亮 / **`F8`** 提亮 |
| 实时调节 AMD CAS 锐化 | 设置抽屉 `CAS 锐化` 滑块 | **`F9`** 减弱 / **`F10`** 增强 |
| 播放倍速调节 | 点击 **`倍速`** | **`[`** / **`]`** |
| 切换光学测试图 | 点击 **`测试图`** | **`T`** |
| 强制头瞄+鼠标 / 追踪模式覆盖 | — | **`F5`**（强制头瞄） / **`F1`~`F4`** |
| 90Hz 性能诊断 HUD | 菜单键 (Menu) | **`F12`** |

---

## 四、 未来接入 `libVLC` (8K / MKV / SMB) 指南

本工程已预置完整的适配模板 [LibVlcVideoBackendTemplate.cs](Assets/_App/Scripts/Playback/Adapters/LibVlcVideoBackendTemplate.cs)：
1. 将 **VLC for Unity (Windows x64)** 插件导入 `apps/vr-player/Assets/VLCUnity/`；
2. 在 Unity `Project Settings -> Player -> Scripting Define Symbols` 中新增 `HVR_ENABLE_LIBVLC`；
3. 将场景 `[VR_VideoPlayer]` 上 `AppController` 的 `_preferredBackend` 设为 `VrVideoBackendKind.LibVlc`；
4. 重新运行 `.\tools\build-vr-player.ps1` 即可解锁 8K HEVC/AV1 硬解、MKV/TS 封装与 SMB 局域网直连播放——投影 Shader、AMD CAS 锐化、NCC 自动对焦、甜区 UI 与三模交互**零代码修改**直接生效。
