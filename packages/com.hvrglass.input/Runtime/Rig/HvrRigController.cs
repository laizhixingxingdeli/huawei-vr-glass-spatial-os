using HvrGlass.Core;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 华为 VR Glass 玩家空间 Rig 组装控制器：
    /// 统一驱动主相机姿态、左右虚拟手锚点（自动兼容 3DoF 肘部模型和 6DoF 真实坐标）、摇杆转向以及射线组件。
    /// </summary>
    [DefaultExecutionOrder(-350)]
    public sealed class HvrRigController : MonoBehaviour
    {
        [Header("Rig Hierarchy (留空将在 Awake 自动构建标准层级)")]
        [SerializeField]
        private Camera _mainCamera;

        [SerializeField]
        private Transform _rightHandAnchor;

        [SerializeField]
        private Transform _leftHandAnchor;

        [Header("Comfort Locomotion")]
        [Tooltip("启用摇杆/方向键舒适定角转向（Snap Turn 30°），有效预防 VR 眩晕")]
        [SerializeField]
        private bool _enableSnapTurn = true;

        [SerializeField]
        private float _snapTurnAngleDeg = 30f;

        private HvrUnifiedInputManager _inputManager;
        private HvrPointerRaycaster _raycaster;
        private HvrLaserPointerView _laserView;
        private bool _snapTurnCoolingDown;

        public Camera MainCamera => _mainCamera;
        public Transform RightHandAnchor => _rightHandAnchor;
        public Transform LeftHandAnchor => _leftHandAnchor;

        private void Awake()
        {
            EnsureHierarchyBuilt();

            _inputManager = GetComponent<HvrUnifiedInputManager>();
            if (_inputManager == null)
            {
                _inputManager = gameObject.AddComponent<HvrUnifiedInputManager>();
            }
            _inputManager.BindRigReferences(transform, _mainCamera);

            _raycaster = GetComponent<HvrPointerRaycaster>();
            if (_raycaster == null)
            {
                _raycaster = gameObject.AddComponent<HvrPointerRaycaster>();
            }

            _laserView = GetComponentInChildren<HvrLaserPointerView>();
            if (_laserView == null)
            {
                var laserGo = new GameObject("HvrLaserPointer");
                laserGo.transform.SetParent(transform, false);
                _laserView = laserGo.AddComponent<HvrLaserPointerView>();
            }

            HvrServiceRegistry.Register(this);
        }

        private void Start()
        {
            if (HvrServiceRegistry.TryResolve(out HvrComfortFader fader) && _mainCamera != null)
            {
                fader.AttachToCamera(_mainCamera);
            }
        }

        private void OnDestroy()
        {
            HvrServiceRegistry.Unregister(this);
        }

        private void LateUpdate()
        {
            if (_inputManager == null)
            {
                return;
            }

            if (_mainCamera != null)
            {
                _mainCamera.transform.SetPositionAndRotation(
                    _inputManager.HeadWorldPosition,
                    _inputManager.HeadWorldRotation);
            }

            SyncHandAnchor(_rightHandAnchor, _inputManager.GetPointer(HvrHandRole.RightHand));
            SyncHandAnchor(_leftHandAnchor, _inputManager.GetPointer(HvrHandRole.LeftHand));

            if (_enableSnapTurn && _inputManager.ActiveTrackingMode != HvrTrackingMode.DesktopSimulator)
            {
                bool aimingAtUi = _raycaster != null && (_raycaster.IsExternalUiHovered || _raycaster.IsHittingInteractable);
                Vector2 stick = _inputManager.PrimaryPointer.PrimaryAxis2D;
                if (!aimingAtUi && Mathf.Abs(stick.y) < 0.35f)
                {
                    ProcessSnapTurn(stick.x);
                }
                else if (Mathf.Abs(stick.x) < 0.25f)
                {
                    _snapTurnCoolingDown = false;
                }
            }
        }

        private static void SyncHandAnchor(Transform anchor, HvrPointerState state)
        {
            if (anchor == null)
            {
                return;
            }

            anchor.gameObject.SetActive(state.IsConnected);
            if (state.IsConnected)
            {
                anchor.SetPositionAndRotation(state.WorldPosition, state.WorldRotation);
            }
        }

        private void ProcessSnapTurn(float horizontalAxis)
        {
            if (Mathf.Abs(horizontalAxis) > 0.68f)
            {
                if (!_snapTurnCoolingDown)
                {
                    _snapTurnCoolingDown = true;
                    float sign = Mathf.Sign(horizontalAxis);
                    transform.RotateAround(_inputManager.HeadWorldPosition, Vector3.up, sign * _snapTurnAngleDeg);
                }
            }
            else if (Mathf.Abs(horizontalAxis) < 0.25f)
            {
                _snapTurnCoolingDown = false;
            }
        }

        private void EnsureHierarchyBuilt()
        {
            if (_mainCamera == null)
            {
                _mainCamera = GetComponentInChildren<Camera>();
                if (_mainCamera == null)
                {
                    var camGo = new GameObject("HvrMainCamera");
                    camGo.tag = "MainCamera";
                    camGo.transform.SetParent(transform, false);
                    _mainCamera = camGo.AddComponent<Camera>();
                    _mainCamera.nearClipPlane = 0.05f;
                    camGo.AddComponent<AudioListener>();
                }
            }

            if (_mainCamera != null)
            {
                // VR 空间影院与 UI 全程采用 sRGB 8-bit 交换链且无 HDR Bloom 后处理，关闭 allowHDR 可直接将双目帧缓冲显存与解析带宽减半
                _mainCamera.allowHDR = false;
                _mainCamera.allowMSAA = true;
            }

            if (_rightHandAnchor == null)
            {
                var rightGo = new GameObject("RightHandAnchor");
                rightGo.transform.SetParent(transform, false);
                _rightHandAnchor = rightGo.transform;
            }

            if (_leftHandAnchor == null)
            {
                var leftGo = new GameObject("LeftHandAnchor");
                leftGo.transform.SetParent(transform, false);
                _leftHandAnchor = leftGo.transform;
            }
        }
    }
}
