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
        private Quaternion _baseLocalRot = Quaternion.identity;
        private bool _baseCaptured;

        private HvrButtonStyle _style = HvrButtonStyle.FilledPill;
        private Color _normalRim = HvrGlassTheme.GlassRimHighlight;
        private Color _selectedRim = HvrGlassTheme.GlassRimAccent;
        private Color _cardAccentGlow = Color.clear;
        private bool _hasCardGlow;

        private float _targetZOffset;
        private float _targetScale = 1f;
        private Quaternion _targetTiltRot = Quaternion.identity;
        private float _externalScaleBoost;
        private float _externalZBoost;
        private float _revealZOffset;
        private float _revealScaleMult = 1f;
        private bool _isHovered;
        private bool _isPressed;
        private bool _isSelected;
        private bool _isFocused;
        private bool _styleConfigured;
        private bool _poseSettled;

        private const float MaxCardTiltDeg = 3.2f;

        public bool IsSelected => _isSelected;
        public bool IsHovered => _isHovered;

        /// <summary>
        /// 当按钮背后由共享 HvrSlidingPillIndicator 承担选中态玻璃底板时开启，避免双重半透明叠色。
        /// </summary>
        public bool UseExternalSelectionPill { get; set; }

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
            _glass?.TriggerRippleAtUv(new Vector2(0.5f, 0.5f));
            OnClicked?.Invoke();
        }

        /// <summary>
        /// 供 Dock 邻近放大（#141）等外部编排注入微幅缩放与前浮，不与悬停/按压态互相覆盖。
        /// </summary>
        public void SetExternalHoverBoost(float extraScale, float extraZ)
        {
            if (Mathf.Abs(_externalScaleBoost - extraScale) > 0.0005f || Mathf.Abs(_externalZBoost - extraZ) > 0.01f)
            {
                _externalScaleBoost = extraScale;
                _externalZBoost = extraZ;
                _poseSettled = false;
            }
        }

        /// <summary>
        /// 供交错入场编排（#58）注入入场阶段 Z 轴偏移与缩放倍率，避免破坏基线 Pose。
        /// </summary>
        public void SetRevealOffset(float extraZ, float scaleMult)
        {
            if (Mathf.Abs(_revealZOffset - extraZ) > 0.01f || Mathf.Abs(_revealScaleMult - scaleMult) > 0.0005f)
            {
                _revealZOffset = extraZ;
                _revealScaleMult = scaleMult;
                _poseSettled = false;
            }
        }

        public void UpdateSpecularPointer(Vector3 worldHitPoint)
        {
            if (_glass != null)
            {
                _glass.SetHoverPointerWorldPoint(worldHitPoint, _isPressed ? 1.0f : 0.78f);
            }

            // UI Atlas #74 3D Tilt (VR optics-safe ±3.2 deg micro-tilt exclusively for GlassCard)
            if (_style == HvrButtonStyle.GlassCard && _rectTransform != null && _isHovered && !_isPressed)
            {
                Vector3 localPt = _rectTransform.InverseTransformPoint(worldHitPoint);
                Rect r = _rectTransform.rect;
                if (r.width > 1f && r.height > 1f)
                {
                    float nx = Mathf.Clamp(((localPt.x - r.xMin) / r.width) * 2f - 1f, -1f, 1f);
                    float ny = Mathf.Clamp(((localPt.y - r.yMin) / r.height) * 2f - 1f, -1f, 1f);
                    _targetTiltRot = Quaternion.Euler(ny * MaxCardTiltDeg, -nx * MaxCardTiltDeg, 0f);
                    _poseSettled = false;
                }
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
            _targetTiltRot = Quaternion.identity;
            if (_glass != null) _glass.ClearHoverPointer();
            RefreshVisual();
        }

        private void CaptureBasePose()
        {
            if (_baseCaptured || _rectTransform == null) return;
            _baseLocalPos = _rectTransform.localPosition;
            _baseLocalScale = _rectTransform.localScale;
            _baseLocalRot = _rectTransform.localRotation;
            if (_baseLocalScale.sqrMagnitude < 0.0001f) _baseLocalScale = Vector3.one;
            _baseCaptured = true;
        }

        private void Update()
        {
            if (_poseSettled || _rectTransform == null) return;
            CaptureBasePose();

            float dt = Time.unscaledDeltaTime;
            float k = 1f - Mathf.Exp(-20f * dt);
            Vector3 desiredPos = _baseLocalPos + new Vector3(0f, 0f, _targetZOffset + _externalZBoost + _revealZOffset);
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

            Vector3 desiredScale = _baseLocalScale * ((_targetScale + _externalScaleBoost) * _revealScaleMult);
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

            Quaternion desiredRot = _baseLocalRot * _targetTiltRot;
            bool rotAnimating = false;
            if (Quaternion.Angle(_rectTransform.localRotation, desiredRot) > 0.03f)
            {
                float rk = 1f - Mathf.Exp(-16f * dt);
                _rectTransform.localRotation = Quaternion.Slerp(_rectTransform.localRotation, desiredRot, rk);
                rotAnimating = true;
            }
            else if (_rectTransform.localRotation != desiredRot)
            {
                _rectTransform.localRotation = desiredRot;
            }

            if (!posAnimating && !scaleAnimating && !rotAnimating)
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
            _targetTiltRot = Quaternion.identity;
            if (_glass != null) _glass.ClearHoverPointer();
            RefreshVisual();
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            _isPressed = true;
            _targetTiltRot = Quaternion.identity;
            if (_glass != null)
            {
                Vector3 hitPos = eventData != null ? eventData.pointerCurrentRaycast.worldPosition : Vector3.zero;
                _glass.TriggerRippleAtWorldPoint(hitPos);
            }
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
                bgCol = (_isSelected && !UseExternalSelectionPill)
                    ? Color.Lerp(_selectedColor, _hoverColor, 0.35f)
                    : _hoverColor;
                rimCol = _isFocused || (_isSelected && !UseExternalSelectionPill) ? HvrGlassTheme.GlassRimAccent : HvrGlassTheme.GlassRimHover;
                _targetZOffset = _hoverPopDepth;
                _targetScale = _style == HvrButtonStyle.GlassCard ? 1.018f : 1.035f;
            }
            else if (_isSelected)
            {
                bgCol = UseExternalSelectionPill ? _normalColor : _selectedColor;
                rimCol = UseExternalSelectionPill ? _normalRim : _selectedRim;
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
