# 90Hz 合成器、ATW 与防黑屏切场

自研 OpenXR D3D11 合成器负责将应用画面以 90Hz 输出到头显（或桌面预览窗），并在掉帧、加载或应用切换时维持防眩晕保护。

## 子功能
- `compositor-output-modes`：支持 Direct Mode 直出、DXGI Flip-Model 扩展屏高速锁定输出（`DISPLAY\HWV0003` `3200×1600 @ 90Hz`）以及无头显双目桌面预览模式（`preview`）。
- `late-latching-atw`：扫描输出前重采样 1000Hz 最新 IMU 四元数，通过旋转差分矩阵 `R(q_render⁻¹ · q_latest)` 在像素着色器执行 3DoF 球面异步时间扭曲（ATW）。
- `dropped-frame-reprojection`：应用加载卡顿或错过 VBlank 超时时，自动复用 GPU 末帧快照继续按最新头姿重投影，避免画面冻结拖拽或黑闪。
- `hot-reload-profile`：合成器每数帧通过双文件组合时间戳无锁热加载 `hvr_optics_profile.json` + `hvr_optics_profile.local.json`（宽字符路径兼容），光学/透视/平躺参数无需重启即刻生效。
- `hmd-transition-curtain`：跨进程切入独立 VR 游戏期间由 `hvr-hmd-curtain.ps1` 铺设纯黑防闪烁过渡幕布，且 `hvr-shell-host.ps1` 交接等待压至 40ms，不闪露 Windows 桌面壁纸。
- `shader-dxbc-disk-cache`：合成器畸变着色器（VS / PS2D / PS2DArray）按 HLSL 源码 + 编译选项 FNV-1a 64 位哈希落盘缓存 DXBC 字节码（`shader_cache/*.dxbc`），二次及后续冷启跳过 L3 `D3DCompile`，将编译耗时从 ~950ms 降至 <10ms。
- `cross-process-recenter-handoff`：运行时退出或重居中时将当前 `recenter_yaw` 与 XZ 原点偏移原子写入 `hvr_recenter_handoff.json`，15 秒内启动的新 OpenXR 进程自动继承视角方向不偏航。

## 用户怎么用
- **日常启动**：双击根目录 `启动VR空间桌面.bat`（内部调用 `.\tools\hvr-shell-host.ps1`），自动设置局部环境变量 `XR_RUNTIME_JSON` 指向自研运行时并拉起后台守护与过渡黑幕。
- **直接启动播放器 / 指定合成模式**：
  - `.\tools\launch-vr-player-direct.ps1 -VideoPath <视频路径>`
  - 无头显桌面开发预览：`.\tools\launch-vr-player-direct.ps1 -CompositorMode preview`（或 `hvr-shell-host.ps1 -CompositorMode preview`）。
- **实时帧率监控**：应用内按 `F12` 打开诊断 HUD 查看 FPS，或读取运行时遥测。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `.\tools\build-hvr-runtime.ps1 -RunTests` → `TestAtwLateLatchingAndReprojection` 与端到端 Khronos Loader 集成测试通过。
- 启动 `vr-home` 或 `vr-player` 后读取 `hvr_runtime_telemetry.json` → `presented_frames` 持续高速增长；头显 90Hz 输出下稳态 `compositor_fps` 接近 `90.0`，`compositor_output` 反映当前输出通道。
- 从 `vr-home` 点击启动 `vr-player`，观察切换后 `vr-player` 正常接管会话且日志无 D3D11 设备挂起错误。
### 需要戴头显验证
- 快速左右转头时画面是否丝滑锁死在空间中、无边缘撕裂或延迟拖拽感。
- 打开 8K 大片或场景加载瞬间，头显内是否依然能顺畅转头（ATW 末帧快照接管），无闪烁或跳出 Windows 桌面。
- 从主页切入 3D 播放器、再按 `Home` 返回主页的全程是否纯黑柔和过渡、零刺眼白闪。
### 前置条件
- 90.0 FPS 物理扫描与切场黑幕体验需连接 CV10 DP 显示接口（`HUAWEIAV03`）；无头显时可用 `preview` 模式验证渲染合成链路。

## 坑点
- 本方案通过进程级环境变量 `XR_RUNTIME_JSON` 绑定自研运行时，不改写系统注册表默认 OpenXR 运行时；若直接双击 `builds\vr-home\vr-home.exe` 而不走启动脚本，可能会回退到系统里安装的其它 OpenXR 运行时（如 SteamVR）。
- 无头显运行桌面预览模式时，刷新率受桌面显示器 VSync（如 60Hz/144Hz）约束，遥测 `compositor_fps` 不等于 90 属正常现象。
- Unity 启动阶段会先创建并销毁一次探测用 `XrInstance`，运行时日志采用引用计数保护，异常退出时亦自动级联释放残留 `Session` / `Swapchain` / `Space` / `ActionSet`。

相关代码：`native/hvr-openxr-runtime/src/compositor/hvr_d3d11_compositor.cpp`（及 `_output.cpp` / `_shaders.cpp`）、`native/hvr-openxr-runtime/src/hardware/hvr_recenter_handoff.cpp`、`native/hvr-openxr-runtime/src/openxr/hvr_openxr_runtime.cpp`（及 `_session.cpp` / `_actions.cpp`）、`tools/hvr-shell-host.ps1`、`tools/hvr-hmd-curtain.ps1`
