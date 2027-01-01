# ROADMAP

> 任务清单。AI 开工前把任务登记到「🚧 正在做」，用户说“合并”后移到「✅ 已完成」。
> 「✅ 已完成」按版本分组，同时充当更新日志。规则详见 [AGENTS.md](AGENTS.md)。

---

## 🚧 正在做

- [ ] 代码检视问题修复与超大文件模块化拆分（分支 `fix/code-review-hardening`，已完成全部修复、模块化拆分与 AI 自验，待实机验收合并：P1 配置竞态与本地覆盖层 / Logger 引用计数 / 宽字符路径、P2 参数对齐 / 关键异常日志 / 超大单文件拆分、P3 OpenXR 句柄级联清理）

## 📋 下一步

- [ ] VR 钢琴追踪（分支 `feat/vr-piano`；草稿已在本地 `tools/vr-piano-tracker/`、`tools/launch-vr-piano-cam.ps1`，尚未提交）

## 💡 想法池（以后再说）

- （在这里记录想到但暂时不做的点子）

## 🧹 技术债（分阶段处理，不赶功能时做）

- [x] 拆分 `apps/vr-player/Assets/_App/Scripts/AppController.cs`（已拆分为 5 个 `<620` 行 `partial class` 子文件）
- [x] 拆分 `apps/vr-home/Assets/_App/Scripts/AppController.cs`（已拆分为 4 个 `<620` 行 `partial class` 子文件）
- [x] 语音服务独立到 `services/hvr-voice/`：`hvr-voice-daemon.py`、`hvr_full_duplex_engine.py` 模块化拆分至 `<790` 行子模块并补齐 `requirements.txt`（`tools/` 保留向后兼容入口）
- [x] 拆分 `HvrVoiceAssistantService.cs`、`HvrVoiceIntentParser.cs`（均已拆分为 `<740` 行 `partial class` 子文件）
- [x] `native/hvr-openxr-runtime/config/hvr_optics_profile.json` 会被程序运行时写入个人设置（瞳距、平躺、透视），却被 git 跟踪 → 已改为「只读默认模板 + `.gitignore` 忽略的 `*.local.json` 本地覆盖层」
- [ ] `apps/vr-home/Assets/_App/Scenes/VrHomeMain.unity` 每次构建/冒烟测试都会被重新生成，产生几百行无意义的 fileID 变化 → 改为构建时生成到临时位置，或不再跟踪该场景文件

## 🐞 已知问题

- （暂无；原本地修改瞳距后 `Optics profile values match CV10` 单测失败问题已在 `fix/code-review-hardening` 通过 `*.local.json` 覆盖层解决）

## ✅ 已完成

### 未发布（`main`，v0.1.0 之后）

- 工具与自验：新增跨应用状态上报 `HvrAppStateReporter`、扩展 `tools/doctor.ps1` 旧构建/硬件体检、新增 `tools/hvr-ctl.ps1` 自动化驱动工具与 `.agents/skills/verify-hvr/SKILL.md` 验证技能
- 工程管理：新增 `AGENTS.md` 开发规范、`ROADMAP.md` 任务清单、`docs/features/` 行为级功能地图（15 篇 + 回归索引），并将两个 Unity 应用自测精简为轻量冒烟测试
- 运行时：Par-CG012 双手柄 6DoF 追踪器（250Hz IMU + 红外 LED 光学定位 + 硬件震动）
- 运行时：完整 OpenXR Action 绑定、交互配置切换、空间速度与手柄震动
- 输入：Unity 端适配双手柄 6DoF（触感反馈、防误转、手柄状态显示）
- 语音：全双工流式语音引擎（KWS/VAD、回声消除、插话打断、本地 Kokoro TTS、whisper-turbo）
- 语音：扩展本地意图（退下休眠、隐式视觉指代、同音纠错）+ 实时双语字幕悬浮层
- 主页：网页深度语音控制、双语字幕、AI 场景宏一键撤销
- 播放器：双语字幕、跳过片头、5 秒连续微调窗、AI 场景宏一键撤销
- 工具：统一忽略所有 Python 虚拟环境目录

### v0.1.0（2026-12-27）

- 自研 C++20 OpenXR 1.0 运行时：HID IMU + UVC + AVX2 Stereo VIO、1kHz Late-Latching + 3DoF ATW、短焦光学合成器（RGSS / CAS / IGN / 近视配平）
- 90Hz 零拷贝内置浏览器（WebView2）与曲面电脑屏（DXGI + GPU 光标）
- 8K 10-bit D3D11VA 零拷贝播放器：VR180 / 360° / 鱼眼 / EAC、SBS / TB、防斗鸡眼、平躺模式
- 暗色磨砂玻璃 Spatial UI Kit：Dock、快捷浮岛、二级设置、中文软键盘、4 步双目标定向导
- 双轨语音（本地直控 + 云端多模态视觉 AI）、实景透视与 Desk Portal
