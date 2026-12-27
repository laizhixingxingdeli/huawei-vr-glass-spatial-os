<div align="center">

# 🕶️ HUAWEI VR Glass Spatial OS

**面向 HUAWEI VR Glass（CV10 · 3200×1600 @ 90Hz）与 6DoF 视觉套装（Par-CG012）的完全自研 OpenXR 运行时、零拷贝空间操作系统与 8K 影院方案**

*零华为 PCVR 助手 · 零 SteamVR 中间层 · Windows 11 即插即用 · 90Hz 硬件 ATW · 全链路显存零拷贝*

<p>
  <img src="https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows11&logoColor=white" alt="Windows 11 x64" />
  <img src="https://img.shields.io/badge/Runtime-OpenXR%201.0%20(C%2B%2B20)-00599C?style=flat-square&logo=cplusplus&logoColor=white" alt="OpenXR 1.0 C++20" />
  <img src="https://img.shields.io/badge/Spatial%20OS-Unity%202022.3%20LTS-111111?style=flat-square&logo=unity&logoColor=white" alt="Unity 2022.3 LTS" />
  <img src="https://img.shields.io/badge/Compositor-90Hz%20Late--Latching%20%2B%20ATW-0EA5E9?style=flat-square" alt="90Hz ATW" />
  <img src="https://img.shields.io/badge/Pipeline-D3D11%20KeyedMutex%20Zero--Copy-10B981?style=flat-square" alt="Zero-Copy" />
  <img src="https://img.shields.io/badge/Playback-8K%2060fps%2010--bit%20HEVC-8B5CF6?style=flat-square" alt="8K 10-bit HEVC" />
  <img src="https://img.shields.io/badge/Automated%20Tests-359%2B%20Passing-22C55E?style=flat-square" alt="359+ Tests Passing" />
</p>

<p>
  <a href="#compare">原生方案对比</a> •
  <a href="#showcase">实机界面</a> •
  <a href="#architecture">系统架构</a> •
  <a href="#benchmarks">实测性能</a> •
  <a href="#features">核心亮点</a> •
  <a href="#shortcuts">快捷键</a> •
  <a href="#quickstart">构建与运行</a>
</p>

</div>

---

> **为什么会有这个项目？**
>
> **HUAWEI VR Glass（CV10）** 拥有至今依然极难替代的硬件形态——**166g 超轻短焦 Pancake 镜片、双 2.1 英寸 3200×1600 Fast-LCD（1058 PPI）、原生 90Hz PCVR 模式、硬件独立 0–700° 近视调节**。但官方软件生态停留在「手机 VR 服务 + 已停更的华为 PCVR 助手 + SteamVR 桥接」时代，在 Windows 11 下驱动难装、应用切换闪回桌面、光学清晰度与双目舒适度受限，也缺乏现代空间 OS 的零拷贝影院、透视与 AI 交互。
>
> 本项目从 **USB HID / UVC 硬件协议层**、**C++20 OpenXR 1.0 光学合成器** 到 **Unity 暗色磨砂玻璃空间 OS** 全栈自研，彻底摆脱官方助手与 SteamVR，把 CV10 的硬件潜力拉升至现代空间计算与私人 8K 巨幕影院水准。

---

<a id="compare"></a>

## 🏆 对比华为原生方案：为什么重写一套，强在哪里？

### 全景维度对比

