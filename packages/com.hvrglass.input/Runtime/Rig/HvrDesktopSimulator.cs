using HvrGlass.Core;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 桌面键鼠 VR 模拟器：无需佩戴头显或启动 SteamVR 即可在 Unity Editor 内完成 95% 的逻辑与 UI 调试。
    /// 操作说明：
    /// - 按住【鼠标右键】拖动：模拟华为 VR Glass 头部环视旋转
    /// - 【W/A/S/D】：水平移动位置；【Q/E】：升降视角高度
    /// - 【鼠标移动 + 左键】：模拟主手柄激光射线瞄准与扳机点击
    /// - 【G 键 或 鼠标中键】：模拟手柄侧握键 (Grip)
    /// - 【R 键】：视角重居中 (Recenter)
    /// - 【F1~F4】：运行中实时切换 自动探测 / 桌面模拟 / 3DoF单手柄 / 6DoF双手柄 模式
    /// </summary>
    public sealed class HvrDesktopSimulator
    {
        public float MouseLookSensitivity = 2.4f;
        public float MoveSpeedMetersPerSec = 2.2f;

        private float _yawDeg;
        private float _pitchDeg;
        private Vector3 _rigLocalOffset;

        public Vector3 SimulatedHeadLocalPosition { get; private set; } = new Vector3(0f, 1.25f, 0f);
        public Quaternion SimulatedHeadLocalRotation { get; private set; } = Quaternion.identity;

        public void ResetPose(float baseEyeHeight)
        {
            _yawDeg = 0f;
            _pitchDeg = 0f;
            _rigLocalOffset = new Vector3(0f, baseEyeHeight, 0f);
            SimulatedHeadLocalPosition = _rigLocalOffset;
            SimulatedHeadLocalRotation = Quaternion.identity;
        }

        public void RecenterYaw()
        {
            _yawDeg = 0f;
            _pitchDeg = 0f;
            SimulatedHeadLocalRotation = Quaternion.identity;
        }

        public void PollDebugHotkeys(HvrTrackingModeDetector detector, HvrDisplayGovernor displayGovernor)
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            if (!HvrUnifiedInputManager.SuppressKeyboardSelect && UnityEngine.Input.GetKeyDown(KeyCode.R))
            {
                displayGovernor?.Recenter();
            }

            if (detector == null)
            {
                return;
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.F1))
            {
                detector.ActiveOverride = HvrTrackingModeOverride.AutoDetect;
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F2))
            {
                detector.ActiveOverride = HvrTrackingModeOverride.ForceDesktopSimulator;
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F3))
            {
                detector.ActiveOverride = HvrTrackingModeOverride.ForceThreeDofController;
            }
            else if (UnityEngine.Input.GetKeyDown(KeyCode.F4))
            {
                detector.ActiveOverride = HvrTrackingModeOverride.ForceSixDofControllers;
            }
