# 市面成熟 VR 视频播放器深度调研与自研升级方案 (`vr-player` V2)

本文档基于对市面上最成熟的 6 款商业/主流 PCVR 与一体机视频播放器（**HereSphere**、**SKYBOX VR**、**4XVR**、**DeoVR**、**Pigasus VR**、**Whirligig**）以及底层解码内核与光学渲染技术的系统调研，提炼出针对 **HUAWEI VR Glass（CV10，3200×1600 @ 90Hz，固定 61.5mm 瞳距折叠短焦光学）** 最高价值的工程能力，并作为 `apps/vr-player` 持续自研迭代的架构蓝图。

---

## 一、 市面成熟 VR 播放器横向对比矩阵

| 维度 | HereSphere（光学标杆） | SKYBOX VR（交互/易用标杆） | 4XVR（极客硬解标杆） | DeoVR（流媒体/VR180标杆） | Pigasus / Whirligig | **本自研 `vr-player` 对标策略** |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **投影覆盖** | 2D / 180° / 360° / 鱼眼 (MKX200 / RF5.2 / VRCA220) / EAC / 自定义镜头曲线 | 2D / 180° / 360° | 2D / 180° / 360° / MVC 3D 原盘 | 2D / 180° / 360° / 鱼眼 FOV | 多种球面/柱面/桶形 | **已全覆盖**：2D 曲面巨幕 / 180° / 360° / 双鱼眼 (180°/190°/200°/220° 预设) / **YouTube EAC 360°** |
| **画质锐化与清晰度** | 顶级（自适应锐化 + 超采样 + 精细色彩） | 良好（偏柔和） | 极高（高码率无压缩损失） | 良好 | 常规 | **已落地**：单通道 **AMD CAS 对比度自适应锐化** + 感知空间亮度/对比度/饱和度/Gamma + RTX 4070S **1.0x~1.4x 超采样** |
| **防斗鸡眼 / 立体舒适度** | **行业最强**：手动汇聚 + 眼高 + 滚转 + 缩放 + **实时互相关 Autofocus 自动对焦** | 仅基础距离/缩放（无动态汇聚） | 基础立体调节 | 汇聚 / 缩放 / 高度 / 倾斜 | 手动参数 | **全面对标 HereSphere**：手动汇聚 (`±12°`) + 眼高对齐 (`±4°`) + 水平滚转 (`±15°`) + 视野缩放 (`0.7x~1.4x`) + **实时视线中心 NCC 自动防斗鸡眼对焦引擎** + 一键「防晕单眼」 |
| **格式自动识别** | 文件名标签 + 容器元数据 | 文件名 + 容器元数据 + 自动猜测 | 容器元数据 + 3D 原盘识别 | 平台元数据 + 文件名 | 文件名 | **四级优先级识别**：① 单片历史记忆 → ② **纯 C# MP4 `sv3d`/`st3d`/XMP 原子解析** → ③ 文件名标签 → ④ 分辨率+路径推断 |
| **记忆与片库体验** | 单片参数记忆 + 断点续播 + 时间戳 + A-B 循环 | 断点续播 + 播放列表 + 极简高颜值暗室 UI | 大容量本地/外接盘 + SMB/WebDAV | 在线门户 + 列表 | 基础文件夹 | **已落地**：单片全参数记忆 + **自动断点续播** + 最近播放历史 + 同目录自动播放列表（上/下一部）+ **A-B 片段循环** |
| **字幕能力** | `.srt/.ass/.ssa` + 3D 深度/字号/高度可调 | 自动加载同名 `.srt/.vtt` | 常见外挂/内封字幕 | 基础字幕 | 基础 `.srt` | **已落地**：纯 C# 零依赖 **`.srt / .vtt / .ass`** 解析（UTF-8/中文编码自适应），甜区无重影 VR 字幕叠加，可调字号与高度 |
| **解码内核** | 定制硬解管线 | OS 原生 + FFmpeg 兜底 | 深度定制硬解 (MVC/8K) | 定制硬解 | DirectShow / Media Foundation | **MVP**: Unity WMF 硬解（4070S 已实测 4K 60fps HEVC 仅 1.4ms）；**扩展口**: `IVrVideoBackend` + `VLC-Unity (libVLC)` / `FFmpeg` 无痛热插拔 |

---

## 二、 针对华为 VR Glass (CV10) 的关键技术洞察

1. **为什么 CV10 特别需要「自动防斗鸡眼（Autofocus）+ 手动汇聚 + 单眼防晕」？**
   - 华为 VR Glass 采用固定物理瞳距（约 `61.5mm`）与固定短焦折叠光路虚像焦面（约 `1.8m~2.0m`）。
   - VR180 拍摄双摄基线通常为 `63~65mm`，当被摄主体距离镜头仅 `25~50cm` 时，双目水平视差高达 `8°~15°`，人眼晶状体被迫对焦在 `1.8m` 却要向内斗鸡眼汇聚到 `30cm`（强烈辐辏调节冲突 VAC）。
   - **解法**：借鉴 HereSphere 的实时视差估计算法，我们在 GPU 端每 `160ms` 沿当前视线中心采样极小的 `128×16` 左右眼亮度条，通过 `AsyncGPUReadback`（零主线程卡顿）计算归一化互相关（NCC）水平视差，平滑驱动逐眼水平汇聚偏移，近景自动放松双眼，远景平滑回零；同时保留 `=`/`-` 手动叠加微调与一键「防晕单眼」保底。