| 对比维度 | 华为原生方案（手机 VR 服务 / PCVR 助手 + SteamVR） | **HVR Spatial OS（本自研方案）** | 核心优势 |
| :--- | :--- | :--- | :--- |
| **驱动与运行依赖** | 依赖停更的华为 PCVR 助手 + SteamVR 桥接，Win11 兼容性差；手机直连受限特定旧款华为机型 | **零华为助手、零 SteamVR**，自研 C++20 OpenXR 1.0 运行时直连 HID IMU + UVC + DP | **Win11 即插即用，纯自研可控** |
| **光学画质与清晰度** | 固定默认渲染倍率，短焦边缘色散/畸变与锐化不可调，观影观感偏糊 | 最高 **1.8×–2.25× 超采样** + **4-tap RGSS** + **CAS 锐化** + **8-bit IGN 去色带** + 可调 RGB 色差 / K1–K3 反畸变 | **榨干 1058 PPI 物理清晰度** |
| **双目舒适度与近视适配** | 仅靠物理旋钮调焦，左右眼度数不同易出现**不等像重影/酸胀**，缺乏专业标定工具 | 独家 **0–700° 双目近视不等像电子配平** + **4 步 Nonius 引导式双目标定向导** + **2D NCC 实时自动防斗鸡眼** | **久戴不晕、精准消重影** |
| **帧率与抗眩晕合成** | SteamVR 多层桥接延迟高，场景加载或掉帧时易黑屏、拖影或跳回桌面 | **1kHz IMU Late-Latching** + **3DoF 硬件 ATW 异步时间扭曲** + **GPU 末帧快照掉帧自动重投影** | **稳锁 90.0 FPS，转头零拖拽** |
| **空间 OS 与交互统一性** | 界面陈旧割裂，切换播放器/桌面频繁弹出 Windows 桌面打断沉浸感 | 统一**暗色磨砂玻璃 Spatial OS**（共享 Dock / 一级快捷浮岛 / 二级 5 分类设置 / 中文虚拟软键盘），中键统一显隐与重居中 | **无割裂、不抢鼠标、不闪桌面** |
| **在线视频与网页影院** | 无原生沉浸浏览器，或需桌面开窗口来回切换，受 60Hz 上限与复制延迟制约 | 内置 **90Hz 零拷贝 2.5K 影院浏览器**（WebView2 + D3D11 KeyedMutex），B 站 / YouTube 持久化登录、一键直送 3D 影院 | **真 90Hz、免多开窗口、直传 VRAM** |
| **PC 电脑巨幕投屏** | 依赖 SteamVR 桌面视图，高分屏字迹偏虚、鼠标焦点经常被窗口劫持 | **90Hz 零拷贝 DXGI 曲面电脑屏** + **6 顶点 GPU 硬件光标叠加** + HDR 映射 + 原始鼠标不劫持焦点 | **0 PCIe 回读、办公观影两不误** |
| **8K 3D / VR180 观影** | 手机算力受限易发热掉帧；PC 端需第三方播放器，高码率 8K 拖动卡死、选片需摘镜 | 自研 **D3D11VA 4 槽显存预读硬解**（8K 10-bit HEVC 冷启 **264ms**、120s 跳转 **30ms**、**0 丢帧**）+ **纯 VR 内选片** + 16MB 并发预读在线流 | **8K 60fps 秒开秒拖，全程不摘镜** |
| **躺看与人体工学** | 缺少针对平躺场景的球幕与坐标系锁定，仰卧看片脖子累 | 一键 **88° 平躺吸天花板模式** + 鼠标中键长按**水平+俯仰三维同步重居中** + 防晕单眼模式 | **床上平躺巨幕天花板体验** |
| **实景透视（Passthrough）** | 原生 CV10 几乎无实用透视与桌面小窗，找键盘/喝水必须频繁摘眼镜 | 复用 Par-CG012 双目镜头实现 **全景 3D 实景透视** + **低头桌面小窗（Desk Portal）** | **不摘镜看清键盘与桌面** |
| **语音与多模态 AI** | 无视觉理解能力，语音控制能力有限 | **`<1ms` 本地零延迟指令直控** + 免唤醒常驻 + **云端多模态视觉 AI**（看屏/字幕翻译/看实景）+ **8 秒语音撤销安全网** | **动口即控、看屏答疑翻译** |
| **开放性与可扩展性** | 完全闭源黑盒，停更后无法修复 Win11/新显卡兼容问题 | 全栈 C++20 + Unity UPM 模块化开源，内置 **359+ 项自动化回归测试** | **透明可控、持续进化** |

### 六大决定性体验跃升

