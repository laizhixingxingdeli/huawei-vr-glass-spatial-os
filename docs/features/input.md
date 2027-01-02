# 统一输入（空间鼠标 · 键盘 · 遥控器 · 手柄 · 凝视）

将不抢焦原始空间鼠标、键盘快捷键、蓝牙语音遥控器、原装 6DoF/3DoF 手柄与头瞄准星融合为统一的射线与系统动作。

## 子功能
- `non-hijack-raw-mouse`：基于 `hvr_raw_mouse.dll`（Win32 `WM_INPUT`）读取全局原始鼠标位移、按键与滚轮，默认不锁死也不抢占 Windows 桌面光标焦点。
- `middle-button-protocol`：全系统统一鼠标中键协议——**短按（< 0.42s）**显隐 UI/播控栏，**长按（≥ 0.42s）**三维重居中/吸天花板；**原生右键 100% 释放**给网页与电脑桌面菜单（在播放器抽屉打开时右键可关闭抽屉）。
- `mouse-side-buttons`：鼠标侧键 4 一键唤起语音，侧键 5 一键切换实景透视；滚轮滚动 UI 列表与网页。
- `controllers-and-haptics`：Par-CG012 6DoF 双手柄（及 3DoF 肘部运动学手柄）射线点击（4 档扳机迟滞触发 + 2D 巨幕点击锁点防抖，避免悬空扣扳机手抖被网页吞掉点击）、Grip 抓屏拖移、摇杆滚动/缩放、双光束软键盘打字；硬件震动默认关闭（静音），可在「硬件与标定」面板或 `hvr_hid_protocol.local.json`（`enable_controller_haptics` / `haptics_intensity_scale`）中随时热开关；指向 UI 或上下推摇杆时自动抑制误转视角。
- `cv10-temple-buttons`：CV10 机身镜腿硬件按键（音量+ / 音量- / 模式键）非独占 HID 监听，支持「音量+ 与 音量- 同时按」及「模式键长按 ≥ 0.55s」触发原生重居中。
- `bt-remote-and-gaze`：小米蓝牙遥控器（方向键焦点导航、OK 确认、返回键、语音键）与无外设头瞄准星模式。

## 用户怎么用
- **空间鼠标（全系统通用）**：直接移动鼠标控制空间激光准星；左键点击/拖动滑块；滚轮上下滚动；中键短按显隐 UI、长按重居中；侧键 4 语音；侧键 5 透视。
- **可选光标停靠**：按 `Ctrl + Shift + M` 可按需开关将系统光标停靠在预览窗中央（窗口失焦自动释放，默认关闭）。
- **6DoF 双手柄按键**：扳机点击；侧握键（Grip）抓取窗口移动；`A`/`X` 显隐 UI；`B`/`Y` 触发语音；左摇杆按下重居中；右摇杆按下切换透视。手柄硬件震动默认关闭，可在 `vr-home` 按 `C` 进入「硬件与标定」点击「手柄震动：关/开」热切换。
- **CV10 机身按键**：镜腿音量+ 与 音量- 同时按，或长按模式键 ≥ 0.55 秒，可直接触发原生视角重居中。
- **通用键盘热键**：`F2` 触发语音；`Pause` 切换实景透视；`R` 重居中；`U` 切换平躺模式；`Home` 回主页；`Esc` 关闭浮层/返回；`F12` 诊断 HUD。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `.\tools\build-hvr-raw-mouse.ps1` → `hvr_raw_mouse.dll` 编译通过。
- 在运行中的 `vr-home` 或 `vr-player` 发送鼠标中键短按 → UI 显隐状态翻转；发送中键长按（≥ 0.5s）→ `recenter_nonce` 递增。
- 按 `F2` → 语音监听状态激活；按 `Pause` → `hvr_optics_profile.json` 中 `passthrough_mode` 切换。
### 需要戴头显验证
- 移动空间鼠标时准星阻尼与灵敏度是否顺手，同时操作物理桌面或内置网页右键菜单是否无冲突。
- 躺姿盲操蓝牙遥控器或鼠标中键长按重居中时，环形进度反馈与震动提示是否清晰易感知。
### 前置条件
- 鼠标/键盘验证无额外硬件门槛；遥控器与原装双手柄验证需对应外设已蓝牙/套件连接。

## 坑点
- AI 驱动工具模拟键盘或中键时，需先把镜像窗口置为前台（`vr-home` 会检查 `IsSelfOrEmbeddedBrowserForeground()` 防止你在其它软件打字时误触发 VR 快捷键）。
- 3DoF 凝视（头瞄）模式下 `Space` / `Enter` 会映射为点击确认（`keySelect`），因此在 `vr-player` 中仅非头瞄模式下 `Space` 才是单纯暂停/播放。

相关代码：`native/hvr-raw-mouse/`、`packages/com.hvrglass.input/Runtime/Rig/HvrUnifiedInputManager.cs`、`HvrThreeDofKinematics.cs`
