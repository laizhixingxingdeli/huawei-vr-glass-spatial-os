# AGENTS.md — AI 开发规范

> 本文件写给在本仓库工作的 AI 编程助手。**每次开工前先读完本文件**，并严格遵守。
> 项目由 AI 编写代码，用户负责提需求和实机验收。用户只关心“功能符合预期”，不追求测试覆盖率。

---

## 1. 项目简介与仓库地图

HUAWEI VR Glass（CV10 / Par-CG012 6DoF 套装）在 Windows 11 上的全栈自研 PCVR 方案：C++20 OpenXR 运行时 + 零拷贝原生插件 + Unity 2022.3 空间 OS + Python 语音守护进程。

| 目录 | 内容 | 改这类功能时去这里 |
| :--- | :--- | :--- |
| `native/hvr-openxr-runtime/` | 自研 OpenXR 运行时：HID IMU、UVC 摄像头、Stereo VIO、手柄追踪、ATW 光学合成器 | 追踪、畸变、合成、帧率、黑屏 |
| `native/hvr-vr-browser/` | WebView2 零拷贝浏览器 DLL | 内置浏览器 |
| `native/hvr-desktop-capture/` | DXGI 桌面投屏 + GPU 光标 DLL | 电脑曲面屏 |
| `native/hvr-video-decoder/` | D3D11VA 8K 硬解 DLL | 本地/在线视频解码 |
| `native/hvr-raw-mouse/` | 不抢焦点的原始鼠标 / 蓝牙遥控器 DLL | 鼠标、遥控器输入 |
| `packages/com.hvrglass.core/` | 共享核心：设备档案、硬件桥接、追踪模式 | 多个 App 共用的底层能力 |
| `packages/com.hvrglass.input/` | 统一输入：鼠标 / 键盘 / 凝视 / 语音客户端 | 输入与语音（Unity 侧） |
| `packages/com.hvrglass.ui/` | Spatial UI Kit：磨砂玻璃、浮岛、设置面板、软键盘、诊断 HUD | 共享 UI 组件 |
| `packages/com.hvrglass.toolkit/` | 编辑器工具与自测基座 | 编辑器自动化 |
| `apps/vr-home/` | 空间主页、浏览器屏、电脑屏、标定 | 主页相关功能 |
| `apps/vr-player/` | 8K 3D / VR180 / 360° 播放器 | 播放器相关功能 |
| `apps/vr-playground/` | 沙盒工程 | 实验 |
| `tools/` | 构建、启动、体检脚本；语音守护进程 `hvr-voice-daemon.py` | 构建/启动/语音（Python 侧） |
| `docs/` | 架构与设计文档；`docs/features/` 为功能地图 | 文档 |
| `ROADMAP.md` | 任务清单（正在做 / 下一步 / 想法池 / 技术债 / 已知问题 / 已完成） | 每次开工与合并时更新 |

---

## 2. 工作流规则（必须遵守）

1. **禁止直接在 `main` 上开发。** 每个需求从最新 `main` 新建分支：新功能 `feat/<简短英文名>`，修复 `fix/<简短英文名>`。
2. **开工前**：把任务登记到 `ROADMAP.md` 的「🚧 正在做」，注明分支名。
3. **开发中**：小步提交，每次提交只做一件事，且尽量保持可编译。
4. **交付验收**：满足第 4 节完成标准后，按第 5 节格式向用户汇报，然后**停下等待用户实机验收**。
5. **合并**：**只有用户明确说“合并”后**，才能合并到 `main` 并推送 GitHub。未经同意不得合并 `main`、不得推送 `main`、不得强推（`push --force`）。
6. **合并后**：把任务在 `ROADMAP.md` 中移到「✅ 已完成」对应版本下，删除已合并的功能分支。
7. **打版本标签**：攒够一批功能且用户确认稳定后，先按 `docs/features/README.md` 做全量回归，再打 `vX.Y.0` 标签（用户同意后执行）。
8. 用户提出的需求不清楚时，**先问清楚再动手**。

---

## 3. 提交规则

