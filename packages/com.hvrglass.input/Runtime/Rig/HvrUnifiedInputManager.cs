using HvrGlass.Core;
using UnityEngine;
using UnityEngine.XR;

namespace HvrGlass.Input
{
    /// <summary>
    /// 统一输入总管（IHvrInputService 的标准实现）：
    /// 自动融合 华为原装 6DoF 双手柄、3DoF 手柄、小米蓝牙语音遥控器、头瞄准星与 VR 空间键鼠，
    /// 支持多外设同时在线无感热切换，以及一键唤醒眼镜内置双麦语音与 3D 实景透视。
    /// </summary>
    [DefaultExecutionOrder(-400)]
    public sealed class HvrUnifiedInputManager : MonoBehaviour, IHvrInputService
    {
        [SerializeField]
        [Tooltip("玩家空间根节点（留空则使用当前挂载物体 Transform）")]
        private Transform _rigOrigin;

        [SerializeField]
        [Tooltip("VR 主相机（留空则自动查找 Camera.main）")]
        private Camera _xrCamera;

        private readonly HvrDesktopSimulator _desktopSim = new HvrDesktopSimulator();

        private HvrDeviceProfile _profile;
        private HvrDisplayGovernor _displayGovernor;
        private HvrTrackingModeDetector _trackingDetector;

        private HvrHandRole _preferredPrimaryHand = HvrHandRole.RightHand;
        private float _headYawCalibrationOffsetDeg;
        private float _rightCtrlYawOffsetDeg;
        private float _leftCtrlYawOffsetDeg;
        private Quaternion _lastValidHeadRawRot = Quaternion.identity;
        private Vector3 _lastValidHeadRawPos;

        private HvrPointerState _rightState;
        private HvrPointerState _leftState;
        private HvrPointerState _gazeState;

        private bool _prevRightMenu;
        private bool _prevLeftMenu;
        private bool _prevRightPrimaryBtn;
        private bool _prevLeftPrimaryBtn;
        private bool _prevRightSecondaryBtn;
        private bool _prevLeftSecondaryBtn;
        private bool _prevRightStickClick;
        private bool _prevLeftStickClick;

        // 全系统统一中键长短按（短按 <0.42s 显隐 UI；长按 >=0.42s 重居中/吸天花板）与 6DoF 菜单键长按计时
        public const float MiddleClickLongPressSeconds = 0.42f;
        private bool _midButtonTracking;
        private float _midPressElapsed;
        private bool _midLongPressFired;
        private float _rightMenuHoldSec;
        private bool _rightMenuLongFired;
        private float _leftMenuHoldSec;
        private bool _leftMenuLongFired;
        private bool _prevDesktopMidHeld;
        private Vector3 _lastDesktopMousePos;

        // 无手柄 VR 空间鼠标 + 小米蓝牙语音遥控器状态（Win32 WM_INPUT 全局原始输入，零丢焦点）
        private System.IntPtr _rawMouseHandle = System.IntPtr.Zero;
        private bool _rawMouseInitAttempted;
        private bool _hasRawDeltaThisFrame;
        private HvrRawMouseDelta _frameRawDelta;
        private bool _spatialAnchorInitialized;
        private float _spatialAnchorYawDeg;
        private float _spatialAnchorPitchDeg;
        private Quaternion _spatialCeilingAnchorRot = Quaternion.identity;
        private float _spatialMouseYawOffsetDeg;
        private float _spatialMousePitchOffsetDeg;
        private System.IntPtr _unityWindowHandle = System.IntPtr.Zero;

        /// <summary>打开系统选片对话框或需要真实桌面鼠标操作时可临时暂停光标停靠</summary>
        public static bool SuppressCursorParking { get; set; }

        /// <summary>
        /// 是否将 Windows 鼠标光标停靠在 VR 预览窗口中央（默认 false：彻底禁止启动时抢占/锁死鼠标；
        /// 仅在用户主动按 Ctrl+Shift+M 时按需开启，失焦自动释放）。
        /// </summary>
        public static bool EnableCursorParking { get; set; } = false;

        /// <summary>嵌入式网页文本框处于中文输入焦点时，禁用 Space/Enter/方向键触发 VR 遥控</summary>
        public static bool SuppressKeyboardSelect { get; set; }

        public HvrTrackingMode ActiveTrackingMode =>
            _trackingDetector != null ? _trackingDetector.CurrentMode : HvrTrackingMode.DesktopSimulator;

        public Vector3 HeadWorldPosition { get; private set; } = new Vector3(0f, 1.25f, 0f);
        public Quaternion HeadWorldRotation { get; private set; } = Quaternion.identity;
        public Vector3 HeadLocalPosition { get; private set; } = new Vector3(0f, 1.25f, 0f);
        public Quaternion HeadLocalRotation { get; private set; } = Quaternion.identity;

        public HvrPointerState PrimaryPointer { get; private set; }
        public HvrPointerState SecondaryPointer { get; private set; }

        public bool VoiceTriggerDown { get; private set; }
        public bool PassthroughToggleDown { get; private set; }
        public HvrRemoteActionFlags RemoteActionsDown { get; private set; }

