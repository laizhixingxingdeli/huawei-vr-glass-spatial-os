using UnityEngine;
using UnityEngine.Events;

namespace HvrGlass.Input
{
    /// <summary>
    /// 开箱即用的空间交互基类组件：支持悬停高亮变色、点击缩放动效、震动反馈以及 Inspector UnityEvent 绑定。
    /// 新项目中的 3D 按钮、展品、道具可直接继承或挂载此组件。
    /// </summary>
    [RequireComponent(typeof(Collider))]
    public class HvrInteractableBase : MonoBehaviour, IHvrInteractable
    {
        [SerializeField]
        private bool _isInteractable = true;

        [Header("Visual Feedback")]
        [SerializeField]
        private Renderer _targetRenderer;

        [SerializeField]
        private Color _normalColor = new Color(0.22f, 0.36f, 0.58f, 1f);

        [SerializeField]
        private Color _hoverColor = new Color(0.28f, 0.62f, 0.95f, 1f);

        [SerializeField]
        private Color _pressedColor = new Color(0.15f, 0.85f, 0.55f, 1f);

        [SerializeField]
        private bool _animateScaleOnHover = true;

        [Header("Events")]
        public UnityEvent OnHoverEntered = new UnityEvent();
        public UnityEvent OnHoverExited = new UnityEvent();
        public UnityEvent OnClicked = new UnityEvent();

        private Vector3 _initialScale;
        private Material _runtimeMaterial;
        private bool _isHovered;
        private bool _isPressed;

        public bool IsInteractable
        {
            get => _isInteractable && isActiveAndEnabled;
            set => _isInteractable = value;
        }

        protected virtual void Awake()
        {
            _initialScale = transform.localScale;
            if (_targetRenderer == null)
            {
                _targetRenderer = GetComponentInChildren<Renderer>();
            }

            if (_targetRenderer != null)
            {
                _runtimeMaterial = _targetRenderer.material;
                ApplyColor(_normalColor);
            }
        }

        public virtual void OnPointerHoverEnter(HvrPointerState pointer, RaycastHit hit)
        {
            _isHovered = true;
            UpdateVisualState();
            OnHoverEntered?.Invoke();
        }

        public virtual void OnPointerHoverStay(HvrPointerState pointer, RaycastHit hit)
        {
        }

        public virtual void OnPointerHoverExit(HvrPointerState pointer)
        {
            _isHovered = false;
            _isPressed = false;
            UpdateVisualState();
            OnHoverExited?.Invoke();
        }

        public virtual void OnPointerSelectDown(HvrPointerState pointer, RaycastHit hit)
        {
            _isPressed = true;
            UpdateVisualState();
        }

        public virtual void OnPointerSelectUp(HvrPointerState pointer)
        {
            _isPressed = false;
            UpdateVisualState();
        }

        public virtual void OnPointerClick(HvrPointerState pointer, RaycastHit hit)
        {
            OnClicked?.Invoke();
        }

        private void UpdateVisualState()
        {
            if (_isPressed)
            {
                ApplyColor(_pressedColor);
                if (_animateScaleOnHover)
                {
                    transform.localScale = _initialScale * 0.94f;
                }
            }
            else if (_isHovered)
            {
                ApplyColor(_hoverColor);
                if (_animateScaleOnHover)
                {
                    transform.localScale = _initialScale * 1.06f;
                }
            }
            else
            {
                ApplyColor(_normalColor);
                if (_animateScaleOnHover)
                {
                    transform.localScale = _initialScale;
                }
            }
        }

        private void ApplyColor(Color color)
        {
            if (_runtimeMaterial == null)
            {
                return;
            }

            if (_runtimeMaterial.HasProperty("_BaseColor"))
            {
                _runtimeMaterial.SetColor("_BaseColor", color);
            }

            if (_runtimeMaterial.HasProperty("_Color"))
            {
                _runtimeMaterial.SetColor("_Color", color);
            }
        }

        protected virtual void OnDestroy()
        {
            if (_runtimeMaterial != null)
            {
                Destroy(_runtimeMaterial);
            }
        }
    }
}