1. **🔌 彻底脱离官方停更生态**：不装华为 PCVR 助手、不装 SteamVR，直接把 CV10 裸镜（`12D1:107E`）或 Par-CG012 6DoF 套装（`12D1:3A09`）当成原生 OpenXR 1.0 设备使用，插线即用。
2. **👁️ 行业独一份的短焦光学与双目舒适度工具箱**：针对 CV10 物理屈光调节带来的左右眼成像大小差异，首创 **0–700° 近视不等像电子配平**，配合 **4 步 Nonius 双目标定向导** 与 **2D NCC 实时视差对齐**，让「清晰」和「不晕」同时成立。
3. **⚡ 全链路 D3D11 KeyedMutex 零拷贝**：内置 2.5K 影院浏览器、2.5K/4K 曲面电脑屏、8K 10-bit 硬解播放器全部绕过 CPU 内存拷贝，直接通过跨设备共享显存纹理送入 Unity 渲染线程，**PCIe 纹理回读降至 `0 MB/s`**，彻底打破 60Hz 瓶颈。
4. **🌀 1kHz Late-Latching + 3DoF 硬件 ATW**：合成器在扫描输出前最后微秒重采样 1000Hz IMU 姿态进行球面重投影；即便应用切图、加载或偶发掉帧，GPU 末帧快照也会自动接管重投影，杜绝闪屏与眩晕。
5. **🎬 8K 60fps 10-bit 影院级硬解与无缝空间 OS**：4 槽显存预读环 + 独立 Pacer 呈帧线程 + 16MB 并发预读代理 + CUDA 纯显存硬编缓存，实测 41 分钟 8K 10-bit HEVC 片源 **264ms 首帧、30ms 跨 2 分钟跳转、0 丢帧**；全部操作在统一的暗色磨砂玻璃 UI 中完成，无需摘镜。
6. **🎙️ 双轨伴随式语音 + 多模态视觉 AI + 3D 实景透视**：本地规则引擎 `<1ms` 执行调亮度、切模式、快进、躺看、透视等高频动作；复杂问题自动路由至多模态视觉大模型，直接「看你眼前画面」或「看你真实桌面」回答与翻译。

> **⚖️ 客观边界说明（Honest Trade-Offs）**
> 本项目聚焦 **Windows 11 PCVR 私人巨幕影院、空间桌面办公与自研 OpenXR 开发**。华为原生方案在以下场景仍有其独特形态：
> - **手机一线直连便携出行**：本方案为 Windows PCVR 架构，不替代老款华为手机的纯移动便携模式；
> - **SteamVR 大型双 6DoF 手柄动作游戏**：当前重点打磨鼠标/键盘/凝视/语音空间交互，未内置华为闭源红外双 6DoF 手柄驱动；
> - **驱动级独占 Direct Display**：Windows 上 CV10 作为独立高速 DP 扩展屏由自研合成器精准锁定接管（配合黑幕防误触与不抢焦原始鼠标），而非依赖显卡厂商私有 NDA 签名的内核隐藏扩展屏驱动。

---

<a id="showcase"></a>

## 🖼️ 实机界面一览

统一的 **深空黑 + 暗色磨砂玻璃（SDF 圆角 / 追光高光 / 柔和影院光晕）** 空间设计语言，覆盖主页、影院、浏览器与系统设置：

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/assets/ui-control-island.jpg" alt="一级快捷控制浮岛与播放控制栏" width="100%" /><br />
      <sub><b>一级快捷控制浮岛 &amp; 曲面影院控制栏</b><br />影院熄灯 · 实景透视 · 躺看模式 · 免唤醒语音 · 亮度/音量 · 双目标定入口</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/assets/ui-settings-optics.jpg" alt="二级设置：硬件与标定" width="100%" /><br />
      <sub><b>二级设置 · 硬件与光学标定</b><br />4 步双目黄金标定向导 · 动态 GPU 超采样 · IPD · 短焦反畸变 · 6DoF 精校</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/assets/ui-settings-stereo.jpg" alt="二级设置：3D 与立体" width="100%" /><br />
      <sub><b>二级设置 · 3D 与立体投影</b><br />2D / 180° / 360° / 鱼眼 / EAC · 左右 SBS / 上下 TB · 自动防斗鸡眼 (NCC)</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/assets/ui-cinema-grid.jpg" alt="内置光学测试图与共享悬浮 Dock" width="100%" /><br />
      <sub><b>内置光学畸变/色阶测试图 &amp; 共享悬浮 Dock</b><br />精准检验畸变、色阶与双目合像，Dock 跨主页/影院/3D/电脑无缝一致</sub>
    </td>
  </tr>