        public void BindRigReferences(Transform rigOrigin, Camera xrCamera)
        {
            _rigOrigin = rigOrigin;
            _xrCamera = xrCamera;
        }

        private void Awake()
        {
            if (_rigOrigin == null)
            {
                _rigOrigin = transform;
            }

            if (_xrCamera == null)
            {
                _xrCamera = Camera.main;
            }

            HvrServiceRegistry.Register<IHvrInputService>(this);
        }

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _profile);
            HvrServiceRegistry.TryResolve(out _displayGovernor);
            HvrServiceRegistry.TryResolve(out _trackingDetector);

            float eyeHeight = _profile != null ? _profile.SeatedEyeHeightMeters : 1.25f;
            _desktopSim.ResetPose(eyeHeight);

            if (_displayGovernor != null)
            {
                _displayGovernor.OnRecentered += HandleRecentered;
                _displayGovernor.OnHardwareRecentered += HandleHardwareRecentered;
            }
        }

        private void OnDestroy()
        {
            if (_displayGovernor != null)
            {
                _displayGovernor.OnRecentered -= HandleRecentered;
                _displayGovernor.OnHardwareRecentered -= HandleHardwareRecentered;
            }

            ReleaseRawMouse();
            HvrServiceRegistry.Unregister<IHvrInputService>(this);
        }

        private void EnsureRawMouseStarted()
        {
            if (_rawMouseInitAttempted || !Application.isPlaying)
            {
                return;
            }
            _rawMouseInitAttempted = true;
            try
            {
                _rawMouseHandle = HvrRawMouseNative.hvr_raw_mouse_create();
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
                _unityWindowHandle = HvrRawMouseNative.GetActiveWindow();
#endif
            }
            catch (System.Exception ex)
            {
                _rawMouseHandle = System.IntPtr.Zero;
                HvrRuntimeConfigStore.LogWarningRateLimited("raw_mouse_init", $"[HvrUnifiedInput] 初始化 hvr_raw_mouse.dll 失败（回退标准输入）：{ex.Message}");
            }
        }

        private void ReleaseRawMouse()
        {
            if (_rawMouseHandle != System.IntPtr.Zero)
            {
                try { HvrRawMouseNative.hvr_raw_mouse_destroy(_rawMouseHandle); }
                catch (System.Exception ex) { HvrRuntimeConfigStore.LogWarningRateLimited("raw_mouse_destroy", $"[HvrUnifiedInput] 释放原始鼠标句柄异常：{ex.Message}"); }
                _rawMouseHandle = System.IntPtr.Zero;
            }
        }

        public void RecenterSpatialMouseToHead()
        {
            Vector3 fwd = HeadWorldRotation * Vector3.forward;
            if (fwd.sqrMagnitude < 0.0001f)
            {
                fwd = Vector3.forward;
            }
            fwd.Normalize();

            Vector3 flatFwd = new Vector3(fwd.x, 0f, fwd.z);
            if (flatFwd.sqrMagnitude > 0.0001f)
            {
                _spatialAnchorYawDeg = Mathf.Atan2(flatFwd.x, flatFwd.z) * Mathf.Rad2Deg;
            }
            float pitch = -Mathf.Asin(Mathf.Clamp(fwd.y, -0.995f, 0.995f)) * Mathf.Rad2Deg;
            _spatialAnchorPitchDeg = HvrPassthroughRuntimeBridge.IsReclinedMode
                ? Mathf.Clamp(pitch, -89f, 65f)
                : Mathf.Clamp(pitch, -42f, 36f);

            _spatialCeilingAnchorRot = BuildGimbalFreeHeadAnchor(fwd, HeadWorldRotation);
            _spatialMouseYawOffsetDeg = 0f;
            _spatialMousePitchOffsetDeg = 0f;
            _spatialAnchorInitialized = true;
        }

        private static Quaternion BuildGimbalFreeHeadAnchor(Vector3 fwd, Quaternion headRot)
        {
            Vector3 headUp = headRot * Vector3.up;
            Vector3 orthoHeadUp = Vector3.ProjectOnPlane(headUp, fwd);
            if (orthoHeadUp.sqrMagnitude < 0.0001f)
            {
                orthoHeadUp = Vector3.up;
            }
            else
            {
                orthoHeadUp.Normalize();
            }

            float absY = Mathf.Abs(fwd.y);
            if (absY >= 0.88f)
            {
                return Quaternion.LookRotation(fwd, orthoHeadUp);
            }

            Vector3 orthoWorldUp = Vector3.ProjectOnPlane(Vector3.up, fwd);
            if (orthoWorldUp.sqrMagnitude < 0.0001f)
            {
                return Quaternion.LookRotation(fwd, orthoHeadUp);
            }
            orthoWorldUp.Normalize();

            Vector3 upAxis = absY <= 0.52f
                ? orthoWorldUp
                : Vector3.Slerp(orthoWorldUp, orthoHeadUp, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.52f, 0.88f, absY))).normalized;
            return Quaternion.LookRotation(fwd, upAxis);
        }

        private void PollGlobalRawDevicesForFrame()
        {
            _hasRawDeltaThisFrame = false;
            _frameRawDelta = default;
            RemoteActionsDown = HvrRemoteActionFlags.None;
            VoiceTriggerDown = false;
            PassthroughToggleDown = false;

            EnsureRawMouseStarted();
            if (_rawMouseHandle != System.IntPtr.Zero &&
                HvrRawMouseNative.hvr_raw_mouse_poll(_rawMouseHandle, out HvrRawMouseDelta delta) != 0)
            {
                _hasRawDeltaThisFrame = true;
                _frameRawDelta = delta;

                HvrRemoteActionFlags acts = (HvrRemoteActionFlags)delta.remote_actions_down;
                if (SuppressKeyboardSelect)
                {
                    // 当用户在网页输入框中文打字时，方向键与回车归输入框所有，但保留语音键、透视键与遥控器专用返回/主页键
                    acts &= ~(HvrRemoteActionFlags.Up | HvrRemoteActionFlags.Down |
                              HvrRemoteActionFlags.Left | HvrRemoteActionFlags.Right |
                              HvrRemoteActionFlags.Ok);
                }

                RemoteActionsDown = acts;

                // 鼠标侧键 4 (XButton1) 或 小米蓝牙遥控器语音键 / F2 -> 一键唤醒眼镜双麦语音
                if ((delta.buttons_down & 8u) != 0 || (acts & HvrRemoteActionFlags.Voice) != 0)
                {
                    VoiceTriggerDown = true;
                }

                // 鼠标侧键 5 (XButton2) 或 Pause -> 一键切换 3D 实景透视 / 桌面键鼠窗
                if ((delta.buttons_down & 16u) != 0 || (acts & HvrRemoteActionFlags.Passthrough) != 0)
                {
                    PassthroughToggleDown = true;
                }
            }

#if ENABLE_LEGACY_INPUT_MANAGER
            if (!VoiceTriggerDown && UnityEngine.Input.GetKeyDown(KeyCode.F2))
            {
                VoiceTriggerDown = true;
            }
            if (!PassthroughToggleDown && UnityEngine.Input.GetKeyDown(KeyCode.Pause))
            {
                PassthroughToggleDown = true;
            }
#endif
        }

        private void Update()
        {
            if (_xrCamera == null)
            {
                _xrCamera = Camera.main;
            }

            PollGlobalRawDevicesForFrame();
            _desktopSim.PollDebugHotkeys(_trackingDetector, _displayGovernor);

            HvrTrackingMode mode = ActiveTrackingMode;
            float baseEyeHeight = _profile != null ? _profile.SeatedEyeHeightMeters : 1.25f;

            if (mode == HvrTrackingMode.DesktopSimulator)
            {
                UpdateDesktopSimulation(baseEyeHeight);
                return;
            }

            UpdateXrHeadPose(mode, baseEyeHeight);
            UpdateXrPointers(mode);
        }

        public HvrPointerState GetPointer(HvrHandRole role)
        {
            switch (role)
            {
                case HvrHandRole.RightHand:
                    return _rightState;
                case HvrHandRole.LeftHand:
                    return _leftState;
                default:
                    return _gazeState;
            }
        }

        public void SendHapticImpulse(HvrHandRole role, float amplitude = 0.35f, float durationSeconds = 0.05f)
        {
            if (ActiveTrackingMode == HvrTrackingMode.DesktopSimulator || role == HvrHandRole.HeadGaze)
            {
                return;
            }

            XRNode node = role == HvrHandRole.LeftHand ? XRNode.LeftHand : XRNode.RightHand;
            InputDevice device = InputDevices.GetDeviceAtXRNode(node);
            if (device.isValid && device.TryGetHapticCapabilities(out HapticCapabilities caps) && caps.supportsImpulse)
            {
                device.SendHapticImpulse(0u, Mathf.Clamp01(amplitude), Mathf.Max(0.01f, durationSeconds));
            }
        }

        private void UpdateDesktopSimulation(float baseEyeHeight)
        {
            _rightState = _desktopSim.StepSimulation(
                _rigOrigin,
                _xrCamera,
                baseEyeHeight,
                _rightState.SelectHeld,
                _rightState.GripHeld);
            _rightState.VoiceTriggerDown = VoiceTriggerDown;
            _rightState.PassthroughToggleDown = PassthroughToggleDown;

#if ENABLE_LEGACY_INPUT_MANAGER
            bool deskMidHeld = UnityEngine.Input.GetMouseButton(2);
            bool deskMidDown = deskMidHeld && !_prevDesktopMidHeld;
            bool deskMidUp = !deskMidHeld && _prevDesktopMidHeld;
            _prevDesktopMidHeld = deskMidHeld;

            EvaluateMiddleClickUnified(
                deskMidHeld,
                deskMidDown,
                deskMidUp,
                Time.unscaledDeltaTime,
                out bool toggleHud,
                out bool recenter,
                out float holdProg);

            _rightState.ToggleHudTriggered = toggleHud;
            _rightState.RecenterTriggered = recenter;
            _rightState.RecenterHoldProgress01 = holdProg;
            _rightState.ScrollDelta = UnityEngine.Input.mouseScrollDelta.y;
            Vector3 curMp = UnityEngine.Input.mousePosition;
            _rightState.HasPointerMovedThisFrame = (curMp - _lastDesktopMousePos).sqrMagnitude > 0.25f;
            _lastDesktopMousePos = curMp;
#endif

            HeadLocalPosition = _desktopSim.SimulatedHeadLocalPosition;
            HeadLocalRotation = _desktopSim.SimulatedHeadLocalRotation;
            HeadWorldPosition = _rigOrigin.TransformPoint(HeadLocalPosition);
            HeadWorldRotation = _rigOrigin.rotation * HeadLocalRotation;

            _leftState = default;
            _gazeState = BuildGazePointerFromHead(_gazeState.SelectHeld);

            PrimaryPointer = _rightState;
            SecondaryPointer = default;
        }

        /// <summary>
        /// 全系统统一鼠标中键短按/长按解算器（静态纯函数可单元测试）：
        /// - 短按松手（&lt;0.42s）：触发 ToggleHud（全局显隐 UI）；
        /// - 长按满 0.42s：瞬间触发 Recenter（重居中 / 平躺自动吸附天花板），松手不再误切 UI 显隐；
        /// - 0.08s ~ 0.42s 期间线性输出 holdProgress01 (0..1) 驱动空间光标外圈冰蓝环形进度。
        /// </summary>
        public static void EvaluateHoldTapState(
            bool held,
            bool down,
            bool up,
            float dt,
            ref bool tracking,
            ref float elapsed,
            ref bool longFired,
            out bool shortTapTriggered,
            out bool longHoldTriggered,
            out float holdProgress01)
        {
            shortTapTriggered = false;
            longHoldTriggered = false;
            holdProgress01 = 0f;

            if (down)
            {
                tracking = true;
                elapsed = 0f;
                longFired = false;
            }

            if (tracking && held)
            {
                elapsed += Mathf.Max(0f, dt);
                if (!longFired)
                {
                    holdProgress01 = Mathf.Clamp01(Mathf.InverseLerp(0.08f, MiddleClickLongPressSeconds, elapsed));
                    if (elapsed >= MiddleClickLongPressSeconds)
                    {
                        longFired = true;
                        longHoldTriggered = true;
                        holdProgress01 = 1f;
                    }
                }
                else
                {
                    holdProgress01 = 1f;
                }
            }

            if (up)
            {
                if (tracking && !longFired)
                {
                    shortTapTriggered = true;
                }
                tracking = false;
                elapsed = 0f;
                longFired = false;
                holdProgress01 = 0f;
            }
            else if (!held && tracking)
            {
                tracking = false;
                elapsed = 0f;
                longFired = false;
                holdProgress01 = 0f;
            }
        }

        private void EvaluateMiddleClickUnified(
            bool held,
            bool down,
            bool up,
            float dt,
            out bool toggleHud,
            out bool recenter,
            out float holdProgress01)
        {
            EvaluateHoldTapState(
                held,
                down,
                up,
                dt,
                ref _midButtonTracking,
                ref _midPressElapsed,
                ref _midLongPressFired,
                out toggleHud,
                out recenter,
                out holdProgress01);
        }

        private void UpdateXrHeadPose(HvrTrackingMode mode, float baseEyeHeight)
        {
            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            Quaternion rawRot = _lastValidHeadRawRot;
            if (head.isValid && head.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion devRot))
            {
                float lenSq = devRot.x * devRot.x + devRot.y * devRot.y + devRot.z * devRot.z + devRot.w * devRot.w;
                if (lenSq > 0.0001f)
                {
                    rawRot = devRot;
                    _lastValidHeadRawRot = devRot;
                }
            }

            Quaternion calibratedRot = Quaternion.Euler(0f, _headYawCalibrationOffsetDeg, 0f) * rawRot;
            HeadLocalRotation = calibratedRot;

            Vector3 devPos = Vector3.zero;
            bool has6DofHead = head.isValid
                               && head.TryGetFeatureValue(CommonUsages.devicePosition, out devPos)
                               && devPos.sqrMagnitude > 0.0001f;

            bool addSeatedEyeOffset = _displayGovernor == null || !_displayGovernor.IsFloorOriginActive;
            Vector3 originOffset = addSeatedEyeOffset ? new Vector3(0f, baseEyeHeight, 0f) : Vector3.zero;

            if (has6DofHead)
            {
                _lastValidHeadRawPos = devPos;
                Vector3 extraY = (!addSeatedEyeOffset || devPos.y > 0.55f) ? Vector3.zero : originOffset;
                HeadLocalPosition = extraY + (Quaternion.Euler(0f, _headYawCalibrationOffsetDeg, 0f) * devPos);
            }
            else if (_lastValidHeadRawPos.sqrMagnitude > 0.0001f)
            {
                Vector3 extraY = (!addSeatedEyeOffset || _lastValidHeadRawPos.y > 0.55f) ? Vector3.zero : originOffset;
                HeadLocalPosition = extraY + (Quaternion.Euler(0f, _headYawCalibrationOffsetDeg, 0f) * _lastValidHeadRawPos);
            }
            else
            {
                HeadLocalPosition = HvrThreeDofKinematics.SolveHeadLocalPosition(HeadLocalRotation, baseEyeHeight);
            }

            HeadWorldPosition = _rigOrigin.TransformPoint(HeadLocalPosition);
            HeadWorldRotation = _rigOrigin.rotation * HeadLocalRotation;
        }

        private void UpdateXrPointers(HvrTrackingMode mode)
        {
            _gazeState = BuildGazePointerFromHead(_gazeState.SelectHeld);

            if (mode == HvrTrackingMode.ThreeDofGaze)
            {
                _rightState = default;
                _leftState = default;
                PrimaryPointer = _gazeState;
                SecondaryPointer = default;
                return;
            }

            bool isSixDof = mode == HvrTrackingMode.SixDofControllers;
            _rightState = ReadHandDeviceState(
                XRNode.RightHand,
                HvrHandRole.RightHand,
                isSixDof,
                _rightCtrlYawOffsetDeg,
                _rightState.SelectHeld,
                _rightState.GripHeld,
                ref _prevRightMenu,
                ref _prevRightPrimaryBtn,
                ref _prevRightSecondaryBtn,
                ref _prevRightStickClick,
                ref _rightMenuHoldSec,
                ref _rightMenuLongFired);

            _leftState = ReadHandDeviceState(
                XRNode.LeftHand,
                HvrHandRole.LeftHand,
                isSixDof,
                _leftCtrlYawOffsetDeg,
                _leftState.SelectHeld,
                _leftState.GripHeld,
                ref _prevLeftMenu,
                ref _prevLeftPrimaryBtn,
                ref _prevLeftSecondaryBtn,
                ref _prevLeftStickClick,
                ref _leftMenuHoldSec,
                ref _leftMenuLongFired);

            if (_rightState.VoiceTriggerDown || _leftState.VoiceTriggerDown)
            {
                VoiceTriggerDown = true;
                SendHapticImpulse(_rightState.VoiceTriggerDown ? HvrHandRole.RightHand : HvrHandRole.LeftHand, 0.40f, 0.045f);
            }
            if (_rightState.PassthroughToggleDown || _leftState.PassthroughToggleDown)
            {
                PassthroughToggleDown = true;
                SendHapticImpulse(_rightState.PassthroughToggleDown ? HvrHandRole.RightHand : HvrHandRole.LeftHand, 0.40f, 0.045f);
            }

            // 自动根据用户最近扣动扳机的手切换主指针
            if (_rightState.SelectDown)
            {
                _preferredPrimaryHand = HvrHandRole.RightHand;
            }
            else if (_leftState.SelectDown)
            {
                _preferredPrimaryHand = HvrHandRole.LeftHand;
            }

            if (_preferredPrimaryHand == HvrHandRole.LeftHand && _leftState.IsConnected)
            {
                PrimaryPointer = _leftState;
                SecondaryPointer = _rightState;
            }
            else if (_rightState.IsConnected)
            {
                PrimaryPointer = _rightState;
                SecondaryPointer = _leftState;
            }
            else if (_leftState.IsConnected)
            {
                PrimaryPointer = _leftState;
                SecondaryPointer = default;
            }
            else
            {
                PrimaryPointer = _gazeState;
                SecondaryPointer = default;
            }
        }

        private HvrPointerState ReadHandDeviceState(
            XRNode node,
            HvrHandRole role,
            bool useSixDofPosition,
            float yawOffsetDeg,
            bool prevSelect,
            bool prevGrip,
            ref bool prevMenu,
            ref bool prevPrimaryBtn,
            ref bool prevSecondaryBtn,
            ref bool prevStickClick,
            ref float menuHoldSec,
            ref bool menuLongFired)
        {
            InputDevice dev = InputDevices.GetDeviceAtXRNode(node);
            if (!dev.isValid)
            {
                prevMenu = false;
                prevPrimaryBtn = false;
                prevSecondaryBtn = false;
                prevStickClick = false;
                menuHoldSec = 0f;
                menuLongFired = false;
                return new HvrPointerState { Role = role, IsConnected = false };
            }

            Quaternion localRot = HeadLocalRotation;
            if (dev.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion rawRot))
            {
                localRot = Quaternion.Euler(0f, yawOffsetDeg, 0f) * rawRot;
            }

            Vector3 localPos;
            bool actualSixDof = false;
            if (useSixDofPosition
                && dev.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 rawPos)
                && rawPos.sqrMagnitude > 0.0001f)
            {
                localPos = Quaternion.Euler(0f, _headYawCalibrationOffsetDeg, 0f) * rawPos;
                actualSixDof = true;
            }
            else
            {
                localPos = HvrThreeDofKinematics.SolveControllerLocalPosition(
                    HeadLocalPosition,
                    HeadLocalRotation,
                    localRot,
                    role);
            }

            float triggerVal = 0f;
            if (dev.TryGetFeatureValue(CommonUsages.trigger, out float analogTrigger))
            {
                triggerVal = analogTrigger;
            }

            bool triggerBtn = false;
            dev.TryGetFeatureValue(CommonUsages.triggerButton, out triggerBtn);

            bool primaryBtnHeld = false;
            dev.TryGetFeatureValue(CommonUsages.primaryButton, out primaryBtnHeld);
            bool primaryBtnDown = primaryBtnHeld && !prevPrimaryBtn;
            bool primaryBtnUp = !primaryBtnHeld && prevPrimaryBtn;
            prevPrimaryBtn = primaryBtnHeld;

            bool secondaryBtnHeld = false;
            dev.TryGetFeatureValue(CommonUsages.secondaryButton, out secondaryBtnHeld);
            bool secondaryBtnDown = secondaryBtnHeld && !prevSecondaryBtn;
            prevSecondaryBtn = secondaryBtnHeld;

            bool stickClickHeld = false;
            dev.TryGetFeatureValue(CommonUsages.primary2DAxisClick, out stickClickHeld);
            bool stickClickDown = stickClickHeld && !prevStickClick;
            prevStickClick = stickClickHeld;

            // 兼容 3DoF 手柄把主点击映射在 primaryButton，6DoF 双手柄则将 A/X 键作为次级键（唤出/隐藏栏），B/Y 键唤醒眼镜语音
            // Par-CG012 扳机/侧握为 4 档（0/0.25/0.50/0.75/1.00），>= 0.45f 配合运行时迟滞锁存让轻点快点也跟手
            bool selectHeld = triggerBtn || triggerVal >= 0.45f || (!actualSixDof && primaryBtnHeld);
            if (selectHeld && triggerVal < 0.45f)
            {
                triggerVal = 1f;
            }

            float gripVal = 0f;
            dev.TryGetFeatureValue(CommonUsages.grip, out gripVal);
            bool gripBtn = false;
            dev.TryGetFeatureValue(CommonUsages.gripButton, out gripBtn);
            bool gripHeld = gripBtn || gripVal >= 0.45f;

            bool menuHeld = false;
            dev.TryGetFeatureValue(CommonUsages.menuButton, out menuHeld);
            bool menuDown = menuHeld && !prevMenu;
            bool menuUp = !menuHeld && prevMenu;
            prevMenu = menuHeld;

            // 6DoF 手柄菜单键长按 0.42s 同样触发重居中（带光标环形进度）
            bool menuTracking = menuHoldSec > 0f || menuDown;
            EvaluateHoldTapState(
                menuHeld,
                menuDown,
                menuUp,
                Time.unscaledDeltaTime,
                ref menuTracking,
                ref menuHoldSec,
                ref menuLongFired,
                out bool _,
                out bool menuLongRecenter,
                out float menuHoldProg);

            // 左手柄按下摇杆或菜单键长按：统一触发重居中；A/X 键：统一触发显隐 UI；Grip 专用于直接抓屏拖移
            bool recenterTriggered = menuLongRecenter || (actualSixDof && role == HvrHandRole.LeftHand && stickClickDown);
            bool toggleHudTriggered = actualSixDof && primaryBtnDown;

            Vector2 axis2D = Vector2.zero;
            dev.TryGetFeatureValue(CommonUsages.primary2DAxis, out axis2D);

            Vector3 worldPos = _rigOrigin.TransformPoint(localPos);
            Quaternion worldRot = _rigOrigin.rotation * localRot;
            Vector3 rayDir = worldRot * Vector3.forward;

            bool gripDown = gripHeld && !prevGrip;
            if (recenterTriggered)
            {
                SendHapticImpulse(role, 0.55f, 0.055f);
            }
            else if (gripDown || toggleHudTriggered)
            {
                SendHapticImpulse(role, 0.28f, 0.025f);
            }

            return new HvrPointerState
            {
                Role = role,
                IsConnected = true,
                IsSixDofPositional = actualSixDof,
                WorldPosition = worldPos,
                WorldRotation = worldRot,
                WorldRay = new Ray(worldPos, rayDir),
                SelectHeld = selectHeld,
                SelectDown = selectHeld && !prevSelect,
                SelectUp = !selectHeld && prevSelect,
                SelectValue = triggerVal,
                SecondaryHeld = actualSixDof && primaryBtnHeld,
                SecondaryDown = actualSixDof && primaryBtnDown,
                SecondaryUp = actualSixDof && primaryBtnUp,
                IsRightClickNative = false,
                GripHeld = gripHeld,
                GripDown = gripDown,
                GripUp = !gripHeld && prevGrip,
                ToggleHudTriggered = toggleHudTriggered,
                RecenterTriggered = recenterTriggered,
                RecenterHoldProgress01 = menuHoldProg,
                HasPointerMovedThisFrame = true,
                MenuDown = menuDown,
                VoiceTriggerDown = secondaryBtnDown,
                PassthroughToggleDown = actualSixDof && role == HvrHandRole.RightHand && stickClickDown,
                PrimaryAxis2D = axis2D
            };
        }

        private HvrPointerState BuildGazePointerFromHead(bool prevSelect)
        {
            bool prevSecondary = _gazeState.SecondaryHeld;
            bool prevGrip = _gazeState.GripHeld;

            if (_hasRawDeltaThisFrame)
            {
                HvrRawMouseDelta delta = _frameRawDelta;
                if (!_spatialAnchorInitialized)
                {
                    RecenterSpatialMouseToHead();
                }

                Vector3 headFwd = HeadWorldRotation * Vector3.forward;
                if (headFwd.sqrMagnitude < 0.0001f) headFwd = Vector3.forward;
                headFwd.Normalize();

                bool useCeilingQuatFrame = HvrPassthroughRuntimeBridge.IsReclinedMode || Mathf.Abs(headFwd.y) > 0.55f;
                if (useCeilingQuatFrame)
                {
                    Quaternion headTargetAnchor = BuildGimbalFreeHeadAnchor(headFwd, HeadWorldRotation);
                    float angDiff = Quaternion.Angle(_spatialCeilingAnchorRot, headTargetAnchor);
                    if (angDiff > 22f)
                    {
                        _spatialCeilingAnchorRot = Quaternion.RotateTowards(_spatialCeilingAnchorRot, headTargetAnchor, angDiff - 22f);
                    }
                }
                else
                {
                    Vector3 flatFwd = new Vector3(headFwd.x, 0f, headFwd.z);
                    if (flatFwd.sqrMagnitude > 0.001f)
                    {
                        float headYaw = Mathf.Atan2(flatFwd.x, flatFwd.z) * Mathf.Rad2Deg;
                        float yawDiff = Mathf.DeltaAngle(_spatialAnchorYawDeg, headYaw);
                        if (Mathf.Abs(yawDiff) > 22f)
                        {
                            float excess = yawDiff - Mathf.Sign(yawDiff) * 22f;
                            _spatialAnchorYawDeg += excess;
                        }
                    }
                    float headPitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(headFwd.y, -0.95f, 0.95f)) * Mathf.Rad2Deg, -45f, 40f);
                    float pitchDiff = headPitch - _spatialAnchorPitchDeg;
                    if (Mathf.Abs(pitchDiff) > 16f)
                    {
                        _spatialAnchorPitchDeg += pitchDiff - Mathf.Sign(pitchDiff) * 16f;
                    }
                    _spatialCeilingAnchorRot = Quaternion.Euler(_spatialAnchorPitchDeg, _spatialAnchorYawDeg, 0f);
                }

                const float degPerCount = 0.048f;
                _spatialMouseYawOffsetDeg = Mathf.Clamp(_spatialMouseYawOffsetDeg + delta.dx * degPerCount, -46f, 46f);
                _spatialMousePitchOffsetDeg = Mathf.Clamp(_spatialMousePitchOffsetDeg + delta.dy * degPerCount, -34f, 34f);

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
                bool ctrlShiftHeld = (UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl)) &&
                                     (UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift));
                if (ctrlShiftHeld && UnityEngine.Input.GetKeyDown(KeyCode.M))
                {
                    EnableCursorParking = !EnableCursorParking;
                }

                if (EnableCursorParking && Application.isFocused && !SuppressCursorParking)
                {
                    if (_unityWindowHandle == System.IntPtr.Zero)
                    {
                        _unityWindowHandle = HvrRawMouseNative.GetForegroundWindow();
                    }
                    if (_unityWindowHandle != System.IntPtr.Zero &&
                        HvrRawMouseNative.GetWindowRect(_unityWindowHandle, out HvrRawMouseNative.WinRect rc) &&
                        (rc.Right - rc.Left) > 80 && (rc.Bottom - rc.Top) > 80)
                    {
                        HvrRawMouseNative.SetCursorPos((rc.Left + rc.Right) / 2, (rc.Top + rc.Bottom) / 2);
                    }
                }
