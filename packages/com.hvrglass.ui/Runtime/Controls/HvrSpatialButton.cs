using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 面向华为 VR Glass 暗色磨砂玻璃体系升级的立体空间按钮：
    /// - 支持 Borderless（常态透明无框、悬停亮玻璃胶囊）、FilledPill、GlassCard、AccentPill 四种形态；
    /// - 悬停时沿 Z 轴轻盈前浮 + 1.035x 弹性微放大 + 追光镜面高光 + 极轻空间音效；
    /// - 原生支持蓝牙遥控器 Focus Ring 焦点态。
    /// </summary>
    [RequireComponent(typeof(Image))]
    public sealed class HvrSpatialButton : MonoBehaviour,
        IPointerEnterHandler,
        IPointerExitHandler,
        IPointerDownHandler,
        IPointerUpHandler,
        IPointerClickHandler
    {
        [SerializeField]
        private Image _background;

        [SerializeField]
        private Color _normalColor = new Color(1.0f, 1.0f, 1.0f, 0.065f);

        [SerializeField]
        private Color _hoverColor = new Color(1.0f, 1.0f, 1.0f, 0.145f);

        [SerializeField]
        private Color _pressedColor = new Color(0.353f, 0.784f, 0.980f, 0.28f);

        [SerializeField]
        private Color _selectedColor = new Color(0.353f, 0.784f, 0.980f, 0.21f);

        [SerializeField]
        private float _hoverPopDepth = -10f;

        public UnityEvent OnClicked = new UnityEvent();

        private RectTransform _rectTransform;
        private HvrGlassGraphic _glass;
        private Vector3 _baseLocalPos;
        private Vector3 _baseLocalScale = Vector3.one;
        private bool _baseCaptured;

        private HvrButtonStyle _style = HvrButtonStyle.FilledPill;
        private Color _normalRim = HvrGlassTheme.GlassRimHighlight;
        private Color _selectedRim = HvrGlassTheme.GlassRimAccent;
        private Color _cardAccentGlow = Color.clear;
        private bool _hasCardGlow;

        private float _targetZOffset;
        private float _targetScale = 1f;
        private bool _isHovered;
        private bool _isPressed;
        private bool _isSelected;
        private bool _isFocused;
        private bool _styleConfigured;
        private bool _poseSettled;

        public bool IsSelected => _isSelected;
        public bool IsHovered => _isHovered;

        public void ConfigureStyle(HvrButtonStyle style, float cornerRadius, Color? cardAccentGlow = null)
        {
            _style = style;
            _styleConfigured = true;
            if (_background == null) _background = GetComponent<Image>();
            if (_glass == null) _glass = GetComponent<HvrGlassGraphic>();
            if (_glass == null && _background != null) _glass = gameObject.AddComponent<HvrGlassGraphic>();

            _hasCardGlow = cardAccentGlow.HasValue;
            _cardAccentGlow = cardAccentGlow ?? new Color(0.353f, 0.784f, 0.98f, 0.22f);

            switch (style)
            {
                case HvrButtonStyle.Borderless:
                    _normalColor = new Color(1f, 1f, 1f, 0.002f); // keep tiny alpha for raycast
                    _hoverColor = HvrGlassTheme.GlassHoverFill;
                    _pressedColor = HvrGlassTheme.GlassPressedFill;
                    _selectedColor = HvrGlassTheme.GlassSelectedFill;
                    _normalRim = Color.clear;
                    _selectedRim = HvrGlassTheme.GlassRimAccent;
                    _hoverPopDepth = -8f;
                    break;

                case HvrButtonStyle.GlassCard:
                    _normalColor = HvrGlassTheme.GlassCardBg;
                    _hoverColor = new Color(0.115f, 0.148f, 0.208f, 0.88f);
                    _pressedColor = new Color(0.14f, 0.22f, 0.32f, 0.92f);
                    _selectedColor = new Color(0.10f, 0.19f, 0.28f, 0.90f);
                    _normalRim = HvrGlassTheme.GlassRimHighlight;
                    _selectedRim = HvrGlassTheme.GlassRimAccent;
                    _hoverPopDepth = -14f;
                    break;

                case HvrButtonStyle.AccentPill:
                    _normalColor = new Color(0.353f, 0.784f, 0.980f, 0.22f);
                    _hoverColor = new Color(0.353f, 0.784f, 0.980f, 0.34f);
                    _pressedColor = new Color(0.353f, 0.784f, 0.980f, 0.45f);
                    _selectedColor = new Color(0.353f, 0.784f, 0.980f, 0.30f);
                    _normalRim = HvrGlassTheme.GlassRimAccent;
                    _selectedRim = HvrGlassTheme.GlassRimAccent;
                    _hoverPopDepth = -9f;
                    break;

                default: // FilledPill
                    _normalColor = HvrGlassTheme.GlassSubtleFill;
                    _hoverColor = HvrGlassTheme.GlassHoverFill;
                    _pressedColor = HvrGlassTheme.GlassPressedFill;
                    _selectedColor = HvrGlassTheme.GlassSelectedFill;
                    _normalRim = new Color(1f, 1f, 1f, 0.11f);
                    _selectedRim = HvrGlassTheme.GlassRimAccent;
                    _hoverPopDepth = -9f;
                    break;
            }

            if (_glass != null)
            {
                _glass.Configure(
                    _normalColor,
                    cornerRadius,
                    _normalRim,
                    1.25f,
                    _hasCardGlow ? _cardAccentGlow : (Color?)null,
                    _hasCardGlow ? 0.85f : 0f);
            }

            RefreshVisual();
        }

        public void SetSelected(bool selected)
        {
            _isSelected = selected;
            RefreshVisual();
        }

        public void SetFocused(bool focused)
        {
            if (_isFocused == focused) return;
            _isFocused = focused;
            if (focused) HvrUiAudioFeedback.PlayHover();
            RefreshVisual();
        }

        public void TriggerFocusClick()
        {
            HvrUiAudioFeedback.PlayClick();
            OnClicked?.Invoke();
        }

        public void UpdateSpecularPointer(Vector3 worldHitPoint)
        {
            if (_glass != null)
            {
                _glass.SetHoverPointerWorldPoint(worldHitPoint, _isPressed ? 1.0f : 0.78f);
            }
        }

        private void Awake()
        {
            _rectTransform = GetComponent<RectTransform>();
            if (_background == null) _background = GetComponent<Image>();
            if (_glass == null) _glass = GetComponent<HvrGlassGraphic>();

            CaptureBasePose();

            // Backwards-compatible fallback when someone adds HvrSpatialButton directly without ConfigureStyle
            if (!_styleConfigured && _glass == null && _rectTransform != null)
            {
                float r = Mathf.Clamp(_rectTransform.sizeDelta.y * 0.45f, 8f, 20f);
                ConfigureStyle(HvrButtonStyle.FilledPill, r);
            }
            else
            {
                RefreshVisual();
            }
        }

        private void OnEnable()
        {
            _isHovered = false;
            _isPressed = false;
            if (_glass != null) _glass.ClearHoverPointer();
            RefreshVisual();
        }

        private void CaptureBasePose()
        {
            if (_baseCaptured || _rectTransform == null) return;
            _baseLocalPos = _rectTransform.localPosition;
            _baseLocalScale = _rectTransform.localScale;
            if (_baseLocalScale.sqrMagnitude < 0.0001f) _baseLocalScale = Vector3.one;
            _baseCaptured = true;
        }

        private void Update()
        {
            if (_poseSettled || _rectTransform == null) return;
            CaptureBasePose();

            float k = 1f - Mathf.Exp(-20f * Time.unscaledDeltaTime);
            Vector3 desiredPos = _baseLocalPos + new Vector3(0f, 0f, _targetZOffset);
            bool posAnimating = false;
            if ((_rectTransform.localPosition - desiredPos).sqrMagnitude > 0.0001f)
            {
                _rectTransform.localPosition = Vector3.Lerp(_rectTransform.localPosition, desiredPos, k);
                posAnimating = true;
            }
            else if (_rectTransform.localPosition != desiredPos)
            {
                _rectTransform.localPosition = desiredPos;
            }

            Vector3 desiredScale = _baseLocalScale * _targetScale;
            bool scaleAnimating = false;
            if ((_rectTransform.localScale - desiredScale).sqrMagnitude > 0.000001f)
            {
                _rectTransform.localScale = Vector3.Lerp(_rectTransform.localScale, desiredScale, k);
                scaleAnimating = true;
            }
            else if (_rectTransform.localScale != desiredScale)
            {
                _rectTransform.localScale = desiredScale;
            }

            if (!posAnimating && !scaleAnimating)
            {
                _poseSettled = true;
            }
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            _isHovered = true;
            HvrUiAudioFeedback.PlayHover();
            if (_glass != null && eventData != null && eventData.pointerCurrentRaycast.worldPosition != Vector3.zero)
            {
                _glass.SetHoverPointerWorldPoint(eventData.pointerCurrentRaycast.worldPosition, 0.78f);
            }
            RefreshVisual();
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            _isHovered = false;
            _isPressed = false;
            if (_glass != null) _glass.ClearHoverPointer();
            RefreshVisual();
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            _isPressed = true;
            RefreshVisual();
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            _isPressed = false;
            RefreshVisual();
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            HvrUiAudioFeedback.PlayClick();
            OnClicked?.Invoke();
        }

        private void RefreshVisual()
        {
            _poseSettled = false;
            bool highlighted = _isHovered || _isFocused;

            Color bgCol;
            Color rimCol;

            if (_isPressed)
            {
                bgCol = _pressedColor;
                rimCol = HvrGlassTheme.GlassRimAccent;
                _targetZOffset = _hoverPopDepth * 0.25f;
                _targetScale = 0.965f;
            }
            else if (highlighted)
            {
                bgCol = _isSelected
                    ? Color.Lerp(_selectedColor, _hoverColor, 0.35f)
                    : _hoverColor;
                rimCol = _isFocused || _isSelected ? HvrGlassTheme.GlassRimAccent : HvrGlassTheme.GlassRimHover;
                _targetZOffset = _hoverPopDepth;
                _targetScale = _style == HvrButtonStyle.GlassCard ? 1.018f : 1.035f;
            }
            else if (_isSelected)
            {
                bgCol = _selectedColor;
                rimCol = _selectedRim;
                _targetZOffset = _hoverPopDepth * 0.22f;
                _targetScale = 1.0f;
            }
            else
            {
                bgCol = _normalColor;
                rimCol = _normalRim;
                _targetZOffset = 0f;
                _targetScale = 1.0f;
            }

            if (_glass != null)
            {
                _glass.SetBaseColor(bgCol);
                _glass.SetRimColor(rimCol);
            }
            else if (_background != null)
            {
                _background.color = bgCol;
            }
        }
    }
}
