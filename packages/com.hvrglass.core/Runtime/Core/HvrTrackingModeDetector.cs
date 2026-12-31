using System;
using UnityEngine;
using UnityEngine.XR;

namespace HvrGlass.Core
{
    /// <summary>
    /// 自动探测当前华为 VR Glass 连接形态（6DoF 双手柄套件 / 3DoF 单手柄 / 3DoF 头瞄 / 桌面模拟器）。
    /// 支持运行中热插拔手柄自动切换，并支持调试快捷键强制切换模式以验证兼容性。
    /// </summary>
    public sealed class HvrTrackingModeDetector
    {
        private HvrDeviceProfile _profile;
        private HvrDisplayGovernor _displayGovernor;
        private HvrTrackingModeOverride _runtimeOverride = HvrTrackingModeOverride.AutoDetect;

        private Vector3 _lastHeadPos;
        private Vector3 _lastLeftControllerPos;
        private Vector3 _lastRightControllerPos;
        private Quaternion _initialRightCtrlRot;
        private Quaternion _initialLeftCtrlRot;
        private bool _hasInitialRightRot;
        private bool _hasInitialLeftRot;
        private bool _observedHeadPositionVariance;
        private bool _observedControllerPositionVariance;
        private bool _observedRealControllerActivity;

        public HvrTrackingMode CurrentMode { get; private set; } = HvrTrackingMode.Unknown;

        public HvrTrackingModeOverride ActiveOverride
        {
            get => _runtimeOverride;
            set
            {
                if (_runtimeOverride != value)
                {
                    _runtimeOverride = value;
                    EvaluateNow();
                }
            }
        }

        /// <summary>
        /// 参数：(previousMode, newMode)
        /// </summary>
        public event Action<HvrTrackingMode, HvrTrackingMode> OnTrackingModeChanged;

        public void Initialize(HvrDeviceProfile profile, HvrDisplayGovernor displayGovernor)
        {
            _profile = profile;
            _displayGovernor = displayGovernor;
            _runtimeOverride = profile != null ? profile.TrackingModePolicy : HvrTrackingModeOverride.AutoDetect;
            EvaluateNow();
        }

        public void EvaluateNow()
        {
            HvrTrackingMode nextMode = ResolveDesiredMode();
            if (nextMode != CurrentMode)
            {
                var prev = CurrentMode;
                CurrentMode = nextMode;
                OnTrackingModeChanged?.Invoke(prev, nextMode);
            }
        }

        private HvrTrackingMode ResolveDesiredMode()
        {
            switch (_runtimeOverride)
            {
                case HvrTrackingModeOverride.ForceDesktopSimulator:
                    return HvrTrackingMode.DesktopSimulator;
                case HvrTrackingModeOverride.ForceThreeDofGaze:
                    return HvrTrackingMode.ThreeDofGaze;
                case HvrTrackingModeOverride.ForceThreeDofController:
                    return HvrTrackingMode.ThreeDofController;
                case HvrTrackingModeOverride.ForceSixDofControllers:
                    return HvrTrackingMode.SixDofControllers;
            }

            bool xrActive = _displayGovernor != null ? _displayGovernor.IsXrDisplayRunning : XRSettings.isDeviceActive;
            if (!xrActive)
            {
                bool allowSim = _profile == null || _profile.EnableDesktopSimulatorFallback;
                return allowSim ? HvrTrackingMode.DesktopSimulator : HvrTrackingMode.ThreeDofGaze;
            }

            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            InputDevice left = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            InputDevice right = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);

            UpdateSpatialVarianceObservations(head, left, right);

            bool anyControllerConnected = left.isValid || right.isValid;
            if (!anyControllerConnected)
            {
                _hasInitialLeftRot = false;
                _hasInitialRightRot = false;
                _lastLeftControllerPos = Vector3.zero;
                _lastRightControllerPos = Vector3.zero;
                _observedControllerPositionVariance = false;
                _observedRealControllerActivity = false;
                return HvrTrackingMode.ThreeDofGaze;
            }

            // 防止部分 PCVR 驱动（如未开启物理手柄时的虚拟手柄占位节点）劫持头瞄准星：
            // 仅当检测到真实手柄旋转变动、空间位移、有效追踪角速度或按键输入时才切入手柄追踪模式
            if (!_observedRealControllerActivity)
            {
                return HvrTrackingMode.ThreeDofGaze;
            }