2. **为什么 RTX 4070 SUPER + 3200×1600 强烈建议开启「CAS 锐化 + 1.25x 超采样」？**
   - 实测 `vrcompositor.txt` 数据：当前播放器在 90Hz 模式下 GPU 单帧耗时仅 **`1.40ms`**（距离 `11.1ms` 预算还有近 **87% 的 GPU 算力富余**）。
   - 在 `HvrVrVideoProjection.shader` 单 Pass 内加入 5 抽头 **Contrast Adaptive Sharpening（CAS，严格限定在单眼 UV 边界内防 SBS/TB 中缝渗色）**，配合 `1.25x` 超采样，可显著弥补压缩视频模糊与短焦透镜微弱柔化，文字与发丝细节清晰度提升立竿见影。

3. **为什么自研 MP4 `sv3d` / `st3d` / XMP 二进制解析是成熟播放器的标配？**
   - YouTube VR、Insta360、Canon EOS R5C VR180、Qoocam 等导出的 MP4 文件通常将立体与球面信息写入 Google Spherical Video V2 规范的 `moov -> trak -> mdia -> minf -> stbl -> stsd -> avc1/hev1 -> st3d / sv3d` 原子中，而文件名往往只有普通编号。
   - 纯 C# 流式跳过 `mdat` 仅读取盒头（`< 2ms`），即可在零外部库依赖下精准识别 180°/360°/EAC/Fisheye 与 SBS/TB。

4. **解码后端演进选型结论（面向 8K / MKV / SMB / 蓝光 3D）**
   - **当前阶段（Unity 原生 WMF 硬解）**：零外部 DLL，依托 RTX 4070 SUPER NVDEC 硬解，实测 4K 60fps HEVC 稳定 90Hz、0 丢帧；配合本次自研纯 C# `.srt/.vtt/.ass` 字幕引擎，已满足绝大多数 MP4/MOV/WEBM 本地片源需求。
   - **下一阶段（接入 `VLC-Unity / LibVLCSharp`）**：在 Unity 生态下综合性价比与稳定性最高（支持 200+ 容器封装、MKV/TS、SMB/HTTP/RTSP/WebDAV、8K D3D11VA 硬解、内封多音轨/字幕）。通过我们预留的 `IVrVideoBackend` + `VrVideoBackendFactory` + `LibVlcBackendTemplate` 即可实现业务零侵入切换。
   - **终极全自研阶段（脱离 Unity / SteamVR）**：若未来走向完全自主的 C++ D3D11 + `libmpv` + 自研 CV10 USB 驱动（提取原厂 RGB 反畸变表），本次沉淀的 HLSL 投影/CAS/汇聚着色器、NCC 自动对焦算法与 MP4 元数据解析逻辑均可直接平移复用。

---

## 三、 本次 V2 迭代落地清单

1. **光学与着色器升级**：单通道防接缝 **AMD CAS 锐化**、**YouTube EAC 360°** 投影、**水平滚转校正 (`±15°`)**、鱼眼镜头预设（`180°/190°/200°/220°`）、一键「防晕单眼」。
2. **实时视线中心自动防斗鸡眼引擎 (`VrStereoAutofocusEngine`)**：`HvrStereoDisparityStrip.shader` + `AsyncGPUReadback` + NCC 互相关视差估计 + 阻尼平滑汇聚。
3. **MP4 VR 元数据解析 (`Mp4VrMetadataParser`)**：流式解析 `st3d` / `sv3d` (`equi` 边界 / `cbmp` / `mshp`) 与 XMP `GSpherical`。
4. **单片记忆、断点续播与最近播放 (`VrVideoMemoryStore`)**：JSON 持久化每个视频的播放进度与全套光学/投影/画质参数，及全局超采样/锐化/字幕偏好。
5. **外挂字幕引擎 (`VrSubtitleEngine` + `VrSubtitleOverlay`)**：纯 C# 解析 `.srt` / `.vtt` / `.ass`（自动匹配同目录同名及 `.zh/.chs` 字幕，支持 UTF-8 与中文 GBK 编码），甜区舒适显示。
6. **播放列表与 A-B 片段循环 (`VrPlaylistManager`)**：自动扫描同目录视频列表支持上/下一部切换与 A-B 循环。
7. **甜区 UI 全面升级**：播控栏与设置抽屉集成上述全部能力、4 套观影预设、1.0x~1.4x 超采样切换与最近播放标签页，并严格维持在 `±25°` 光学甜区。
8. **后端扩展模板 (`LibVlcVideoBackendTemplate.cs`)**：提供标准化的 `IVrVideoBackend` + `IVrVideoBackendProvider` 接入模板，便于后续无缝升级 `VLC-Unity`。
