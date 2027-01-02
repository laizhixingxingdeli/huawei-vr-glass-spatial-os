# 播放器 · 8K 硬解播控与字幕

基于自研 `hvr_dxva_player.dll`（D3D11VA 4 槽显存预读环 + 独立 Pacer 呈帧线程）的 8K 60fps 10-bit 零拷贝硬解、播控栏、倍速、外挂字幕与纯影院隐藏模式。

## 子功能
- `d3d11va-zero-copy-decoder`：原生硬解 8K 60fps 10-bit HEVC / AV1 / H.264，通过 D3D11 KeyedMutex 零拷贝共享纹理送入 Unity（不兼容源自动由 `VrHybridVideoBackend` 回退备用解码后端）。
- `fast-seek-and-pacing`：4 槽显存预读 + 4 秒音频缓冲 + 独立 Pacer 控帧，高码率长片冷启与跨分钟跳转毫秒级响应、零掉帧。
- `playback-controls-speed`：播放/暂停、快进/快退、音量/静音、0.25×–3.0× 倍速与跳过片头。
- `srt-subtitle-overlay`：自动匹配同目录 `.srt` 字幕（含 UTF-8 / BOM / 双语文本）并渲染于立体舒适深度平面。
- `pure-cinema-hud-hide`：一键隐藏播控胶囊与底部 Dock，进入零 UI 干扰的纯黑巨幕观影。
- `shared-player-package`：核心播放、投影、字幕、单片记忆与播控逻辑已抽离至共享包 `packages/com.hvrglass.player/`，同时支持 `vr-home` 同进程原地热切与 `builds\vr-player\vr-player.exe` 独立薄壳启动（共享同一份 `vr-player-memory.json` 观看记忆）。

## 用户怎么用
- **键盘快捷键（`vr-player`）**：
  - `Space`：播放 / 暂停（非头瞄模式下）；
  - `←` / `→`：快退 / 快进；`↑` / `↓`：增大 / 减小音量；
  - `[` / `]`：降低 / 提高播放倍速；
  - `C`：开关外挂 SRT 字幕；
  - **鼠标中键短按（< 0.42s）** 或 `H`：显隐播控栏与 Dock（纯影院模式）；
  - `F7` / `F8`：亮度 `-` / `+`；`F9` / `F10`：锐化 `-` / `+`。
- **语音直控**：
  - 「暂停 / 继续播放」「快进 30 秒 / 快退 2 分钟」「跳过片头」「1.5 倍速」；
  - 「声音大一点 / 静音」「打开字幕 / 关闭字幕」「影院熄灯 / 隐藏界面」。
  - 调完音量/亮度等参数后 **5 秒内无需再次唤醒**，可直接连续说「再大一点 / 太亮了」。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `.\tools\build-hvr-video-decoder.ps1` → `hvr_dxva_player.dll` 编译通过（设置 `$env:HVR_TEST_8K_VIDEO` 后加 `-RunTests` 可跑 8K 首帧与跳转基准）。
- 带 `-VideoPath` 启动 `vr-player`：状态显示正在播放且进度递增；按 `Space` 暂停、再按 `Space` 恢复；按 `→` 进度向前跳跃；按 `H` 或鼠标中键短按后 HUD 隐藏状态翻转。
### 需要戴头显验证
- 8K 60fps 高动态画面平移时帧步进（Pacing）是否绝对均匀无微卡顿、音画同步是否精准。
- 外挂 SRT 字幕在 3D/VR180 画面前方的立体深度是否舒适、不与前景物体发生刺眼深度冲突。
### 前置条件
- 8K 10-bit 60fps 硬解需显卡支持 D3D11VA HEVC/AV1 硬件加速（如 RTX 30/40 系）。

## 坑点
- 打开二级完整设置或 4 步双目标定向导时，底部播控栏会自动柔和淡出以避免两层玻璃文字重叠透字；关闭抽屉后播控栏自动恢复。

相关代码：`packages/com.hvrglass.player/Runtime/Session/HvrCinemaPlayerController.cs`（及 `.Playback.cs` / `.Voice.cs` / `.AiAgent.cs` / `.ControlCenter.cs`）、`apps/vr-player/Assets/_App/Scripts/AppController.cs`（薄壳入口）、`native/hvr-video-decoder/src/hvr_dxva_player.cpp`、`packages/com.hvrglass.player/Runtime/Playback/VrDxvaVideoBackend.cs`、`VrHybridVideoBackend.cs`、`UI/VrPlayerControlBar.cs`（及 `.Layout.cs`）、`Media/VrSubtitleEngine.cs`