</table>

---

<a id="architecture"></a>

## 🧩 系统架构

```mermaid
flowchart TD
    subgraph SENS_IN["传感与输入硬件"]
        IMU["1000Hz USB HID IMU - 12D1 107E / 3A09"]
        CAM["Par-CG012 双目鱼眼 UVC 摄像头 - 640x480"]
        MOU["hvr_raw_mouse.dll - 不抢焦原始空间鼠标"]
    end

    subgraph ZC["D3D11 KeyedMutex 零拷贝插件层 - 0 PCIe 回读"]
        BRW["hvr_vr_browser.dll - 90Hz WebView2 影院浏览器"]
        DSK["hvr_desktop_capture.dll - 90Hz DXGI 桌面与 GPU 光标"]
        DEC["hvr_video_decoder.dll - 8K 10-bit 4 槽显存硬解"]
    end

    subgraph OS["Unity 2022.3 LTS Spatial OS 与伴随式 AI"]
        KIT["Spatial UI Kit - 暗色磨砂玻璃 / 标定向导 / 软键盘"]
        HOME["apps/vr-home - 空间主页 / 浏览器 / 曲面电脑屏"]
        PLAY["apps/vr-player - 8K 3D 影院 / 16MB 预读代理"]
        AI["hvr-voice-daemon - 毫秒级本地直控与多模态视觉 AI"]
        KIT --> HOME
        KIT --> PLAY
        AI --> HOME
        AI --> PLAY
    end

    subgraph OXR["自研 C++20 OpenXR 1.0 运行时 - hvr_openxr_runtime.dll"]
        VIO["HID 与 UVC 直连 + AVX2 双目 Stereo VIO 6DoF"]
        ATW["1kHz Late-Latching + 3DoF 硬件 ATW 球面重投影"]
        COMP["短焦光学合成器 - 4-Tap RGSS / CAS / IGN / 近视配平"]
        VIO --> ATW
        ATW --> COMP
    end

    subgraph DISP_OUT["头显光学输出"]
        DISP["HUAWEI VR Glass CV10 双 2.1 寸 Fast-LCD - 3200x1600 90Hz DP"]
    end

    MOU --> KIT
    BRW --> HOME
    DSK --> HOME
    DEC --> PLAY
    IMU --> VIO
    CAM --> VIO
    HOME --> ATW
    PLAY --> ATW
    COMP --> DISP
```

---

<a id="benchmarks"></a>

## 📊 实测性能基准

> 测试环境：Windows 11 x64 · NVIDIA RTX 4070 SUPER · HUAWEI VR Glass CV10（`3200×1600 @ 90Hz`）+ Par-CG012 6DoF 视觉套装

