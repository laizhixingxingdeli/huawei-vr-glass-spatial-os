# HVR Glass Sandbox (`vr-playground`)

- **所属工作区**：`c:\program1\VR`
- **项目目录**：`apps/vr-playground`
- **共享框架依赖**：`com.hvrglass.core` / `com.hvrglass.input` / `com.hvrglass.ui` / `com.hvrglass.toolkit`
- **创建时间**：2026-12-26 13:59

## 首次在 Unity 中打开后的 3 步初始化

1. 打开 **Unity Hub** -> 点击 **Add -> Add project from disk** -> 选择本目录 `apps/vr-playground`（推荐使用 **Unity 2022.3 LTS** 或 **Unity 6 LTS**）。
2. 进入编辑器后，依次点击顶部菜单栏 **`HVR Glass`**：
   - **`1. 一键应用华为 VR Glass PCVR 推荐配置`**（自动配置 Windows x64、Linear 色彩、D3D11、90Hz 物理步长）
   - **`2. 安装或更新 Unity OpenXR 官方插件`**（安装完成后在 `Project Settings -> XR Plug-in Management` 勾选 `OpenXR`）
   - **`3. 一键生成标准开案启动场景`**（自动生成 `Assets/_App/Scenes/MainVrBootstrap.unity`）
3. 直接点击顶部 **Play ▶**：
   - **未接眼镜时**：自动进入桌面键鼠模拟模式（按住鼠标右键环视，`WASD/QE` 移动，左键激光点击，`F12` 开关 90Hz 诊断面板）。
   - **连接华为 VR Glass 时**：先启动 **华为 PCVR 助手** 与 **SteamVR**，再点击 Play 或打包 `.exe` 即可直接以 3200×1600 @ 90Hz 运行！
