# 实景透视与桌面小窗（Passthrough & Desk Portal）

复用 Par-CG012 双目鱼眼摄像头，在底层 D3D11 合成器内直接完成鱼眼正交校正与立体叠加，实现不摘眼镜找水杯、看门口或低头看物理键鼠。

## 子功能
- `passthrough-off`（模式 `0`）：纯 VR 沉浸画面，零额外透视合成开销。
- `full-stereo-passthrough`（模式 `1`）：全景 1:1 双目 3D 实景透视，起身走动、拿水杯无需摘镜。
- `desk-portal`（模式 `2`）：低头混合现实桌面小窗——平视看电影/网页 0% 干扰，低头超过约 `-15°` 时自动在下方浮现真实双手与物理键盘鼠标。
- `opacity-and-tint`：支持透视不透明度（`passthrough_opacity`，有效范围对齐为 `[0.35, 1.00]`）与色调模式（黑白原色 `0` / 青蓝 AR 科技风 `1`）热更新。

## 用户怎么用
- **一键循环切换（关闭 → 全景透视 → 低头看键鼠小窗 → 关闭，`vr-home` / `vr-player` 通用）**：
  - 点击底部共享 Dock 右侧的「透视（眼睛）」图标；
  - 打开一级快捷控制浮岛，点击「实景透视」磁贴；
  - 鼠标**侧键 5**、键盘 `Pause` 键，或 6DoF **右手柄按下摇杆**。
- **语音精准直达**：
  - 「开启透视 / 看看外面」→ 全景 3D 透视；
  - 「看键盘 / 桌面小窗」→ Desk Portal 低头小窗；
  - 「关闭透视」→ 回到纯 VR（支持 8 秒内说「撤销」还原）。

## 怎么验证
### AI 可验（不需要戴头显）
- 在 `vr-home` 或 `vr-player` 按 `Pause`（或触发语音「开启透视」「看键盘」「关闭透视」）→ 检查 `hvr_optics_profile.local.json` 与 `hvr_runtime_telemetry.json` 中 `passthrough_mode` 按 `0 → 2 → 1 → 0` 循环切换，底部 Dock 透视胶囊高亮状态同步变化。
### 需要戴头显验证
- 全景透视下双目立体尺度、左右眼鱼眼校正对齐度是否自然，伸手拿桌面水杯位置是否准确、无明显眩晕。
- Desk Portal 模式下平视前方巨幕时是否完全无透视遮挡，低头看键盘时小窗浮现角度、边缘过渡与键帽清晰度是否顺眼。
### 前置条件
- **必须连接 Par-CG012 6DoF 双目视觉套装**（`VID_12D1:PID_3A09`，且 `uvc_running: true`）。仅接 CV10 166g 裸镜时无物理外置摄像头，透视画面不可用。

## 坑点
- 实景透视画面由底层 OpenXR 合成器直接混叠在最终输出阶段，**Unity 桌面镜像窗口截图里看不到透视实景画面**——AI 自验时应以 `passthrough_mode` 状态字段与遥测 `uvc_running` 为准，不要误判为透视未生效。
- Par-CG012 为 8-bit 灰度双目传感器（兼顾红外追踪），透视画面本身为单色灰度（或青蓝 AR 着色），并非彩色 RGB 画面。

相关代码：`packages/com.hvrglass.core/Runtime/Core/HvrPassthroughRuntimeBridge.cs`、`HvrRuntimeConfigStore.cs`、`native/hvr-openxr-runtime/src/compositor/hvr_d3d11_compositor.cpp`、`hvr_d3d11_compositor_shaders.cpp`
