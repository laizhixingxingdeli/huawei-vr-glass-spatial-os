# 伴随式语音 · 本地快轨直控

基于本地毫秒级确定性意图引擎（`HvrVoiceIntentParser`）的沉浸式语音控机：不压低电影原声、`<1ms` 语义路由、支持连续微调窗与 8 秒语音撤销。

## 子功能
- `local-fast-intent-router`：本地正则+槽位提取直控透视、平躺、重居中、亮度/锐化/瞳距/近视度数、播控/倍速/精确秒数跳转、3D 投影/分屏切换、B站/YouTube 免打字搜片。
- `asr-homophone-normalizer`：内置 VR 专有词汇同音字纠错（如把「铜具/从距→瞳距」「躺砍魔室→躺看模式」「从影→重影」「快点30秒→快进30秒」）。
- `wake-and-manual-trigger`：支持唤醒词（「小艺小艺 / 眼镜助手 / 语音助手」）常驻免按键唤醒，也支持按键/鼠标侧键单次触发。
- `continuous-finetune-window`：执行调节亮度、音量、进度等动作后自动开启 **5 秒免唤醒连续微调窗**，可直接追说「再高一点 / 小一点」。
- `voice-undo-safety-net`：任何本地语音修改均在底部浮现确认胶囊，**5–8 秒内说「撤销 / 撤回一下 / 还原刚才」**一键恢复修改前状态。
- `quiet-dismiss`：误唤醒或说完后说「不用了 / 退下 / 下去吧 / 闭嘴」，助手立即静默收起不啰嗦。

## 用户怎么用
- **后台自动拉起**：通过 `启动VR空间桌面.bat` 或 `launch-vr-player-direct.ps1` 启动时，自动使用 `tools\.asr-venv` 在后台通过兼容入口 `tools/hvr-voice-daemon.py` 拉起 `services/hvr-voice/` 服务（HTTP `17890` + 全双工 WS `17891`）。
- **触发方式**：
  - 开启唤醒词时直接说：「小艺小艺，亮度调高一点」「眼镜助手，快进 1 分半」；
  - 按键直呼（无需说唤醒词）：键盘 `F2`、鼠标**侧键 4**、6DoF 手柄 `B`/`Y` 键、蓝牙遥控器语音键，或点击底部 Dock 翡翠绿麦克风图标。

## 怎么验证
### AI 可验（不需要戴头显）
- 请求 `http://127.0.0.1:17890/health` → 返回 JSON 健康状态且包含 `full_duplex_ws` 就绪标志。
- `vr-home` 与 `vr-player` 冒烟测试校验 `HvrVoiceIntentParser` 解析通过；运行中按 `F2` 可见语音悬浮 HUD（`HvrVoiceFloatingHud`）进入倾听态。
### 需要戴头显验证
- 头显内置双麦克风在电影外放音量正常时的唤醒率、回声抑制效果，以及快轨执行时提示音是否轻柔不打断观影沉浸感。
### 前置条件
- 本地已就绪 `tools\.asr-venv` Python 虚拟环境与语音模型（默认优先 GPU `whisper-large-v3-turbo`）；无需云端 API Key 即可使用全部本地快轨指令。

## 坑点
- 若未通过启动脚本而是单独直接双击运行 `.exe`，后台可能未启动 `hvr-voice-daemon.py`，此时点击麦克风会提示守护进程未连接。

相关代码：`packages/com.hvrglass.input/Runtime/Voice/HvrVoiceIntentParser.cs`（及 `.Rules.cs` / `.Extractors.cs`）、`HvrVoiceUndoManager.cs`、`packages/com.hvrglass.ui/Runtime/Diagnostics/HvrVoiceFloatingHud.cs`、`services/hvr-voice/`（兼容入口 `tools/hvr-voice-daemon.py`）
