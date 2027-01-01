# 光学画质与双目标定

针对 CV10 短焦折叠光路（Pancake）提供的超采样、反畸变、0–700° 双目近视不等像电子配平与 4 步双目标定向导。

## 子功能
- `supersampling-msaa`：单眼渲染倍率调节（配合 `HvrDisplayGovernor` 自适应 2×/4× MSAA 与禁用 HDR 降带宽）。
- `pancake-undistort`：K1/K2/K3 桶形反畸变、独立 R/G/B 横向色差校正、光心偏移（`lens_center_offset_x/y`）与渐晕边缘柔化。
- `cas-ign-color`：4-tap RGSS 抗锯齿采样、CAS 对比度自适应锐化、8-bit IGN 蓝噪去暗场色带，以及亮度/对比度/Gamma/视觉预设。
- `myopia-diopter-balance`：左右眼独立 0–700° 近视度数输入与不等像电子缩放配平（消除左右屈光旋钮度数不同导致的画面大小差异）。
- `nonius-calibration-wizard`：4 步 Nonius 游标十字分眼双目黄金标定向导（清焦配平 → 零眼压十字合像 → 方格反畸变 → 等大配平与瞳距 IPD）。
- `optical-test-chart`：内置光学畸变、色阶与合像标定测试图。

## 用户怎么用
- **控制中心调节（`vr-home` / `vr-player` 通用）**：
  - 一级快捷浮岛：直接拖动亮度滑块；拖动任意画质/光学滑块时面板自动淡化至 15% 透明（幽灵透视模式）以便实时看清画面变化。
  - 二级设置 →「显示与舒适」：锐化、对比度/Gamma、视觉预设（标准 / 高清锐化 / 夜间护眼）、左右眼 0–700° 近视度数配平。
  - 二级设置 →「硬件与标定」（`vr-home` 按 `C` 直达）：超采样倍率、瞳距 IPD（52–76mm）、反畸变 K1、光心偏移、恢复 CV10 推荐默认。
- **4 步双目标定向导**：控制中心 / 播控设置中打开「双目标定向导」，按第 1～4 步引导微调并保存。
- **快捷键与语音**：`vr-player` 内按 `T` 呼出光学测试图，`F7`/`F8` 微调亮度，`F9`/`F10` 微调锐化；语音可说「亮度调高一点」「瞳距调到 65」「左眼近视 300 度右眼 450 度」。

## 怎么验证
### AI 可验（不需要戴头显）
- 在 UI、语音或桥接层修改 IPD / 亮度 / 锐化 / 近视度数 → 检查 `native/hvr-openxr-runtime/config/hvr_optics_profile.local.json`（在只读模板 `hvr_optics_profile.json` 之上叠加，已被 `.gitignore` 忽略）中 `ipd_meters`、`brightness`、`sharpness`、`left_diopter_deg`、`right_diopter_deg` 原子更新，且 `hvr_runtime_telemetry.json` 在约 100ms 内同步反映新值（如 `left_optical_zoom`、`right_optical_zoom`）。
- 在 `vr-player` 按 `T` → 应用状态切换至测试图，桌面镜像窗口截图可见标准方格与色阶靶。
### 需要戴头显验证
- 4 步向导第 2 步左眼青蓝与右眼琥珀游标十字是否在无眼压放松状态下自然重合。
- 第 3 步转头扫视时方格横竖线条是否笔直、边缘无紫绿彩边与果冻泳动感。
- 左右眼近视度数相差较大时，配平后双眼画面大小是否一致、久看无酸胀感。
### 前置条件
- 需连接 CV10 头显进行实机光学合像验收；用户需先将镜筒底部物理屈光旋钮调至单眼最清晰位置。

## 坑点
- 运行时光学与追踪个人配置统一写入本地覆盖层 `*.local.json`（如 `hvr_optics_profile.local.json`），请勿手动改写 git 跟踪的默认出厂模板 `hvr_optics_profile.json`；`reclined_mode` 亦以光学配置作为唯一真值数据源。
- 超采样倍率调得过高（如 >1.8×）再叠加 8K 60fps 解码会增加显卡负载，自适应 MSAA 会在高倍率下自动从 4× 降为 2× 保 90Hz。

相关代码：`native/hvr-openxr-runtime/src/compositor/hvr_d3d11_compositor.cpp`（及 `_shaders.cpp` / `_output.cpp`）、`packages/com.hvrglass.ui/Runtime/System/HvrBinocularCalibrationWizard.cs`、`packages/com.hvrglass.core/Runtime/Core/HvrRuntimeConfigStore.cs`、`HvrPassthroughRuntimeBridge.cs`
