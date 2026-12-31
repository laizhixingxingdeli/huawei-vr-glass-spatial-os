---
name: verify-hvr
description: "驱动运行中的 HVR Spatial OS（vr-home / vr-player / 自研 OpenXR 运行时）完成行为级 AI 自验：构建新鲜度体检、启动、发送真实按键/鼠标中键、等待状态达成、截图与遥测取证。"
---

# Verify HVR Spatial OS

本技能用于在改动代码后，按 `docs/features/` 功能地图驱动真实的 `vr-home.exe` / `vr-player.exe` 与自研 OpenXR 运行时（`hvr_openxr_runtime.dll`）进行行为级自验与取证。

驱动入口：`.\tools\hvr-ctl.ps1`（运行 `.\tools\hvr-ctl.ps1 help` 查看完整参数）。

---

## 标准自验五步流

1. **定位功能地图**：根据改动模块阅读 `docs/features/` 下对应的功能文件（跨模块改动同时阅读 `docs/features/multi-surface-journeys.md`）。
2. **先跑 `doctor` 防旧构建**：
   ```powershell
   .\tools\hvr-ctl.ps1 doctor -Strict
   ```
   - 任何标记为 `[STALE]` 或 `[MISSING]` 的目标必须先按提示重编（对着旧构建截的图不算证据）。
   - 同时确认头显（`CV10` / `Par-CG012`）是否在线：头显未插时，后续 `launch` 传 `-CompositorMode preview` 使用双目光学畸变桌面预览模式运行。
3. **启动并走真实用户路径操作**：
   - 使用注册快捷键（`press`）、鼠标中键短按显隐 UI（`click middle`）、中键长按重居中（`hold middle 0.65`）驱动应用，不要绕过用户路径直接改内存或伪造状态文件。
   - 状态切换属于异步渲染，一律使用 `wait-state <字段>=<期望值>` 等待可观察终态，避免盲目固定 `sleep`。
4. **多维取证（截图 + 状态 + 遥测 + 日志）**：
   - `screenshot`：保存窗口画面到临时/构建目录作为视觉证据（支持 `-Window preview` 截取双目畸变合成窗，或 `-Window unity` 截取单眼清晰镜像窗）；
   - `state` / `wait-state`：确认 `builds/hvr_app_state.json` 状态字段与磁盘配置文件（如 `hvr_optics_profile.json`、`recenter_nonce`）真实生效；
   - `telemetry`：确认 `hvr_runtime_telemetry.json` 中 `presented_frames`、`compositor_fps`、`tracking_source` 正常；
   - `logs`：确认运行时日志与 Unity `Player.log` 无未捕获异常或零拷贝降级错误。
5. **清理退出**：
   ```powershell
   .\tools\hvr-ctl.ps1 stop
   ```

---

## 典型自验命令示例

### 示例 1：验证空间主页 ↔ 内置浏览器切换与控制中心
```powershell
.\tools\hvr-ctl.ps1 doctor -Strict
.\tools\hvr-ctl.ps1 launch home -CompositorMode preview
.\tools\hvr-ctl.ps1 wait-state app=vr-home active_surface=Home
.\tools\hvr-ctl.ps1 press 2
.\tools\hvr-ctl.ps1 wait-state active_surface=Browser
.\tools\hvr-ctl.ps1 screenshot builds\verify-home-browser.png -Window unity
.\tools\hvr-ctl.ps1 press Home
.\tools\hvr-ctl.ps1 wait-state active_surface=Home
.\tools\hvr-ctl.ps1 press C
.\tools\hvr-ctl.ps1 wait-state control_center_open=true
.\tools\hvr-ctl.ps1 stop
```

### 示例 2：验证 3D 播放器投影切换、测试图、中键显隐 UI 与平躺模式
```powershell
.\tools\hvr-ctl.ps1 launch player -CompositorMode preview
.\tools\hvr-ctl.ps1 wait-state app=vr-player
.\tools\hvr-ctl.ps1 press T
.\tools\hvr-ctl.ps1 wait-state active_surface=TestPattern
.\tools\hvr-ctl.ps1 press 2
.\tools\hvr-ctl.ps1 wait-state projection=VR180
.\tools\hvr-ctl.ps1 press 6
.\tools\hvr-ctl.ps1 wait-state stereo=SBS
.\tools\hvr-ctl.ps1 screenshot builds\verify-player-vr180.png -Window preview
.\tools\hvr-ctl.ps1 click middle
.\tools\hvr-ctl.ps1 wait-state hud_visible=false
.\tools\hvr-ctl.ps1 telemetry
.\tools\hvr-ctl.ps1 stop
```

---

## 证据门槛与已知边界（必须诚实汇报）

- **不接受“看，能启动”的空洞截图**：必须触发本次改动对应的功能路径，同时展示状态变化（`state` / `telemetry`）与画面证据。
- **前台焦点约束**：`press`、`click`、`hold` 会将 Unity 窗口切到前台发送真实系统输入，自验执行期间不要与用户的键鼠操作并发争抢。
- **AI 无法替代戴头显验收的边界**（交付汇报中必须列在 `👓 需要你戴头显验证`）：
  - 短焦镜片光学清晰度、色差、边缘果冻感、双目近视配平与 Nonius 零眼压合像舒适度；
  - 90Hz 物理面板转头 ATW 跟手度与眩晕感；
  - Par-CG012 实景透视双目尺度（透视由底层合成器叠加，`-Window unity` 镜像中不可见，需结合 `passthrough_mode` 状态与真机或 `-Window preview`）；
  - 未插入 CV10 / Par-CG012 / 原装双手柄时的真实硬件传感链路（需明确说明硬件离线原因）。
- **汇报格式**：严格遵循根目录 `AGENTS.md` 第 5 节的 5 段交付模板。
