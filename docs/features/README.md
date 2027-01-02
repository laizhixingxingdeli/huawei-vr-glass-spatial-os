# HVR Spatial OS 功能地图与回归清单

行为级功能清单，替代大量细粒度单元测试：
- **AI 编程助手**：改动某个模块时只读对应的功能文件，明确已有行为、验证入口、取证标准与坑点；功能变更必须在同一次提交内同步更新对应文件。
- **实机验收与发版回归**：打 `vX.Y.0` 版本标签前，按本页从上到下的顺序逐项过一遍，最后跑完 `multi-surface-journeys.md`。

---

## 基线前置条件

1. **构建新鲜度**：先运行 `.\tools\doctor.ps1`（或 `.\tools\hvr-ctl.ps1 doctor`），确认不存在 `STALE`（DLL / `.exe` 比源码旧）及残留进程。对着旧构建测出的结果无效。
2. **走真实用户路径**：优先通过注册快捷键、鼠标中键、UI 面板或真实语音通道触发，再通过 `hvr_app_state.json`、`hvr_runtime_telemetry.json`、配置文件变化与镜像窗口截图取证。
3. **诚实标注跳过项**：无头显连接、无 Par-CG012 6DoF 套件、无双 6DoF 手柄或未配置云端 AI Key 时，AI 必须明确说明阻塞原因，覆盖最接近的可用路径，并把光学清晰度、双目合像、眩晕感等列为「👓 需要你戴头显验证」。

---

## 全量回归顺序（从底向上）

### 1. 运行时与光学显示
- [runtime-tracking.md](runtime-tracking.md)：CV10 裸镜 3DoF / Par-CG012 双目 VIO 6DoF、双手柄 6DoF 光学追踪、三维重居中。
- [optics-calibration.md](optics-calibration.md)：超采样、短焦反畸变与色差、0–700° 近视不等像配平、4 步 Nonius 双目标定向导。
- [compositor-atw.md](compositor-atw.md)：90Hz 合成器、1kHz Late-Latching、3DoF 硬件 ATW、掉帧末帧重投影与切应用黑幕保护。

### 2. 空间 OS 与生产力（`vr-home` & 共享框架）
- [home-shell.md](home-shell.md)：空间主页、共享悬浮 Dock、一级快捷浮岛、二级 5 分类设置、虚拟软键盘与应用接力。
- [input.md](input.md)：不抢焦空间鼠标、中键短按/长按、蓝牙遥控器、6DoF 双手柄交互与全局快捷键。
- [passthrough.md](passthrough.md)：Par-CG012 全景 3D 实景透视与低头桌面小窗（Desk Portal）。
- [browser.md](browser.md)：90Hz 零拷贝内置 WebView2 影院浏览器、持久化登录、一键送 3D 影院与网页深度语音控制。
- [desktop-screen.md](desktop-screen.md)：90Hz 零拷贝 DXGI 曲面电脑巨幕、GPU 硬件光标与 HDR 映射。

### 3. 8K 3D 影院播放器（`vr-player`）
- [player-library.md](player-library.md)：纯 VR 内选片器、本地媒体库、断点续播记忆与播放列表。
- [player-playback.md](player-playback.md)：D3D11VA 8K 10-bit 零拷贝硬解、播控栏、SRT 字幕、倍速与纯影院隐藏模式。
- [player-stereo.md](player-stereo.md)：2D / VR180 / 360° / 鱼眼 / EAC、SBS / TB、NCC 自动防斗鸡眼、防晕单眼与 88° 平躺模式。
- [player-online.md](player-online.md)：剪贴板在线流直播、16MB 滑动窗口并发预读代理与浏览器无缝接力。

### 4. 伴随式语音与多模态 AI
- [voice-local.md](voice-local.md)：本地毫秒级规则直控、唤醒/免唤醒、5 秒连续微调窗、8 秒语音撤销与安静退下。
- [voice-ai.md](voice-ai.md)：全双工流式对话与插话打断、多模态截屏看屏/看实景、实时双语同声字幕与场景宏撤销。

### 5. 独立空间应用与跨功能端到端场景
- [vr-piano.md](vr-piano.md)：90Hz 机械键盘 3D 空间钢琴、24 复音实时合成器、5 首内置曲谱瀑布流与练琴等待模式。
- [multi-surface-journeys.md](multi-surface-journeys.md)：浏览器搜片直送 3D 影院、平躺观影 + 语音微调 + 透视喝水、应用切换零闪屏回退。

---

## 功能文件统一契约

每个功能文件（`multi-surface-journeys.md` 除外）固定使用以下四个二级标题：
1. `## 子功能`
2. `## 用户怎么用`
3. `## 怎么验证`（分「AI 可验」「需要戴头显验证」「前置条件」）
4. `## 坑点`
