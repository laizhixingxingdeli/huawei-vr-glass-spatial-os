# 新软件立项“一键开案”标准操作流程 (SOP)

当你在未来构思好任意一款用于华为 VR Glass 的新软件时，按以下 4 步即可在 3 分钟内进入纯业务逻辑开发：

## 第 1 步：通过脚手架创建独立项目

在 `c:\program1\VR` 根目录打开 PowerShell：

```powershell
.\tools\new-vr-app.ps1 -Name "<英文短横线项目名>" -DisplayName "<中文或展示名称>"
```

示例：
- 巨幕影院软件：`.\tools\new-vr-app.ps1 -Name "vr-theater" -DisplayName "华为VR私人影院"`
- 空间多屏办公：`.\tools\new-vr-app.ps1 -Name "vr-workspace" -DisplayName "VR多屏工作台"`
- 3D 模型评审：`.\tools\new-vr-app.ps1 -Name "vr-model-inspector" -DisplayName "工业模型空间评审"`

## 第 2 步：导入 Unity Hub 并一键配置

1. 在 Unity Hub 中添加 `c:\program1\VR\apps\<项目名>` 并打开。
2. 依次执行顶部菜单 `HVR Glass` 下的 **1 -> 2 -> 3** 三项向导：
   - 应用 PCVR 90Hz & Linear D3D11 配置
   - 安装并勾选 OpenXR 插件
   - 一键生成 `MainVrBootstrap.unity` 启动场景

## 第 3 步：编写业务代码与空间界面

- **业务代码存放位置**：`apps/<项目名>/Assets/_App/Scripts/`（脚手架已为你生成好 `AppController.cs` 起点模板）。
- **新增 3D 交互物体**：给带 `Collider` 的模型直接挂载 `HvrInteractableBase`（或实现 `IHvrInteractable` 接口）。
- **新增空间 UI 窗口**：创建 `RenderMode = WorldSpace` 的 `Canvas`，挂载 `HvrWorldCanvasPointerBridge`（支持激光点击）和可选的 `HvrSweetSpotCanvasFollow`（支持 ±25° 光学甜区平滑跟随）。
- **沉淀通用能力**：如果某项功能（如通用虚拟键盘、通用视频解码面板）未来会被多款软件复用，将其抽离放入 `packages/` 下，所有软件即可立即共享！

## 第 4 步：一键导出发布包

点击 Unity 顶部菜单 **`HVR Glass -> 4. 一键打包 Windows PCVR 可执行程序 (.exe)`**，构建产物会自动干净地输出至：

```text
c:\program1\VR\builds\<项目名>\<项目名>.exe
```
