# 伴随式语音 · 全双工对话、多模态视觉 AI 与同声双语字幕

当用户提出开放问题、跨步场景需求或外语观影需求时，路由至全双工流式大模型与视觉管线，支持边想边说、随时插话打断与实时同声双语字幕。

## 子功能
- `full-duplex-barge-in`：头显麦克风通过 WebSocket（`17891`）持续推流至本地守护进程（KWS + Silero VAD + 实时回声消除）；LLM 按句流式返回并由本地 Kokoro TTS 抢跑合成播报，播报中用户开口或按 `Esc` 即可立刻打断（Barge-In）。
- `multimodal-screen-and-passthrough`：支持截取当前 VR 观影画面或 Par-CG012 实景透视画面送入多模态视觉大模型；说「这个演员穿的什么」「翻译眼前这句话」「桌面上有什么」等隐式视觉指代会自动触发截屏识图。
- `live-bilingual-subtitles`：看无字幕生肉外语片或 YouTube 视频时，监听系统扬声器回环音频（Loopback），自动识别外语并流式翻译，在视野甜区叠加原文+中文双语悬浮字幕（`HvrLiveSubtitleOverlay`），支持设为常驻。
- `ai-scene-macro-undo`：一句话下达复合场景指令（如「我要躺着看片了」自动联动平躺模式 + 调暗灯光 + 合适屏幕距离），并支持说「撤销」一次性整体还原全部多步状态。
- `context-and-profile-memory`：AI 自动感知当前帧率、追踪模式、最近观看片单与网页标题，并持久化记住用户习惯偏好。

## 用户怎么用
- **首次配置 AI Key**：运行 `.\tools\configure-ai-assistant.ps1`（或复制 `config\hvr_ai_assistant.example.json` 为 `config\hvr_ai_assistant.json` 填入 API Key，热生效无需重启；也可在 VR 二级设置「语音与 AI」中点击在桌面打开配置）。
- **视觉问答与闲聊**：唤醒或按 `F2` / 侧键 4 后直接问：「帮我看看画面里写的什么意思」「推荐一部科幻片并在 B 站搜一下」。
- **实时同声双语字幕**：播放外语视频或浏览网页视频时说「开启双语字幕 / 开启实时翻译字幕」（可追说「双语字幕常驻显示」或「关闭双语字幕」）。

## 怎么验证
### AI 可验（不需要戴头显）
- 运行 `tools\.asr-venv\Scripts\python.exe tools\test_full_duplex_voice.py`（若环境就绪）验证全双工引擎协议；检查 `http://127.0.0.1:17890/health` 状态正常。
- 触发「开启双语字幕」意图 → 应用状态中 `live_subtitles_enabled` 置为 `true`，`HvrLiveSubtitleOverlay` 挂载激活；触发「关闭双语字幕」后关闭。
### 需要戴头显验证
- AI 流式语音回复的首句响应延迟、Kokoro 音色自然度，以及在 AI 说话中途直接开口插话能否在半秒内干净打断不串音。
- 实时双语字幕在外语对白密集片段的准确率、延迟与甜区悬浮位置是否遮挡画面主体。
### 前置条件
- 云端对话与多模态识图需配置有效 `config/hvr_ai_assistant.json` 与外网连接；看实景识物还需连接 Par-CG012 摄像头。

## 坑点
- `config/hvr_ai_assistant.json` 含有真实 API Key，已在 `.gitignore` 严格忽略，任何时候不得强制 `git add -f` 提交。

相关代码：`services/hvr-voice/hvr_voice/`（`cloud_assistant.py`、`fd_session.py`、`fd_models.py`、`fd_aec_splitter.py`；兼容入口 `tools/hvr-voice-daemon.py`、`tools/hvr_full_duplex_engine.py`）、`packages/com.hvrglass.input/Runtime/Voice/HvrVoiceAssistantService.cs`（及 `.Daemon.cs` / `.FullDuplex.cs`）、`packages/com.hvrglass.ui/Runtime/Diagnostics/HvrLiveSubtitleOverlay.cs`