#endif

                bool rawLeftHeld = (delta.buttons_held & 1u) != 0;
                bool rawLeftDown = (delta.buttons_down & 1u) != 0 || ((RemoteActionsDown & HvrRemoteActionFlags.Ok) != 0);
                bool rawLeftUp = (delta.buttons_up & 1u) != 0;

                bool keySelect = false;
#if ENABLE_LEGACY_INPUT_MANAGER
                if (!SuppressKeyboardSelect)
                {
                    keySelect = UnityEngine.Input.GetKey(KeyCode.Space) || UnityEngine.Input.GetKey(KeyCode.Return);
                }
#endif
                bool selectHeld = rawLeftHeld || keySelect;
                bool selectDown = rawLeftDown || (selectHeld && !prevSelect);
                bool selectUp = rawLeftUp || (!selectHeld && prevSelect);

                bool remoteBack = (RemoteActionsDown & HvrRemoteActionFlags.Back) != 0;
                bool remoteMenu = (RemoteActionsDown & HvrRemoteActionFlags.HomeMenu) != 0;

                // 原生鼠标右键 100% 释放给网页与 Windows 桌面使用，不再劫持为显隐栏
                bool secHeld = (delta.buttons_held & 2u) != 0;
                bool secDown = (delta.buttons_down & 2u) != 0 || (secHeld && !prevSecondary);
                bool secUp = (delta.buttons_up & 2u) != 0 || (!secHeld && prevSecondary);

                // 空间鼠标中键：短按 (<0.42s) 统一显隐 UI；长按 (>=0.42s) 统一重居中/吸天花板
                bool midHeld = (delta.buttons_held & 4u) != 0;
                bool midDown = (delta.buttons_down & 4u) != 0 || (midHeld && !prevGrip);
                bool midUp = (delta.buttons_up & 4u) != 0 || (!midHeld && prevGrip);

                EvaluateMiddleClickUnified(
                    midHeld,
                    midDown,
                    midUp,
                    Time.unscaledDeltaTime,
                    out bool toggleHudTriggered,
                    out bool recenterTriggered,
                    out float recenterHoldProg);

                bool movedThisFrame = (delta.dx != 0) || (delta.dy != 0) || (delta.wheel != 0) ||
                                      rawLeftDown || secDown || midDown;

                Quaternion aimRot = useCeilingQuatFrame
                    ? (_spatialCeilingAnchorRot * Quaternion.Euler(_spatialMousePitchOffsetDeg, _spatialMouseYawOffsetDeg, 0f))
                    : Quaternion.Euler(
                        _spatialAnchorPitchDeg + _spatialMousePitchOffsetDeg,
                        _spatialAnchorYawDeg + _spatialMouseYawOffsetDeg,
                        0f);

                return new HvrPointerState
                {
                    Role = HvrHandRole.HeadGaze,
                    IsConnected = true,
                    IsSixDofPositional = false,
                    IsSpatialMouse = true,
                    WorldPosition = HeadWorldPosition,
                    WorldRotation = aimRot,
                    WorldRay = new Ray(HeadWorldPosition, aimRot * Vector3.forward),
                    SelectHeld = selectHeld,
                    SelectDown = selectDown,
                    SelectUp = selectUp,
                    SelectValue = selectHeld ? 1f : 0f,
                    SecondaryHeld = secHeld,
                    SecondaryDown = secDown,
                    SecondaryUp = secUp,
                    IsRightClickNative = true,
                    ScrollDelta = delta.wheel / 120.0f,
                    GripHeld = midHeld,
                    GripDown = midDown,
                    GripUp = midUp,
                    ToggleHudTriggered = toggleHudTriggered,
                    RecenterTriggered = recenterTriggered,
                    RecenterHoldProgress01 = recenterHoldProg,
                    HasPointerMovedThisFrame = movedThisFrame,
                    MenuDown = remoteBack || remoteMenu,
                    VoiceTriggerDown = VoiceTriggerDown,
                    PassthroughToggleDown = PassthroughToggleDown
                };
            }

            bool fallbackSelect = false;
