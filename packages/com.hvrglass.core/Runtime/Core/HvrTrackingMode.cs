namespace HvrGlass.Core
{
    /// <summary>
    /// 当前生效的交互追踪能力级别。
    /// 业务软件只需针对统一输入接口编程，必要时可根据此枚举调整 UI 提示或移动方式。
    /// </summary>
    public enum HvrTrackingMode
    {
        Unknown = 0,

        /// <summary>
        /// 未连接头显或 SteamVR 未启动：使用电脑屏幕 + 鼠标右键环视 + WASD + 左键射线模拟调试。
        /// </summary>
        DesktopSimulator = 1,

        /// <summary>
        /// 头显已连接（3DoF/6DoF），但未连接任何手柄：使用头部视线准星（Gaze）+ 空格/鼠标点击交互。
        /// </summary>
        ThreeDofGaze = 2,

        /// <summary>
        /// 标配 3DoF 模式：头显旋转 + 单只 3DoF 旋转手柄（通过人体工学颈部/肘部运动学模型解算射线起点）。
        /// </summary>
        ThreeDofController = 3,

        /// <summary>
        /// 6DoF 游戏套件模式：头显空间定位 + 双手 6DoF 空间定位手柄。
        /// </summary>
        SixDofControllers = 4
    }

    /// <summary>
    /// 追踪模式覆盖选项（便于开发者在无硬件或单种硬件下强制测试其他模式）。
    /// </summary>
    public enum HvrTrackingModeOverride
    {
        AutoDetect = 0,
        ForceDesktopSimulator = 1,
        ForceThreeDofGaze = 2,
        ForceThreeDofController = 3,
        ForceSixDofControllers = 4
    }
}