#endif
        }

        public HvrPointerState StepSimulation(
            Transform rigRoot,
            Camera activeCamera,
            float defaultEyeHeight,
            bool prevSelectHeld,
            bool prevGripHeld)
        {
            if (_rigLocalOffset == Vector3.zero)
            {
                _rigLocalOffset = new Vector3(0f, defaultEyeHeight, 0f);
            }

            bool selectHeld = false;
            bool secondaryHeld = false;
            bool secondaryDown = false;
            bool secondaryUp = false;
            float scrollDelta = 0f;
            bool gripHeld = false;
            bool menuDown = false;
            Vector2 moveInput = Vector2.zero;

#if ENABLE_LEGACY_INPUT_MANAGER
            if (UnityEngine.Input.GetMouseButton(1))
            {
                _yawDeg += UnityEngine.Input.GetAxis("Mouse X") * MouseLookSensitivity;
                _pitchDeg -= UnityEngine.Input.GetAxis("Mouse Y") * MouseLookSensitivity;
                _pitchDeg = Mathf.Clamp(_pitchDeg, -85f, 85f);
            }

            SimulatedHeadLocalRotation = Quaternion.Euler(_pitchDeg, _yawDeg, 0f);

            float h = 0f;
            float v = 0f;
            float verticalDelta = 0f;
            if (!HvrUnifiedInputManager.SuppressKeyboardSelect)
            {
                if (UnityEngine.Input.GetKey(KeyCode.D)) h += 1f;
                if (UnityEngine.Input.GetKey(KeyCode.A)) h -= 1f;
                if (UnityEngine.Input.GetKey(KeyCode.W)) v += 1f;
                if (UnityEngine.Input.GetKey(KeyCode.S)) v -= 1f;

                if (UnityEngine.Input.GetKey(KeyCode.E)) verticalDelta += 1f;
                if (UnityEngine.Input.GetKey(KeyCode.Q)) verticalDelta -= 1f;
            }
            moveInput = Vector2.ClampMagnitude(new Vector2(h, v), 1f);

            Quaternion flatYaw = Quaternion.Euler(0f, _yawDeg, 0f);
            Vector3 planarMove = flatYaw * new Vector3(moveInput.x, 0f, moveInput.y);
            _rigLocalOffset += planarMove * (MoveSpeedMetersPerSec * Time.unscaledDeltaTime);
            _rigLocalOffset.y = Mathf.Clamp(
                _rigLocalOffset.y + verticalDelta * (1.2f * Time.unscaledDeltaTime),
                0.5f,
                2.5f);

            SimulatedHeadLocalPosition = _rigLocalOffset;

            selectHeld = UnityEngine.Input.GetMouseButton(0);
            secondaryHeld = UnityEngine.Input.GetMouseButton(1);
            secondaryDown = UnityEngine.Input.GetMouseButtonDown(1);
            secondaryUp = UnityEngine.Input.GetMouseButtonUp(1);
            scrollDelta = UnityEngine.Input.mouseScrollDelta.y;
            gripHeld = UnityEngine.Input.GetMouseButton(2) || UnityEngine.Input.GetKey(KeyCode.G);
            menuDown = UnityEngine.Input.GetKeyDown(KeyCode.Escape) || UnityEngine.Input.GetKeyDown(KeyCode.Tab);
#endif

            Vector3 headWorldPos = rigRoot != null
                ? rigRoot.TransformPoint(SimulatedHeadLocalPosition)
                : SimulatedHeadLocalPosition;
            Quaternion headWorldRot = rigRoot != null
                ? rigRoot.rotation * SimulatedHeadLocalRotation
                : SimulatedHeadLocalRotation;

            Ray pointerRay;
#if ENABLE_LEGACY_INPUT_MANAGER
            if (activeCamera != null)
            {
                pointerRay = activeCamera.ScreenPointToRay(UnityEngine.Input.mousePosition);
            }
            else
#endif
            {
                pointerRay = new Ray(headWorldPos, headWorldRot * Vector3.forward);
            }

            Vector3 handWorldPos = headWorldPos + headWorldRot * new Vector3(0.18f, -0.22f, 0.28f);
            Vector3 aimPoint = pointerRay.GetPoint(3.0f);
            Vector3 handDir = (aimPoint - handWorldPos).normalized;
            if (handDir.sqrMagnitude < 0.001f)
            {
                handDir = headWorldRot * Vector3.forward;
            }

            return new HvrPointerState
            {
                Role = HvrHandRole.RightHand,
                IsConnected = true,
                IsSixDofPositional = false,
                IsSpatialMouse = true,
                WorldPosition = handWorldPos,
                WorldRotation = Quaternion.LookRotation(handDir, Vector3.up),
                WorldRay = pointerRay,
                SelectHeld = selectHeld,
                SelectDown = selectHeld && !prevSelectHeld,
                SelectUp = !selectHeld && prevSelectHeld,
                SelectValue = selectHeld ? 1f : 0f,
                SecondaryHeld = secondaryHeld,
                SecondaryDown = secondaryDown,
                SecondaryUp = secondaryUp,
                ScrollDelta = scrollDelta,
                GripHeld = gripHeld,
                GripDown = gripHeld && !prevGripHeld,
                GripUp = !gripHeld && prevGripHeld,
                MenuDown = menuDown,
                PrimaryAxis2D = moveInput
            };
        }
    }
}