            bool controllerHas6Dof = HasPositionalTracking(left) || HasPositionalTracking(right);
            if (controllerHas6Dof)
            {
                return HvrTrackingMode.SixDofControllers;
            }

            return HvrTrackingMode.ThreeDofController;
        }

        private void UpdateSpatialVarianceObservations(InputDevice head, InputDevice left, InputDevice right)
        {
            if (head.isValid && head.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 headPos))
            {
                if (_lastHeadPos != Vector3.zero && (headPos - _lastHeadPos).sqrMagnitude > 0.000025f)
                {
                    _observedHeadPositionVariance = true;
                }
                if (headPos.sqrMagnitude > 0.0001f)
                {
                    _lastHeadPos = headPos;
                }
            }

            ObserveControllerActivity(right, ref _hasInitialRightRot, ref _initialRightCtrlRot, ref _lastRightControllerPos);
            ObserveControllerActivity(left, ref _hasInitialLeftRot, ref _initialLeftCtrlRot, ref _lastLeftControllerPos);
        }

        private void ObserveControllerActivity(
            InputDevice ctrl,
            ref bool hasInitialRot,
            ref Quaternion initialRot,
            ref Vector3 lastCtrlPos)
        {
            if (!ctrl.isValid)
            {
                hasInitialRot = false;
                lastCtrlPos = Vector3.zero;
                return;
            }

            if (ctrl.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 ctrlPos))
            {
                if (lastCtrlPos != Vector3.zero && (ctrlPos - lastCtrlPos).sqrMagnitude > 0.000025f)
                {
                    _observedControllerPositionVariance = true;
                    _observedRealControllerActivity = true;
                }
                if (ctrlPos.sqrMagnitude > 0.0001f)
                {
                    lastCtrlPos = ctrlPos;
                }
            }

            if (ctrl.TryGetFeatureValue(CommonUsages.isTracked, out bool isTracked) && isTracked)
            {
                if ((ctrl.TryGetFeatureValue(CommonUsages.deviceAngularVelocity, out Vector3 angVel) && angVel.sqrMagnitude > 0.0004f) ||
                    (ctrl.TryGetFeatureValue(CommonUsages.deviceVelocity, out Vector3 linVel) && linVel.sqrMagnitude > 0.0001f))
                {
                    _observedRealControllerActivity = true;
                }
            }

            if (ctrl.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion rot))
            {
                float lenSq = rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w;
                if (lenSq > 0.0001f)
                {
                    if (!hasInitialRot)
                    {
                        initialRot = rot;
                        hasInitialRot = true;
                    }
                    else if (Quaternion.Angle(initialRot, rot) > 2.0f)
                    {
                        _observedRealControllerActivity = true;
                    }
                }
            }

            if (ctrl.TryGetFeatureValue(CommonUsages.trigger, out float trig) && trig > 0.15f)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.triggerButton, out bool trigBtn) && trigBtn)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.grip, out float gripVal) && gripVal > 0.15f)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.gripButton, out bool gripBtn) && gripBtn)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.primaryButton, out bool primBtn) && primBtn)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.secondaryButton, out bool secBtn) && secBtn)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.menuButton, out bool menuBtn) && menuBtn)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.primary2DAxisClick, out bool stickClick) && stickClick)
            {
                _observedRealControllerActivity = true;
            }
            if (ctrl.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 axis) && axis.sqrMagnitude > 0.04f)
            {
                _observedRealControllerActivity = true;
            }
        }

        private bool HasPositionalTracking(InputDevice device)
        {
            if (!device.isValid)
            {
                return false;
            }

            if (device.TryGetFeatureValue(CommonUsages.trackingState, out InputTrackingState state))
            {
                if ((state & InputTrackingState.Position) != 0)
                {
                    if (device.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 pos) && pos.sqrMagnitude > 0.0001f)
                    {
                        return true;
                    }
                }
            }

            if (device.characteristics.HasFlag(InputDeviceCharacteristics.HeadMounted))
            {
                return _observedHeadPositionVariance;
            }

            return _observedControllerPositionVariance;
        }
    }
}