| 测试项目 | 实测指标 | 技术说明 |
| :--- | :--- | :--- |
| **8K 10-bit HEVC 冷启动首帧** | **`264.3 ms`** | 实测 `8192×4096 @ 59.94fps` 10-bit HEVC（41 分钟长片），硬件解码零拷贝首帧直出 |
| **8K 10-bit HEVC 跨 120s 跳转 Seek** | **`30.1 ms`** | 4 槽显存预读环 + 独立 Pacer 呈帧线程，预读 `3` 帧 + `981 ms` 音频，全程 **`0` 丢帧** |
| **Par-CG012 Stereo VIO 6DoF 耗时** | **`0.37 ms / frame`** | AVX2 向量化双目特征提取与跟踪（实测 `47` 特征点 / `44` 内点） |
| **OpenXR ATW 合成器稳态帧率** | **`90.0 FPS`** | 1kHz Late-Latching + 3DoF 硬件球面 ATW 全程启用，掉帧自动 GPU 快照补帧 |
| **合成器 Shader 纹理采样优化** | **`-73.3%`**（`60 → 16 fetches/px`） | `DistortUv` 畸变 ALU 同步削减 **`-95%`**（`60 → 3`），显著降低每帧 GPU 合成开销 |
| **眼部渲染目标显存与带宽优化** | **`-87.5%`**（`~1,060 MB → ~132 MB`） | 自适应 `2× MSAA` + `allowHDR = false`（高刷高超采样下依然轻盈） |
| **浏览器 / 桌面 / 8K 解码 PCIe 回读** | **`0 MB/s`** | 全链路 D3D11 KeyedMutex 跨设备共享显存纹理，通过 `GL.IssuePluginEvent` 在渲染线程零拷贝刷新 |
| **全栈自动化回归测试** | **`359+` 项全通过** | C++ OpenXR `65/65` + `vr-home` `178/178` + `vr-player` `116/116` |

---

<a id="features"></a>

## ✨ 核心模块亮点

<details open>
<summary><b>1. 自研 C++20 OpenXR 1.0 运行时与短焦光学合成器（<code>native/hvr-openxr-runtime</code>）</b></summary>

- **双硬件模式直连**：自动识别 CV10 裸镜（`VID_12D1:PID_107E`，166g 轻享模式）与 Par-CG012 6DoF 套件（`VID_12D1:PID_3A09`，1000Hz IMU + UVC `640×480` 双目鱼眼），内置 AVX2 Stereo VIO。
- **短焦光学定制画质**：针对 Pancake 镜片定制 4-tap RGSS 超采样抗锯齿 + CAS 对比度自适应锐化 + 8-bit IGN 蓝噪抖动去暗场色带 + 独立 RGB 色差与 K1/K2/K3 桶形反畸变。
- **独家护眼与合像技术**：支持 **0–700° 双目近视不等像电子配平**、**4 步 Nonius 引导式双目标定向导**（瞳距 / 缩放 / 倾角 / 畸变一步步调至黄金合像），以及实时遥测监控。
- **硬件级 3DoF ATW 与防黑屏保护**：通过旋转差分矩阵 `R(q_render⁻¹ · q_latest)` 在像素着色器中完成 Late-Latching 球面重投影，并在空帧或 VBlank 超时（`>1.65` 周期）时自动复用 GPU 末帧快照重投影。

</details>

<details open>
<summary><b>2. 统一暗色磨砂玻璃空间 OS &amp; 90Hz 零拷贝生产力（<code>packages/com.hvrglass.*</code> + <code>apps/vr-home</code>）</b></summary>

- **Spatial UI Kit 共享视觉体系**：定制 SDF 抗锯齿圆角、指针追光高光与柔和影院环境光晕；统一 **底部悬浮 Dock**、**一级快捷控制浮岛**、**二级 5 分类折叠设置面板** 与 **轻量中文拼音虚拟软键盘**。
- **90Hz 零拷贝内置影院浏览器（`native/hvr-vr-browser`）**：嵌入式 WebView2 + 3 帧 WGC 共享纹理池，打破 60Hz 上限在 CV10 跑满 90Hz；持久化登录 B 站 / YouTube，看视频可一键送入 3D 巨幕影院。
- **90Hz 零拷贝曲面电脑巨幕（`native/hvr-desktop-capture`）**：DXGI Desktop Duplication + 6 顶点 GPU 硬件光标叠加 + HDR 色彩映射，支持鼠标原始输入桥接（`hvr_raw_mouse.dll`），不抢占桌面焦点。
- **实景透视 &amp; Desk Portal**：一键开启 Par-CG012 全景 3D 透视或低头桌面透视小窗，键盘操作与拿取水杯无需摘镜。

