# HUAWEI VR Glass Spatial OS (`huawei-vr-glass-spatial-os`)

面向 **HUAWEI VR Glass（CV10，3200×1600 @ 90Hz PCVR）** 与 **6DoF 视觉套装（Par-CG012）** 打造的完全自研空间操作系统与 OpenXR 运行时工作区——**零 SteamVR 依赖、零华为 PCVR 助手依赖**，Win11 即插即用。

---

## 核心特性

### 1. 自研 C++20 OpenXR 1.0 运行时与光学合成器 (`native/hvr-openxr-runtime`)
- **硬件直连驱动**：原生 1000Hz USB HID IMU 采集（兼容 CV10 裸镜 `12D1:107E` 与 Par-CG012 `12D1:3A09`）+ UVC 640×480 双目摄像头 + AVX2 Stereo VIO 6DoF 追踪。
- **短焦光学定制渲染**：4-tap RGSS + CAS 锐化 + 8-bit IGN 抖动去色带 + 可调 RGB 色差与 K1/K2/K3 反畸变。
- **Late-Latching + 3DoF 异步时间扭曲（ATW）**：每帧扫描前重采样 1kHz IMU 最新姿态做硬件球面重投影，并在掉帧或空帧加载时自动重投影 GPU 末帧快照。
- **独家光学舒适度能力**：双目近视不等像电子配平（0–700°）、4 步 Nonius 引导式双目标定向导、实景透视与低头桌面小窗（Desk Portal）。

### 2. 统一暗色磨砂玻璃空间 OS (`packages/com.hvrglass.*` + `apps/vr-home`)
- **空间主页 & 统一交互**：暗色磨砂玻璃 Spatial UI Kit（SDF 圆角/追光高光/柔和影院光晕）、共享底部 Dock、一级快捷控制浮岛、二级 5 分类设置面板、轻量中文拼音虚拟软键盘、中键统一显隐/重居中（完全释放原生右键）。
- **90Hz 零拷贝内置影院浏览器 (`native/hvr-vr-browser`)**：原生嵌入式 WebView2（支持 B 站 / YouTube 持久化登录与一键送入 3D 影院），采用 D3D11 KeyedMutex 共享纹理零拷贝直传 Unity 渲染线程。
- **90Hz 零拷贝曲面电脑屏 (`native/hvr-desktop-capture`)**：DXGI Desktop Duplication + HDR 映射 + GPU 硬件光标叠加，D3D11 共享纹理零拷贝直传。
- **双轨伴随式语音 & 多模态 AI**：`<1ms` 本地意图直控 + 云端视觉多模态问答（看屏/看桌面/字幕翻译）+ 8 秒语音撤销安全网。

### 3. 8K 10-bit 硬件零拷贝 3D/VR 播放器 (`native/hvr-video-decoder` + `apps/vr-player`)
- **D3D11VA 4 槽显存预读硬解**：支持最高 8K 60fps 10-bit HEVC/AV1/H.264，独立 Pacer 呈帧线程与 KeyedMutex 跨设备 VRAM 零拷贝。
- **全格式与防眩晕**：2D / VR180 / 360° / 鱼眼 / EAC、左右 SBS / 上下 TB、自动防斗鸡眼 2D NCC 实时视差对齐、平躺 88° 吸天花板、纯 VR 内选片、16MB 并发预读在线流代理与 CUDA 纯显存硬编缓存。

---

## 目录结构

```text
├── native/
│   ├── hvr-openxr-runtime/        # 自研 C++20 OpenXR 1.0 运行时、HID/UVC/VIO、D3D11 ATW 合成器
│   ├── hvr-vr-browser/            # 90Hz 零拷贝嵌入式 WebView2 VR 影院浏览器 DLL
│   ├── hvr-desktop-capture/       # 90Hz 零拷贝 DXGI 桌面投屏 + GPU 光标 DLL
│   ├── hvr-video-decoder/         # 8K 10-bit 4 槽显存预读 D3D11VA 零拷贝解码器 DLL
│   └── hvr-raw-mouse/             # 空间鼠标原始输入桥接 DLL
├── packages/                      # Unity 共享 UPM 包（core / input / ui / toolkit）
├── apps/
│   ├── vr-home/                   # HVR Spatial OS 空间主页、浏览器与电脑曲面屏
│   ├── vr-player/                 # 8K 3D / VR180 / 360° 本地与在线影院播放器
│   └── vr-playground/             # 共享框架验证与开案沙盒工程
├── config/
│   └── hvr_ai_assistant.example.json  # 语音与多模态 AI 配置模板（复制为 hvr_ai_assistant.json 填入 Key）
├── tools/                         # 一键编译、自测与启动脚本 (PowerShell)
└── docs/                          # 架构与硬件接入文档
```

---

## 快速构建与测试（Windows x64 + MSVC 2022 + Unity 2022.3 LTS）

```powershell
# 1. 编译并测试自研 OpenXR 运行时 (65 项 C++ 自动化测试)
.\tools\build-hvr-runtime.ps1 -RunTests

# 2. 编译并测试三大零拷贝原生插件 DLL
.\tools\build-hvr-desktop-capture.ps1 -RunTests
.\tools\build-hvr-vr-browser.ps1 -RunTests      # 需先通过 NuGet 恢复 WebView2 SDK 至 native/hvr-vr-browser/third_party/webview2
.\tools\build-hvr-video-decoder.ps1             # 可选：设置 $env:HVR_TEST_8K_VIDEO 后加 -RunTests 跑 8K 实测

# 3. Unity 自动化自测与打包
.\tools\build-vr-home.ps1 -RunSelfTest
.\tools\build-vr-player.ps1 -RunSelfTest
```

> 如需启用云端语音与多模态 AI，请将 `config/hvr_ai_assistant.example.json` 复制为 `config/hvr_ai_assistant.json` 并填入自己的 API Key（真实配置文件已加入 `.gitignore`，不会提交至仓库）。