#if ENABLE_LEGACY_INPUT_MANAGER
            fallbackSelect = UnityEngine.Input.GetMouseButton(0)
                             || (!SuppressKeyboardSelect && (UnityEngine.Input.GetKey(KeyCode.Space) || UnityEngine.Input.GetKey(KeyCode.Return)));
#endif
            return new HvrPointerState
            {
                Role = HvrHandRole.HeadGaze,
                IsConnected = true,
                IsSixDofPositional = false,
                IsSpatialMouse = false,
                WorldPosition = HeadWorldPosition,
                WorldRotation = HeadWorldRotation,
                WorldRay = new Ray(HeadWorldPosition, HeadWorldRotation * Vector3.forward),
                SelectHeld = fallbackSelect,
                SelectDown = fallbackSelect && !prevSelect,
                SelectUp = !fallbackSelect && prevSelect,
                SelectValue = fallbackSelect ? 1f : 0f,
                VoiceTriggerDown = VoiceTriggerDown,
                PassthroughToggleDown = PassthroughToggleDown
            };
        }

        private void HandleHardwareRecentered()
        {
            _headYawCalibrationOffsetDeg = 0f;
            _lastValidHeadRawPos = Vector3.zero;
            _desktopSim.RecenterYaw();
            RecenterSpatialMouseToHead();
        }

        private void HandleRecentered()
        {
            _desktopSim.RecenterYaw();
            RecenterSpatialMouseToHead();

            // 在真实 OpenXR 运行时下，Unity 直接从 OpenXR xrLocateViews 渲染左右眼，
            // 不可额外叠加软件 _headYawCalibrationOffsetDeg，否则脚本头姿/穹顶位置/自动对焦方向会与双目渲染失步！
            if (_displayGovernor != null && _displayGovernor.IsXrDisplayRunning)
            {
                _headYawCalibrationOffsetDeg = 0f;
                return;
            }

            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if (head.isValid && head.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion headRot))
            {
                _headYawCalibrationOffsetDeg = -headRot.eulerAngles.y;
            }

            InputDevice right = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            if (right.isValid && right.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion rightRot))
            {
                _rightCtrlYawOffsetDeg = -rightRot.eulerAngles.y;
            }

            InputDevice left = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            if (left.isValid && left.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion leftRot))
            {
                _leftCtrlYawOffsetDeg = -leftRot.eulerAngles.y;
            }
        }
    }
}