</details>

<details open>
<summary><b>3. 8K 10-bit 硬件零拷贝 3D / VR 播放器（<code>native/hvr-video-decoder</code> + <code>apps/vr-player</code>）</b></summary>

- **D3D11VA 4 槽显存预读解码器**：原生硬解 8K 60fps 10-bit HEVC / AV1 / H.264，缓存 `VideoProcessorInputView` + 4 秒音频缓冲 + 独立 Pacer 精准控帧，零掉帧、低抖动。
- **全格式立体与防眩晕**：完整支持 2D 巨幕 / VR180 / 360° / 鱼眼 / EAC，左右 SBS / 上下 TB，搭载 **2D NCC 实时视差估计自动防斗鸡眼**、**88° 平躺吸天花板** 与 **防晕单眼模式**。
- **纯 VR 内选片 &amp; 在线流加速**：无需摘镜回桌面即可在 VR 内浏览本地媒体库；内置 **16×1MB 滑动窗口并发预读本地 HTTP 代理** 与 **16 并发 DASH 分片 + CUDA 纯显存 NVENC 转码缓存**。

</details>

<details open>
<summary><b>4. 双轨伴随式语音与多模态视觉 AI（<code>tools/hvr-voice-daemon.py</code>）</b></summary>

- **本地 `<1ms` 快轨直控**：免唤醒常驻或快捷键触发，本地意图引擎毫秒级执行「亮度高一点」「开透视」「平躺模式」「快进 30 秒」「换左右 3D」等控制。
- **云端多模态视觉慢轨**：支持直接截取当前 VR 观影画面或 Par-CG012 实景画面，实现「翻译眼前字幕」「这是什么电影/商品」「帮我看看桌面上有什么」等交互。
- **8 秒语音撤销安全网**：任何语音误触操作均可在 8 秒内说「撤销」一键还原。

</details>

---

<a id="shortcuts"></a>

## ⌨️ 交互与快捷键速查

| 按键 / 手势 | 功能说明 | 适用场景 |
| :--- | :--- | :--- |
| **鼠标中键（短按）** | 统一显隐空间 UI / 播放控制栏与 Dock（**完全释放原生右键**供网页/桌面使用） | 全局 |
| **鼠标中键（长按）** | 三维同步重居中（**同时对齐水平方向与俯仰高度**，坐姿/躺姿一键归正） | 全局 |
| `Home` / `Esc` | 返回空间主页 / 关闭当前浮层面板 | 全局 |
| `R` / `U` | 快捷重居中 / 一键切换 **88° 平躺吸天花板模式** | 全局 |
| `O` / `V` | 打开纯 VR 内置选片器 / 一键播放剪贴板中的在线视频链接 | 主页 &amp; 播放器 |
| `Space` / `←` `→` / `↑` `↓` | 播放暂停 / 快退快进 / 音量调节 | 播放器 |
| `1` `2` `3` `4` `9` | 快切投影几何（2D 巨幕 / VR180 / 360° / 鱼眼 / EAC） | 播放器 |
| `5` `6` `7` `8` `0` | 快切立体分屏（单目 / 左右 SBS / 上下 TB / 防晕单眼 / 左右眼互换） | 播放器 |
| `I` `J` `K` `L` / `PgUp` `PgDn` | 球幕俯仰偏航微调 / 画面远近缩放 | 播放器 |
| `T` / `Backspace` | 呼出内置光学标定测试图 / 一键重置立体舒适度参数 | 播放器 |

---

## 📁 仓库结构

