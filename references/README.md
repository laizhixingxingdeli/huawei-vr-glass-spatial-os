# 开源参考评估与归档说明 (`references/`)

本目录存放用于指导本工作区 VR 软件研发的外部开源参考源码与许可证归档（位于 `apps/*/Assets/` 之外，避免 Unity 误导入非 Unity 资产）。

---

## 1. `kasper93/mpv360`（立体与全景投影 Shader 核心数学来源）

- **仓库地址**：`https://github.com/kasper93/mpv360`
- **作者**：Kacper Michajłow
- **许可证**：**MIT License**（完整许可副本见 `references/mpv360/LICENSE`）
- **归档文件**：`references/mpv360/shaders/mpv360.glsl`、`README.md`、`LICENSE`
- **评估与复用策略**：
  - 数学实现清晰、轻量且无外部依赖，直接覆盖等距柱状 360° (`sample_equirectangular`)、180° 半球 (`sample_half_equirectangular`)、180° 左右立体 (`sample_dual_half_equirectangular`)、360° 上下立体 (`sample_dual_vert_equirectangular`)、双鱼眼 (`sample_dual_fisheye`) 与柱面/EAC 投影映射。
  - **改造方式**：已将上述投影映射方程移植至 Unity HLSL/CG Shader (`apps/vr-player/Assets/_App/Resources/Shaders/HvrVrVideoProjection.shader`)，并针对华为 VR Glass PCVR 补充：
    1. Unity `Single Pass Instanced` 双眼立体渲染支持（`UNITY_VERTEX_INPUT_INSTANCE_ID` / `UNITY_VERTEX_OUTPUT_STEREO` / `unity_StereoEyeIndex`）；
    2. 桌面单屏模拟器下强制左/右眼预览支持（避免无头显调试时看到左右拼接双画面）；
    3. 2D 平面/曲面巨幕的 SBS/TB/Mono 立体 UV 切分与左右眼互换 (`SwapEyes`)；
    4. 视角水平/俯仰偏移（Recenter）与亮度、对比度、饱和度、Gamma 实时后处理。

---

## 2. `Hadard753/unity-player`（Unity VR 播放器交互与架构参考）

- **仓库地址**：`https://github.com/Hadard753/unity-player`
- **许可证评估**：
  - 主仓库根目录未声明显式 OSI 开源许可证；
  - 仓库内附带的 `Assets/EasyMovieTexture` 插件基于较旧的 **Unity 5.6**，且内嵌 LGPL 协议的 `FFmpeg` / `FFmpeg.AutoGen` 二进制库与早期 Google Cardboard 双相机 (`leftCam`/`rightCam`) 方案。
- **评估与复用策略（仅借鉴架构思路，不直接复制其旧版代码与 LGPL 二进制）**：
  - **不引入**：不复制 `EasyMovieTexture` 预编译二进制、Unity 5.6 遗留工程文件及双相机 Cardboard 方案（现代 PCVR 统一由 OpenXR + `Single Pass Instanced` + `com.hvrglass.input` 驱动）。
  - **借鉴的模式**：
    1. **内翻球面投影思路**（参考 `Unlit_SphereInside.shader` 的 `Cull Front` 与 `SphereMirror.cs` 的水平 UV 镜像逻辑，在我们的实现中进一步升级为基于世界方向向量的无极点拉伸投影 Shader）；
    2. **进度条拖拽防回弹状态分离**（参考 `SeekBarCtrl.cs` 中“指针按下/拖拽期间暂停自动同步播放进度，松手后提交 Seek”的状态机，改造为适配华为 VR Glass 激光射线的 `VrSpatialSlider`）；
    3. **解码器事件生命周期模型**（参考 `MediaPlayerCtrl.cs` 的 `OnReady / OnFirstFrameReady / OnEnd / OnVideoError / OnResize / Seek / Volume / Speed` 抽象出解耦的 `IVrVideoBackend` 接口，MVP 默认走 Unity 原生 `VideoPlayer`，未来可无痛接入 `libVLC` / `FFmpeg`）。
