using UnityEngine;

namespace HvrGlass.Core
{
    /// <summary>
    /// 华为 VR Glass (PCVR 模式) 硬件光学与运行时基准配置。
    /// 默认参数针对双 Fast LCD (3200x1600, 1058 PPI, 90Hz, 短焦折叠光路) 调优。
    /// </summary>
    [CreateAssetMenu(fileName = "HvrDeviceProfile", menuName = "HVR Glass/Device Profile", order = 10)]
    public sealed class HvrDeviceProfile : ScriptableObject
    {
        [Header("Display & Refresh Rate (华为 VR Glass PCVR 规格: 3200x1600 @ 90Hz)")]
        [Tooltip("目标刷新率（华为 PCVR 助手标准为 90Hz，部分兼容模式为 70Hz）")]
        [Range(60, 120)]
        public int TargetRefreshRateHz = 90;

        [Tooltip("单眼渲染分辨率缩放倍率（1.0 = 1600p原生，RTX 4070 SUPER 推荐 1.80 = 2880x2880/眼，极限 2.00 = 3200x3200/眼）")]
        [Range(0.6f, 2.25f)]
        public float EyeRenderResolutionScale = 1.80f;

        [Tooltip("是否将物理步长 (Fixed Timestep) 自动同步至头显刷新率 (1/90s)，避免抓取与射线抖动")]
        public bool SyncPhysicsTimestepToRefreshRate = true;

        [Header("Optics & Ergonomic Sweet Spot (短焦折叠光学舒适区)")]
        [Tooltip("推荐 UI 面板距人眼的最佳对焦距离（米），1.6m ~ 2.2m 最不易产生辐辏调节冲突")]
        [Range(0.8f, 4.0f)]
        public float OptimalUiDistanceMeters = 1.8f;

        [Tooltip("水平中心清晰甜区半角（度），重要文字与按钮建议保持在 ±25° 内")]
        [Range(10f, 45f)]
        public float SweetSpotHorizontalHalfAngleDeg = 25f;

        [Tooltip("垂直中心清晰甜区半角（度），建议保持在 ±15° 内")]
        [Range(8f, 35f)]
        public float SweetSpotVerticalHalfAngleDeg = 15f;

        [Header("Tracking & Calibration (3DoF / 6DoF 姿态基准)")]
        [Tooltip("追踪模式策略：默认自动识别 6DoF 套件 / 3DoF 单手柄 / 头瞄 / 桌面键鼠模拟")]
        public HvrTrackingModeOverride TrackingModePolicy = HvrTrackingModeOverride.AutoDetect;

        [Tooltip("坐姿默认人眼高度（米），用于 3DoF 模式与桌面模拟器的高度基准")]
        [Range(0.8f, 2.2f)]
        public float SeatedEyeHeightMeters = 1.25f;

        [Tooltip("站姿默认人眼高度（米）")]
        [Range(1.0f, 2.4f)]
        public float StandingEyeHeightMeters = 1.65f;

        [Tooltip("当未检测到头显激活时，自动启用电脑键鼠模拟模式（无需戴眼镜即可在编辑器内开发调试）")]
        public bool EnableDesktopSimulatorFallback = true;

        [Header("Comfort & Motion Sickness Prevention")]
        [Tooltip("场景切换时的防眩晕黑场过渡时长（秒）")]
        [Range(0.1f, 1.5f)]
        public float SceneTransitionFadeSeconds = 0.35f;

        /// <summary>
        /// 运行时动态创建默认配置（当工程未手动指定 Asset 时兜底使用）。
        /// </summary>
        public static HvrDeviceProfile CreateRuntimeDefault()
        {
            var profile = CreateInstance<HvrDeviceProfile>();
            profile.name = "HvrDeviceProfile (Runtime Default)";
            return profile;
        }
    }
}
