using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;

namespace __APP_NAMESPACE__
{
    /// <summary>
    /// 【__APP_DISPLAY_NAME__】业务入口控制器模板。
    /// 演示如何从 HvrServiceRegistry 获取统一输入与追踪服务，无需关心当前是 3DoF 还是 6DoF。
    /// </summary>
    public sealed class AppController : MonoBehaviour
    {
        private IHvrInputService _input;
        private HvrTrackingModeDetector _trackingDetector;

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _input);
            if (HvrServiceRegistry.TryResolve(out _trackingDetector))
            {
                _trackingDetector.OnTrackingModeChanged += HandleTrackingModeChanged;
                Debug.Log($"[__APP_DISPLAY_NAME__] 启动完成，当前华为 VR Glass 追踪模式：{_trackingDetector.CurrentMode}");
            }
        }

        private void OnDestroy()
        {
            if (_trackingDetector != null)
            {
                _trackingDetector.OnTrackingModeChanged -= HandleTrackingModeChanged;
            }
        }

        private void Update()
        {
            if (_input == null && !HvrServiceRegistry.TryResolve(out _input))
            {
                return;
            }

            // 统一主交互射线（自动兼容 6DoF 双手柄 / 3DoF 单手柄 / 头瞄 / 桌面鼠标左键）
            HvrPointerState primary = _input.PrimaryPointer;
            if (primary.SelectDown)
            {
                // TODO: 在此编写当前 VR 软件的核心业务交互逻辑
            }
        }

        private void HandleTrackingModeChanged(HvrTrackingMode previous, HvrTrackingMode current)
        {
            Debug.Log($"[__APP_DISPLAY_NAME__] 追踪模式切换：{previous} -> {current}");
        }
    }
}
