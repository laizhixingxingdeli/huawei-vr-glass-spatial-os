# 多软件工作区架构与 3DoF/6DoF 统一抽象设计

## 1. 为什么采用 `Local UPM Packages + apps/*` 架构？

当你计划针对华为 VR Glass 开发**不止一款软件**时，传统的“复制整个 Unity 工程文件夹”很快会导致灾难：
- 在 A 软件里修复了 3DoF 手柄射线偏移或优化了 90Hz 掉帧，B、C 软件无法同步受益；
- 把所有不同软件塞进同一个庞大的 Unity 工程里，又会导致资源耦合、包体膨胀、构建配置互相冲突。

本工作区采用游戏与 XR 工业界标准的 **Local Unity Package Manager (UPM) Monorepo** 模式：
- **`packages/com.hvrglass.*`**：存放与具体业务无关的华为 VR Glass 硬件适配层、统一输入层、光学 UI 层与编辑器自动化工具；
- **`apps/<app-name>`**：每一款具体软件都是一个**独立、轻量的 Unity 工程**，通过 `Packages/manifest.json` 中的 `"file:../../packages/com.hvrglass.*"` 直接引用共享源码。修改 `packages/` 中的公共能力，所有软件实时共享生效。

```mermaid
flowchart TD
    subgraph Apps["apps/ (各款独立 VR 软件工程)"]
        A1["apps/vr-playground (沙盒样板)"]
        A2["apps/future-app-1 (未来软件 A)"]
        A3["apps/future-app-2 (未来软件 B)"]
    end

    subgraph Packages["packages/ (共享本地 UPM 框架层)"]
        TK["com.hvrglass.toolkit (Editor 一键配置 / 建场 / 打包)"]
        UI["com.hvrglass.ui (±25° 光学甜区跟随 UI / World Canvas 射线桥接 / 90Hz HUD)"]
        IN["com.hvrglass.input (3DoF 颈肘运动学 / 6DoF 双手 / 头瞄 / 桌面模拟器)"]
        CO["com.hvrglass.core (3200x1600@90Hz 总管 / 模式探测 / 防眩晕转场 / 服务注册表)"]
    end

    A1 --> TK
    A2 --> TK
    A3 --> TK
    TK --> UI
    UI --> IN
    IN --> CO
```

---

## 2. 3DoF 与 6DoF 统一输入抽象层 (`com.hvrglass.input`)

华为 VR Glass 在连接 PC 时存在多种硬件组合：
1. **6DoF 游戏套件**（头部空间定位器 + 双 6DoF 手柄，接入 SteamVR）；
2. **标配 3DoF 模式**（仅头显旋转 + 单只 3DoF 射线手柄，或空间定位临时丢失）；
3. **无手柄坐姿桌面模式**（佩戴眼镜观影/办公，使用头瞄准星 + 键盘空格/鼠标点击）；
4. **开发期无头显状态**（开发者在屏幕前使用键鼠快速编写调试逻辑）。

### 业务代码零分支接入准则

在 `apps/<项目名>` 的业务脚本中，**永远不要直接硬编码读取左手或右手的 `XRNode` 原始坐标**，而是通过 `HvrServiceRegistry.Resolve<IHvrInputService>()` 读取标准化的 `PrimaryPointer`：

```csharp
var input = HvrServiceRegistry.Resolve<IHvrInputService>();
HvrPointerState pointer = input.PrimaryPointer;

// 无论是 6DoF 手柄、3DoF 肘部解算手柄、头瞄还是鼠标，都输出统一的世界射线与扳机事件：
Ray ray = pointer.WorldRay;
if (pointer.SelectDown)
{
    // 触发点击/选中
}
```

### 3DoF 人体工学运动学补偿 (`HvrThreeDofKinematics`)

- **解剖学颈部枢轴模型**：在 3DoF 模式下，人眼并非绕眼球中心零半径旋转，而是绕颈椎枢轴（向后 `7.5cm`、向下 `8cm`）旋转。框架自动注入颈部微位移视差，显著降低长时间佩戴的眩晕感。
- **肩肘手臂逆运动学**：3DoF 手柄没有空间位置数据。框架根据头显水平朝向计算虚拟肩肘锚点，并结合手柄姿态四元数解算自然的前臂末端腕部位置（`ForearmLength = 0.32m`），使激光射线始终自然地从用户右手/左手位置射出，而不是突兀地从眉心射出。

---

## 3. 华为 VR Glass 短焦折叠光学 UI 规范 (`com.hvrglass.ui`)

华为 VR Glass 采用超短焦折叠光路（双 Fast LCD，单眼 `1600×1600`，双眼 `3200×1600`，`1058 PPI`）：
- **最佳中心清晰甜区（Sweet Spot）**：视野中心水平 `±25°`、垂直 `±15°` 区域画质最锐利，边缘角区域受折叠光学特性影响清晰度有所衰减。
- **最佳辐辏对焦距离**：建议将核心阅读面板与交互按钮布置在距离人眼 **`1.6m ~ 2.2m`（默认 `1.8m`）** 处。
- **`HvrSweetSpotCanvasFollow` 组件**：所有主菜单或工具栏只需挂载该组件，即可在用户小幅扫视（`±25°` 内）时保持面板绝对静止不晃眼，而在用户大幅转头换坐姿时平滑阻尼跟随回视野正中。
- **`HvrWorldCanvasPointerBridge` 组件**：挂载到任意 `RenderMode.WorldSpace` 的 `Canvas` 上，无需配置繁琐且易跨版本报错的 `XRUIInputModule`，所有标准 `Button` 和 `HvrSpatialButton` 即可直接响应 3DoF/6DoF/头瞄/鼠标激光点击并附带手柄微震动反馈。
