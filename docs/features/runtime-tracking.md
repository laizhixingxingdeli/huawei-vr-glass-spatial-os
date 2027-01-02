# 运行时追踪与重居中

负责头显（CV10 裸镜 3DoF / Par-CG012 6DoF）与原装双手柄的姿态、空间位置解算及全系统三维重居中。

## 子功能
- `bare-3dof-imu`：CV10 裸镜（166g 模式）1000Hz USB HID IMU 姿态融合、**9 轴磁力计水平罗盘 PI 锁偏航**（含磁异常剔除 `[15, 95] uT`）与颈部枢轴补偿。
- `cv10-temple-buttons`：CV10 镜腿硬件按键（`VID_12D1:PID_1092/107E`, `UsagePage=0x000C` Consumer Control）非独占监听，支持音量+ / 音量- / 模式键事件及**音量+与音量-同时按 / 模式键长按 ≥0.55s 原生重居中**。
- `kb4-factory-calibration`：Par-CG012 双目独立 **Kannala-Brandt KB4** 鱼眼畸变模型（含右目非单调曲线自动自愈）、出厂 IMU 线性误差补偿、板载 Flash 标定指纹查询（`Cmd 0x2A`）及 1000Hz `PoseRingBuffer` 精确时间延迟对齐（头显 `-29.865ms` / 手柄 `-32.0ms`）。
- `stereo-vio-6dof`：Par-CG012 双鱼眼 UVC 相机（15fps SLAM 帧，左右独立 KB4 反投影）+ 1000Hz IMU 线性加速度预积分的 AVX2 双目视觉惯性 6DoF 定位。
- `dual-controller-6dof`：Par-CG012 原装双手柄 100Hz/250Hz IMU + 30fps 红外短曝光帧 **16-LED 刚体直接 2D 重投影 SE(3) PnP（Huber-IRLS LM + 双目/单目外翼 + 30° 偏航初值引导）+ 12 状态 ESKF**（出视野自动回退 3DoF 手臂模型，支持默认关闭、可在设置内实时开关的硬件震动与低电量 ≤15% 告警）。
- `openxr-action-bindings`：标准 OpenXR Action 绑定（Oculus Touch / Vive / Simple 配置）、空间速度 `XrSpaceVelocity` 与手柄触感输出。
- `unified-recenter`：水平偏航与俯仰（含平躺天花板锚点）同步重居中，跨运行时与应用生效。
- `tracking-mode-detect`：Unity 侧自动识别 6DoF / 3DoF / 头瞄 / 桌面模拟模式，并在诊断 HUD 与标定面板展示状态（含 KB4/Flash 来源、9 轴锁偏航、机身键在线、手柄 PnP RMS 像素精度与低电提示）。

## 用户怎么用
- **自动接入**：插上头显（及可选 Par-CG012 套件），通过 `.\启动VR空间桌面.bat` 启动即自动识别硬件形态；唤醒原装手柄时自动拉起 UVC 红外追踪。
- **重居中（`vr-home` / `vr-player` 通用）**：
  - 鼠标中键**长按 ≥ 0.42 秒**（光标出现环形进度）；
  - 键盘按 `R`（曲面电脑屏内也可按 `F4`）；
  - 6DoF 左手柄**按下摇杆**，CV10 镜腿**同时按音量+与音量-**或**长按模式键 ≥ 0.55 秒**，一级快捷浮岛点击重居中，或语音说「重新居中 / 归位」。
- **开关 6DoF VIO 与手柄震动**：控制中心 → 二级设置「硬件与标定」→ 开关 Stereo-VIO 6DoF 或切换「手柄震动：关/开」（默认静音关闭，热写入 `hvr_hid_protocol.local.json`），或语音说「开启/关闭 6DoF」。
- **查看状态**：按 `F12` 开关诊断 HUD，或按 `C`（在 `vr-home`）打开「硬件与标定」查看 IMU、KB4/Flash 标定源、9 轴锁偏航、机身键、双手柄电量/LED 数/PnP 重投影 RMS（px）。
- **命令行硬件诊断**：`.\native\hvr-openxr-runtime\build\hvr-hw-probe.exe --all --controllers 5`（追加 `--haptic` 可显式触发测试震动脉冲）。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `.\tools\build-hvr-runtime.ps1 -RunTests` → 全部 C++ 运行时测试（含 Stereo VIO、双手柄红外 6DoF、OpenXR Action 管线）通过。
- 启动应用后读取 `hvr_runtime_telemetry.json` → 检查 `tracking_source`、`hid_connected`、`hid_packets` 递增；接 Par-CG012 时 `uvc_running: true`、`vio_inliers > 0`；手柄在线时 `ctrl_left_connected` / `ctrl_right_connected`、`ctrl_left_battery`、`ctrl_left_6dof` 更新。
- 按 `R` 或长按鼠标中键 → `hvr_hid_protocol.local.json` 中 `recenter_nonce` 加 1，应用状态朝向归零，且热重载不覆盖当前 `reclined_mode` 状态。
### 需要戴头显验证
- 转头与侧倾时画面是否跟手、无漂移或果冻感；6DoF 前后俯身视差是否自然、静止时有无微晃。
- 双手柄在视野内移动与指向 UI 是否精准，移出摄像头视野再移回时 3DoF ↔ 6DoF 切换是否平滑无跳变。
- 坐姿与平躺姿态下长按中键重居中后，主界面是否正好停在自然视线正中。
### 前置条件
- 基础 C++ 测试无需硬件；实机遥测验证需连接 CV10 头显，6DoF 与手柄验证需连接 Par-CG012 套件及配对手柄。

## 坑点
- Par-CG012 摄像头以 45fps 交替输出 15fps SLAM 帧与 30fps 红外手柄帧，纯暗室环境会影响头部 VIO 特征点（`vio_features`），但不影响手柄红外 LED 定位。
- `vr-player` 中按 `F5` 会强制切到头瞄准星覆盖模式（提示按 `F1` 恢复自动），排错追踪模式时注意是否误触。

相关代码：`native/hvr-openxr-runtime/src/hardware/hvr_factory_calibration.cpp`、`hvr_controller_pnp_eskf.cpp`、`hvr_cv10_buttons.cpp`、`hvr_imu_tracker.cpp`、`hvr_stereo_vio.cpp`、`hvr_controller_tracker.cpp`、`native/hvr-openxr-runtime/src/openxr/hvr_openxr_actions.cpp`、`packages/com.hvrglass.core/Runtime/Core/HvrTrackingModeDetector.cs`
