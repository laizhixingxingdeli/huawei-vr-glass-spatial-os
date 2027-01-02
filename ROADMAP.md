# ROADMAP

> 任务清单。AI 开工前把任务登记到「🚧 正在做」，用户说“合并”后移到「✅ 已完成」。
> 「✅ 已完成」按版本分组，同时充当更新日志。规则详见 [AGENTS.md](AGENTS.md)。

---

## 🚧 正在做

- [ ] 影院同进程秒切与跨进程快切优化：下沉 `packages/com.hvrglass.player/` 共享包、`vr-home` 内置同进程 3D 影院模式（平滑淡入淡出 + 浏览器静音保活）、`vr-player` 薄壳化，以及跨进程快切（DXBC Shader 磁盘缓存、15s 跨进程视角继承、离场状态恢复与宿主交接提速）（分支 `feat/unified-cinema-and-fast-handoff`）

## 📋 下一步

- [ ] VR 钢琴追踪（分支 `feat/vr-piano`；草稿已在本地 `tools/vr-piano-tracker/`、`tools/launch-vr-piano-cam.ps1`，尚未提交）

## 💡 想法池（以后再说）

- （在这里记录想到但暂时不做的点子）

## 🧹 技术债（分阶段处理，不赶功能时做）

- （暂无）

## 🐞 已知问题

- （暂无）

## ✅ 已完成

### 未发布（`main`，v0.1.0 之后）

- 输入与浏览器：新增共享 VR 2D 表面点击防抖锁点器 `HvrSurfaceClickStabilizer`，修复手柄扳机在内置 B 站浏览器与曲面电脑屏点击时因手抖被误判为拖拽吞掉 `click` 的问题并修正 `Move/Down/Up` 事件顺序；为 Par-CG012 四档离散扳机与侧握键增加迟滞锁存触发（第 2 档 `>=0.45` 锁存触发、回到第 0 档 `<=0.15` 释放）
- 空间 UI 与视觉打磨：基于 UI Atlas 规范升级共享磨砂玻璃着色器（指针局部聚焦描边、点击波纹、语音/AI 聆听与思考态流转彩边）与影院穹顶暗夜极光光幕；补齐空间卡片 ±3.2° 光学安全 3D 微倾、共享 Dock 与控制中心 5 分类滑动标签指示器、轻度 Dock 邻近放大、片库/长文惯性拖拽滚动、平滑手风琴展开、主页与浮岛交错入场、顶栏呼吸脉冲状态环及滑入轻提示
- 运行时与控制中心：全硬件能力拉满——接入 Par-CG012 双目独立 Kannala-Brandt KB4 鱼眼标定（含右目非单调曲线自愈）、出厂 IMU 线性补偿、板载 Flash 指纹查询（`Cmd 0x2A`）与 1000Hz `PoseRingBuffer` 精确时延对齐（头显 `-29.865ms` / 手柄 `-32.0ms`）；升级双手柄 16-LED 刚体直接 2D 重投影 SE(3) PnP（双目 + 单目外翼）与 12 状态 ESKF；启用头显 1000Hz 线加速度预积分、CV10 裸镜 9 轴磁力计 PI 锁偏航与镜腿硬件按键（组合键/长按重居中）；控制中心新增手柄震动默认静音热开关与全硬件状态遥测（低电/PnP RMS/KB4+Flash）
- 主页与工具：消除 `VrHomeMain.unity` 构建与冒烟自测时的无意义随机 `fileID` 重生变更（幂等复用已有主场景、内存校验一键建场逻辑、保护增量构建缓存，并在 `git worktree` 副工作树构建时跳过覆写桌面快捷方式）
- 架构与稳定性加固：运行时光学/HID 配置改为「只读默认模板 + 稀疏 `*.local.json` 本地覆盖层」（跨进程共享读锁、组合哈希戳按需热同步、隔离个人瞳距/平躺设置）；修复 OpenXR 多实例日志引用计数、宽字符路径与 `xrDestroyAction` 悬垂绑定；将 C++ 运行时/合成器、C# 双应用 `AppController` 与语音服务全部拆分为 `<800` 行子模块，并将 Python 语音守护进程与全双工引擎独立至 `services/hvr-voice/`（补齐 `requirements.txt` 与 `tools/` 兼容入口）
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
