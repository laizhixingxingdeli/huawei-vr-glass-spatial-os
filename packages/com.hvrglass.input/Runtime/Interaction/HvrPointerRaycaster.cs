using HvrGlass.Core;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 统一主指针物理射线检测器：驱动场景中所有 IHvrInteractable 物体的悬停、按下、点击与微震动反馈，
    /// 同时向激光渲染器输出当前射线落点坐标。
    /// </summary>
    [DefaultExecutionOrder(-300)]
    public sealed class HvrPointerRaycaster : MonoBehaviour
    {
        [SerializeField]
        [Range(1f, 50f)]
        private float _maxRayDistance = 15f;

        [SerializeField]
        private LayerMask _raycastLayers = ~0;

        private IHvrInputService _inputService;
        private IHvrInteractable _currentHovered;
        private IHvrInteractable _currentPressed;

        public float MaxRayDistance => _maxRayDistance;
        public bool HasHit { get; private set; }
        public bool IsHittingInteractable => _currentHovered != null;
        public bool IsPressingInteractable => _currentPressed != null;
        public RaycastHit LatestHit { get; private set; }
        public Ray LatestRay { get; private set; }

        /// <summary>
        /// 允许 UI 层（World Space Canvas 射线器）注入更近的 UI 面板命中距离，防止激光穿透前面板打到后方 3D 物体。
        /// </summary>
        public float ExternalUiOverrideDistance { get; set; } = -1f;
        public bool IsExternalUiHovered { get; set; }

        private void Awake()
        {
            HvrServiceRegistry.Register(this);
        }

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _inputService);
        }

        private void OnDestroy()
        {
            HvrServiceRegistry.Unregister(this);
        }

        private void Update()
        {
            if (_inputService == null && !HvrServiceRegistry.TryResolve(out _inputService))
            {
                return;
            }

            HvrPointerState pointer = _inputService.PrimaryPointer;
            if (!pointer.IsConnected)
            {
                ClearHoverAndPress(pointer);
                HasHit = false;
                return;
            }

            LatestRay = pointer.WorldRay;

            float effectiveMaxDist = _maxRayDistance;
            if (IsExternalUiHovered && ExternalUiOverrideDistance > 0f && ExternalUiOverrideDistance < effectiveMaxDist)
            {
                // UI 面板挡在更近处时，不触发 UI 后方的 3D 碰撞体
                ClearHoverAndPress(pointer);
                HasHit = false;
                return;
            }

            if (Physics.Raycast(LatestRay, out RaycastHit hit, effectiveMaxDist, _raycastLayers, QueryTriggerInteraction.Ignore))
            {
                HasHit = true;
                LatestHit = hit;

                IHvrInteractable interactable = hit.collider.GetComponentInParent<IHvrInteractable>();
                if (interactable != null && !interactable.IsInteractable)
                {
                    interactable = null;
                }

                UpdateHoveredTarget(interactable, pointer, hit);
                UpdateSelectionEvents(pointer, hit);
            }
            else
            {
                HasHit = false;
                UpdateHoveredTarget(null, pointer, default);
                if (pointer.SelectUp && _currentPressed != null)
                {
                    _currentPressed.OnPointerSelectUp(pointer);
                    _currentPressed = null;
                }
            }
        }

        private void UpdateHoveredTarget(IHvrInteractable nextTarget, HvrPointerState pointer, RaycastHit hit)
        {
            if (!ReferenceEquals(_currentHovered, nextTarget))
            {
                if (_currentHovered != null)
                {
                    _currentHovered.OnPointerHoverExit(pointer);
                }

                _currentHovered = nextTarget;

                if (_currentHovered != null)
                {
                    _currentHovered.OnPointerHoverEnter(pointer, hit);
                    _inputService.SendHapticImpulse(pointer.Role, 0.15f, 0.025f);
                }
            }
            else if (_currentHovered != null)
            {
                _currentHovered.OnPointerHoverStay(pointer, hit);
            }
        }

        private void UpdateSelectionEvents(HvrPointerState pointer, RaycastHit hit)
        {
            if (pointer.SelectDown && _currentHovered != null)
            {
                _currentPressed = _currentHovered;
                _currentPressed.OnPointerSelectDown(pointer, hit);
                _inputService.SendHapticImpulse(pointer.Role, 0.45f, 0.04f);
            }

            if (pointer.SelectUp && _currentPressed != null)
            {
                _currentPressed.OnPointerSelectUp(pointer);
                if (ReferenceEquals(_currentPressed, _currentHovered))
                {
                    _currentPressed.OnPointerClick(pointer, hit);
                }
                _currentPressed = null;
            }
        }

        private void ClearHoverAndPress(HvrPointerState pointer)
        {
            if (_currentPressed != null)
            {
                _currentPressed.OnPointerSelectUp(pointer);
                _currentPressed = null;
            }

            if (_currentHovered != null)
            {
                _currentHovered.OnPointerHoverExit(pointer);
                _currentHovered = null;
            }
        }
    }
}