```text
huawei-vr-glass-spatial-os/
├── native/
│   ├── hvr-openxr-runtime/          # 自研 C++20 OpenXR 1.0 运行时、HID/UVC/VIO、ATW 光学合成器
│   ├── hvr-vr-browser/              # 90Hz 零拷贝嵌入式 WebView2 VR 影院浏览器 DLL
│   ├── hvr-desktop-capture/         # 90Hz 零拷贝 DXGI 桌面投屏 + GPU 光标叠加 DLL
│   ├── hvr-video-decoder/           # 8K 10-bit 4 槽显存预读 D3D11VA 零拷贝解码器 DLL
│   └── hvr-raw-mouse/               # 不抢占桌面焦点的原始空间鼠标输入 DLL
├── packages/
│   ├── com.hvrglass.core/           # 共享设备档案、硬件桥接与运行时核心抽象
│   ├── com.hvrglass.input/          # 空间鼠标 / 键盘 / 凝视统一输入系统
│   ├── com.hvrglass.ui/             # 暗色磨砂玻璃 Spatial UI Kit、快捷浮岛、标定向导、软键盘
│   └── com.hvrglass.toolkit/        # 通用工具链与编辑器自动化测试基座
├── apps/
│   ├── vr-home/                     # HVR Spatial OS 空间主页、影院浏览器与电脑曲面屏
│   ├── vr-player/                   # 8K 3D / VR180 / 360° 本地与在线影院播放器
│   └── vr-playground/               # 共享框架验证与开案沙盒工程
├── config/
│   └── hvr_ai_assistant.example.json # 语音与多模态 AI 配置模板（不含任何密钥）
├── tools/                           # 一键构建、自动化自测、环境自检与语音守护进程脚本
├── docs/                            # 架构设计、原生驱动协议、UI/UX 规范与硬件接入文档
└── 启动VR空间桌面.bat                # 一键启动 HVR Spatial OS 空间桌面
```

> 📚 **进阶技术文档**：
> [架构总览](docs/architecture.md) ·
> [自研原生驱动与光学管线设计](docs/hvr-native-driver-architecture.md) ·
> [Spatial OS UI/UX 交互设计规范](docs/spatial-os-ui-ux-design.md) ·
> [CV10 PCVR 硬件连接与排错指南](docs/huawei-vr-glass-pcvr-setup.md)

---

<a id="quickstart"></a>

## 🛠️ 快速构建与运行

### 环境要求

- **操作系统**：Windows 11 x64（推荐最新显卡驱动，支持 Direct3D 11 & D3D11VA）
- **硬件设备**：HUAWEI VR Glass（CV10，需接具备 DP Alt Mode 的 Type-C / Belkin 或华为官方 PCVR 转接线；可选配 Par-CG012 6DoF 视觉套装）
- **编译工具**：Visual Studio 2022（MSVC C++20 + Windows SDK）+ Unity `2022.3 LTS`

### 一键编译与自动化回归测试

```powershell
# 1. 编译并运行自研 OpenXR 运行时与光学合成器测试 (65 项 C++ 自动化测试)
.\tools\build-hvr-runtime.ps1 -RunTests

# 2. 编译并验证三大 D3D11 KeyedMutex 零拷贝原生插件
.\tools\build-hvr-desktop-capture.ps1 -RunTests
.\tools\build-hvr-vr-browser.ps1 -RunTests      # 需先通过 NuGet 恢复 WebView2 SDK 至 native/hvr-vr-browser/third_party/webview2
.\tools\build-hvr-video-decoder.ps1             # 可选：设置 $env:HVR_TEST_8K_VIDEO 后加 -RunTests 跑 8K 实测

# 3. Unity 空间 OS 自动化自测与打包 (vr-home 178 项 + vr-player 116 项)
.\tools\build-vr-home.ps1 -RunSelfTest
.\tools\build-vr-player.ps1 -RunSelfTest

# 4. 启动空间桌面
.\启动VR空间桌面.bat
```

### 可选：配置伴随式语音与多模态视觉 AI

将配置模板复制为本地配置并填入自己的 API Key（或直接运行向导 `.\tools\configure-ai-assistant.ps1`）：

```powershell
Copy-Item .\config\hvr_ai_assistant.example.json .\config\hvr_ai_assistant.json
```

> 🔒 安全提示：真实的 `config/hvr_ai_assistant.json`、运行日志、遥测文件与浏览器 Cookie 均已加入 `.gitignore`，不会被提交至代码仓库。
