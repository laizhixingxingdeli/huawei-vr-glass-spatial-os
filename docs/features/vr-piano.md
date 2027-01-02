# HVR 空间钢琴（`apps/vr-piano`）

面向 HUAWEI VR Glass CV10（90Hz OpenXR）+ 物理机械键盘的沉浸式 3D 钢琴演奏与瀑布流音游。

---

## 子功能

1. **宽幅三八度 3D 钢琴与双套动态键帽映射**：36 键宽幅立体键床（`C4–B6` 21 白键 + 15 黑键，总宽约 `1.09m`），三八度按青蓝/薄荷绿/琥珀金分色，按下带深键程铰链、发光材质与动态光柱；默认采用「三排白键（`Z-M` / `A-J` / `Q-U`，按住 `Shift` 弹黑键）」，按 `K` 可实时切换回「DAW 黑白键」布局且 3D 键帽字母同步刷新。
2. **高反馈 VR 声光粒子动效（`PianoVisualEffects` + 律动舞台）**：敲键与音符命中时触发对象池零 GC 星火粒子喷涌、判定线 3D 扩散冲击光环、判定条律动加粗脉冲、舞台后方 21 根弧形音律均衡器波纹柱与两侧霓虹光柱联动，顶部 HUD 带判定文字弹性缩放弹出、进度条与发光延音胶囊。
3. **零外部依赖 24 复音实时合成器 + 实时伴奏乐队（`PianoAudioSynth` + `PianoBackingBand`）**：基于 Unity `OnAudioFilterRead` 的零 GC 实时立体声钢琴 DSP 与实时伴奏（弦乐和弦垫音 + 低音贝斯 + 4/4 与 3/4 轻柔流行鼓组），伴奏随歌曲倍速自动同步且不变调，按 `F8` 随时开关。
3. **内置 6 首经典曲谱与 3D 音符瀑布流**：
   - 《起风了 (主歌+副歌 C调，默认首曲)》《小星星》《欢乐颂》《卡农 C 调》《千与千寻 · 永远同在》《梦中的婚礼 (进阶精选)》；
   - 三种玩法模式：**自由演奏** / **节奏打歌**（`PERFECT / GOOD / MISS` 判定 + 连击得分准确率） / **练琴等待**（音符落到判定线时暂停并高亮目标键，按对后继续）；
   - 支持 **自动演示模式（`F9`）**、倍速调节（`0.5x–1.5x`）与升降八度（`-` / `=`）。
4. **暗夜星空音乐厅舞台与空间 HUD**：低眩光深空背景、两侧霓虹光柱、慢速旋转星阵与悬浮暗色 HUD；支持一键重居中及高度/距离微调。
5. **伴随式语音助手（`PianoVoiceController`）**：接入系统共享 `HvrVoiceAssistantService` 与悬浮语音 HUD（免唤醒常驻或按 `F2` / 鼠标侧键 4 / 手柄 `B`/`Y` 触发），支持口头点歌（「起风了」「卡农」）、精确调倍速（「0.8倍速」「慢一点」「原速」）、开关伴奏（「关闭伴奏 / 打开伴奏」）、切模式、自动演示、重居中、回主页与云端自由问答，说话时自动轻柔压低琴声与伴奏音量。

---

## 用户怎么用

1. 构建与冒烟自测：`.\tools\build-vr-piano.ps1 -RunSelfTest`
2. 启动（自研 OpenXR 直连，零 SteamVR）：
   - 通过空间主页一键进入：启动 `vr-home`（`.\tools\hvr-shell-host.ps1`）→ 点击大厅右下「空间钢琴」卡片或按数字键 `3`；弹完按 `Home` 或 `Esc` 自动返回空间主页；
   - 独立启动（戴头显直出）：`.\tools\launch-vr-piano-direct.ps1`
   - 独立启动（桌面预览窗调试）：`.\tools\launch-vr-piano-direct.ps1 -CompositorMode preview`
3. 弹奏键位与快捷键：
   - **默认「三排白键」布局**（类似自由钢琴 / 原神琴，盲打最顺手）：
     - 低八度 `C4–B4`：`Z X C V B N M`
     - 中八度 `C5–B5`：`A S D F G H J`（正好落在 F/J 盲打凸点上）
     - 高八度 `C6–B6`：`Q W E R T Y U`
     - 黑键：按住 `Shift` + 对应白键（键帽标为 `^Z`、`^A`、`^Q` 等）
   - **按 `K` 切换「DAW 黑白键」布局**：低八度 `Z-M / S D G H J`，高八度 `Q-P / 2 3 5 6 7 9 0`
   - **延音踏板**：按住 `Space`｜**升降八度**：`-` / `=`
   - **开始/暂停**：`Enter`｜**切模式**：`Tab`｜**切歌**：`←` / `→`｜**调倍速**：`[` 减速 / `]` 加速（或小键盘 `-` / `+`，`0.5x–1.5x`）｜**伴奏乐队开关**：`F8`｜**自动演示**：`F9`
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
