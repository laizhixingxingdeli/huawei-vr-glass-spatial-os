# HVR 空间钢琴（`apps/vr-piano`）

面向 HUAWEI VR Glass CV10（90Hz OpenXR）+ 物理机械键盘的沉浸式 3D 钢琴演奏与瀑布流音游。

---

## 子功能

1. **两八度 3D 钢琴与键帽映射**：25 键立体键床（`C4–C6` 15 白键 + 10 黑键），每个琴键表面直接印有机械键盘对应键帽字母，按压时带物理下沉铰链、高亮光柱与命中闪光。
2. **零外部依赖 24 复音实时合成器（`PianoAudioSynth`）**：基于 Unity `OnAudioFilterRead` 的零 GC 实时立体声钢琴 DSP，支持延音踏板（`Space`）、左右声场展开与软限幅防削波。
3. **内置 5 首经典曲谱与 3D 音符瀑布流**：
   - 《小星星》《欢乐颂》《卡农 C 调》《千与千寻 · 永远同在》《梦中的婚礼 (进阶精选)》；
   - 三种玩法模式：**自由演奏** / **节奏打歌**（`PERFECT / GOOD / MISS` 判定 + 连击得分准确率） / **练琴等待**（音符落到判定线时暂停并高亮目标键，按对后继续）；
   - 支持 **自动演示模式（`F9`）**、倍速调节（`0.5x–1.5x`）与升降八度（`-` / `=`）。
4. **暗夜星空音乐厅舞台与空间 HUD**：低眩光深空背景、两侧霓虹光柱、慢速旋转星阵与悬浮暗色 HUD；支持一键重居中及高度/距离微调。

---

## 用户怎么用

1. 构建与冒烟自测：`.\tools\build-vr-piano.ps1 -RunSelfTest`
2. 启动（自研 OpenXR 直连，零 SteamVR）：
   - 通过空间主页一键进入：启动 `vr-home`（`.\tools\hvr-shell-host.ps1`）→ 点击大厅右下「空间钢琴」卡片或按数字键 `3`；弹完按 `Home` 或 `Esc` 自动返回空间主页；
   - 独立启动（戴头显直出）：`.\tools\launch-vr-piano-direct.ps1`
   - 独立启动（桌面预览窗调试）：`.\tools\launch-vr-piano-direct.ps1 -CompositorMode preview`
3. 弹奏键位与快捷键：
   - **低八度 `C4–B4`**：白键 `Z X C V B N M`，黑键 `S D G H J`
   - **高八度 `C5–C6`**：白键 `Q W E R T Y U I`，黑键 `2 3 5 6 7`
   - **延音踏板**：按住 `Space`｜**升降八度**：`-` / `=`
   - **开始/暂停**：`Enter`｜**切模式**：`Tab`｜**切歌**：`←` / `→`｜**变速**：`[` / `]`｜**自动演示**：`F9`
   - **重居中**：`F5` 或鼠标中键｜**高度微调**：`↑` / `↓`｜**距离微调**：`PgUp` / `PgDn`｜**返回主页 / 退出**：`Home` / `Esc`

---

## 怎么验证

### 前置条件
- 已编译 `builds/vr-piano/vr-piano.exe` 与 `native/hvr-openxr-runtime/build/hvr_openxr_runtime.dll`。

### AI 可验
- 运行 `.\tools\build-vr-piano.ps1 -RunSelfTest`，确认 `VrPianoSelfTest` 全部 `[PASS]`（主场景生成、5 首内置曲谱音域覆盖、25 键 3D 键床、3 音和弦离线音频块 peak ∈ (0.05, 1.0]）且成功产出 `builds/vr-piano/vr-piano.exe`。
- 以 `-CompositorMode preview` 启动 `vr-piano.exe`，确认进程存活、无崩溃日志、镜像窗渲染正常；发送 `F9` 启动自动演示并截图取证。

### 需要戴头显验证
- CV10 佩戴后的双目合像清晰度、键帽字母在光学甜区内的可读性、90Hz 瀑布流下落顺滑度。
- 真实机械键盘盲弹手感、延音踏板听感与空间高度/距离舒适度。

---

## 坑点

- **桌面模拟器按键冲突**：`HvrDesktopSimulator` 默认监听 `W/A/S/D/Q/E/R` 用于漫游和重居中，因此在 `vr-piano` 中必须在 `AppController.Start()` 开启 `HvrUnifiedInputManager.SuppressKeyboardSelect = true`（退出时恢复 `false`），确保弹奏 `Q/W/E/R/S/D` 不会导致视角漂移。
- **Shader 剥离**：无界面打包必须在 `VrPianoSceneCreator.EnsureAlwaysIncludedShaders` 显式保留 `Standard`、`Sprites/Default`、`Unlit/Color`、`HvrGlass/SpatialGlassUI` 等着色器，避免独立 `.exe` 出现紫红材质。