- 格式：Conventional Commits，`类型(模块): 中文描述`
  - 类型：`feat` 新功能 / `fix` 修复 / `refactor` 重构 / `perf` 性能 / `docs` 文档 / `chore` 杂项 / `test` 测试
  - 模块（固定取值）：`runtime` `browser` `desktop` `decoder` `mouse` `core` `input` `ui` `toolkit` `home` `player` `voice` `tools` `docs`
  - 示例：`feat(player): 支持 EAC 投影`、`fix(runtime): 修复 IMU 静止漂移`
- 一次提交只做一件事；**不得把多个功能混在一次提交里**。
- 提交前检查 `git status`，确认没有误加 venv、日志、构建产物、密钥。
- PowerShell 会把中文弯引号 `“”` 当作字符串定界符，导致 `git commit -m` 的说明被截断。**提交说明一律写入 UTF-8 文件后用 `git commit -F <文件>` 提交**；正文里要引用时用「」。

---

## 4. 完成标准（交给用户验收前必须满足）

1. 改动涉及的模块**能编译通过**（命令见第 7 节）。
2. 改了 `native/hvr-openxr-runtime/` 时，运行 `.\tools\build-hvr-runtime.ps1 -RunTests` 且全部通过。
3. 改了 Unity App 时，构建该 App 并跑冒烟测试（`-RunSelfTest`）。
4. 按 `.agents/skills/verify-hvr/SKILL.md` 做 AI 自验：能用驱动工具验证的尽量验证并留下证据（截图、状态、遥测）。
5. 同步更新 `docs/features/` 中对应的功能文件（新增子功能、按键、坑点等）。
6. **不需要为新功能编写测试**，除非用户要求。不要为了“测试通过”而改测试。

---

## 5. 交付汇报格式

```text
✅ 已自验：
  - <功能点>：<怎么验的>，<证据：截图路径 / 状态值 / 帧率>
👓 需要你戴头显验证：
  - <只有实机才能判断的点，例如清晰度、重影、眩晕、追踪稳定性>
⚠️ 可能影响的已有功能：
  - <功能地图中的文件名 + 子功能>
🧪 怎么试：
  - <启动命令 / 操作步骤 / 快捷键>
📝 已更新功能地图：docs/features/<文件>.md
```

做不到的验证要写明原因（例如“头显未连接”“需要 Par-CG012 套件”），不能省略。

---

## 6. 代码规矩（防止技术债继续变大）

- **不要继续往 `AppController.cs` 里堆代码。** 新功能优先做成独立组件/新文件，由 `AppController` 只负责组装。
- 单个文件超过约 **800 行**时，新增代码必须拆到独立文件。已有超大文件不强制立即重构（见 `ROADMAP.md` 技术债）。
- 两个及以上 App 会用到的能力放 `packages/`，不要在 App 之间复制粘贴。
- Unity 新增文件必须连同 `.meta` 一起提交。
- 保持现有代码风格：C# 遵循 `.editorconfig`；C++20；PowerShell 脚本放 `tools/`。

---

## 7. 常用命令速查

```powershell
# 体检（先跑这个）
.\tools\doctor.ps1

# 原生运行时与插件
.\tools\build-hvr-runtime.ps1 -RunTests        # OpenXR 运行时 + 关键测试
.\tools\build-hvr-desktop-capture.ps1
.\tools\build-hvr-vr-browser.ps1               # 需先 NuGet 恢复 WebView2 SDK 到 native/hvr-vr-browser/third_party/webview2
.\tools\build-hvr-video-decoder.ps1
.\tools\build-hvr-raw-mouse.ps1

# Unity 应用（构建 + 冒烟测试）
.\tools\build-vr-home.ps1 -RunSelfTest
.\tools\build-vr-player.ps1 -RunSelfTest

# 启动
.\启动VR空间桌面.bat                            # 空间主页（会同时拉起语音守护进程）
.\tools\launch-vr-player-direct.ps1 -VideoPath <视频>
```

---

## 8. 禁止事项

- 不提交密钥与本地配置：`config/hvr_ai_assistant.json`、`.env`、Cookie。
- 不提交 Python 虚拟环境（`tools/.*-venv/`）、日志、遥测 JSON、`builds/` 构建产物、Unity `Library/` 等生成目录。
- 不删除或放宽 `.gitignore` 中的安全条目。
- 不修改系统级 OpenXR 运行时注册、驱动或注册表，除非用户明确要求。
- 不在用户未同意时合并、推送、强推、改写已推送的历史。
