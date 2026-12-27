using System;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 共享暗色磨砂玻璃全圆角滑块（取代旧版重复的 VrHomeSpatialSlider / VrSpatialSlider）：
    /// - 全圆角磨砂轨道 + 柔和冰蓝 #5AC8FA 填充 + 真圆形纯白发光圆柄；
    /// - 兼容空间鼠标、6DoF/3DoF 手柄射线拖拽、滚轮微调以及蓝牙遥控器左右键步进；
    /// - 暴露 OnDragStateChanged(bool) 驱动「拖动滑块幽灵透视模式（15% Alpha）」。
    /// </summary>
    [RequireComponent(typeof(Image))]
    public sealed class HvrGlassSlider : MonoBehaviour,
        IPointerEnterHandler,
        IPointerExitHandler,
        IPointerDownHandler,
        IPointerUpHandler,
        IPointerClickHandler,
        IScrollHandler
    {
        private RectTransform _hitAreaRect;
        private RectTransform _fillRect;
        private RectTransform _handleRect;
        private HvrGlassGraphic _trackGlass;
        private HvrGlassGraphic _fillGlass;
        private HvrGlassGraphic _handleGlass;

        private IHvrInputService _inputService;

        private float _minValue;
        private float _maxValue = 1f;
        private float _normalizedValue;
        private float _wheelStep = 0.04f;
        private bool _isHovered;
        private bool _isDragging;

        private static readonly Color TrackNormalColor = new Color(1f, 1f, 1f, 0.13f);
        private static readonly Color TrackHoverColor = new Color(1f, 1f, 1f, 0.20f);
        private static readonly Color FillNormalColor = HvrGlassTheme.AccentPrimary;
        private static readonly Color HandleNormalColor = new Color(0.96f, 0.98f, 1.0f, 1.0f);
        private static readonly Color HandleDragColor = new Color(1.0f, 1.0f, 1.0f, 1.0f);

        public bool IsDragging => _isDragging;
        public float NormalizedValue => _normalizedValue;
        public float Value => Mathf.Lerp(_minValue, _maxValue, _normalizedValue);

        public event Action<float> OnValueChanged;
        public event Action<float> OnDragStarted;
        public event Action<float> OnDragEnded;
        public event Action<bool> OnDragStateChanged;

        public static HvrGlassSlider Create(
            Transform parent,
            string name,
            Vector2 anchoredPos,
            Vector2 hitSize,
            float trackHeight,
            float minValue,
            float maxValue,
            float initialValue,
            float wheelStepNormalized = 0.04f)
        {
            var rootGo = new GameObject(name);
            rootGo.transform.SetParent(parent, false);

            var rootRt = rootGo.AddComponent<RectTransform>();
            rootRt.anchorMin = new Vector2(0.5f, 0.5f);
            rootRt.anchorMax = new Vector2(0.5f, 0.5f);
            rootRt.anchoredPosition = anchoredPos;
            rootRt.sizeDelta = hitSize;

            var hitImg = rootGo.AddComponent<Image>();
            hitImg.color = new Color(0f, 0f, 0f, 0.001f);
            hitImg.raycastTarget = true;

            // Rounded pill track
            var trackGo = new GameObject("Track");
            trackGo.transform.SetParent(rootGo.transform, false);
            var trackRt = trackGo.AddComponent<RectTransform>();
            trackRt.anchorMin = new Vector2(0f, 0.5f);
            trackRt.anchorMax = new Vector2(1f, 0.5f);
            trackRt.anchoredPosition = Vector2.zero;
            trackRt.sizeDelta = new Vector2(0f, trackHeight);
            trackGo.AddComponent<Image>().raycastTarget = false;
            var trackGlass = trackGo.AddComponent<HvrGlassGraphic>();
            trackGlass.Configure(TrackNormalColor, trackHeight * 0.5f, new Color(1f, 1f, 1f, 0.08f), 0.8f);

            // Ice-blue rounded fill
            var fillGo = new GameObject("Fill");
            fillGo.transform.SetParent(trackGo.transform, false);
            var fillRt = fillGo.AddComponent<RectTransform>();
            fillRt.anchorMin = new Vector2(0f, 0f);
            fillRt.anchorMax = new Vector2(0f, 1f);
            fillRt.pivot = new Vector2(0f, 0.5f);
            fillRt.offsetMin = Vector2.zero;
            fillRt.offsetMax = Vector2.zero;
            fillGo.AddComponent<Image>().raycastTarget = false;
            var fillGlass = fillGo.AddComponent<HvrGlassGraphic>();
            fillGlass.Configure(FillNormalColor, trackHeight * 0.5f, Color.clear, 0f);

            // True circular handle knob
            var handleGo = new GameObject("Handle");
            handleGo.transform.SetParent(rootGo.transform, false);
            var handleRt = handleGo.AddComponent<RectTransform>();
            handleRt.anchorMin = new Vector2(0f, 0.5f);
            handleRt.anchorMax = new Vector2(0f, 0.5f);
            handleRt.pivot = new Vector2(0.5f, 0.5f);
            float knobSize = Mathf.Max(trackHeight * 2.1f, 20f);
            handleRt.sizeDelta = new Vector2(knobSize, knobSize);
            handleGo.AddComponent<Image>().raycastTarget = false;
            var handleGlass = handleGo.AddComponent<HvrGlassGraphic>();
            handleGlass.Configure(HandleNormalColor, knobSize * 0.5f, HvrGlassTheme.GlassRimAccent, 1.5f);

            var slider = rootGo.AddComponent<HvrGlassSlider>();
            slider.Initialize(rootRt, fillRt, handleRt, trackGlass, fillGlass, handleGlass, minValue, maxValue, initialValue, wheelStepNormalized);
            return slider;
        }

        private void Initialize(
            RectTransform hitArea,
            RectTransform fillRect,
            RectTransform handleRect,
            HvrGlassGraphic trackGlass,
            HvrGlassGraphic fillGlass,
            HvrGlassGraphic handleGlass,
            float minValue,
            float maxValue,
            float initialValue,
            float wheelStepNormalized)
        {
            _hitAreaRect = hitArea;
            _fillRect = fillRect;
            _handleRect = handleRect;
            _trackGlass = trackGlass;
            _fillGlass = fillGlass;
            _handleGlass = handleGlass;

            _minValue = minValue;
            _maxValue = Mathf.Approximately(minValue, maxValue) ? minValue + 1f : maxValue;
            _wheelStep = Mathf.Clamp(wheelStepNormalized, 0.01f, 0.25f);
            SetValueWithoutNotify(initialValue);
            RefreshVisuals();
        }

        public void SetValueWithoutNotify(float value)
        {
            _normalizedValue = Mathf.Clamp01(Mathf.InverseLerp(_minValue, _maxValue, value));
            UpdateGeometry();
        }

        public void SetNormalizedWithoutNotify(float normalized01)
        {
            _normalizedValue = Mathf.Clamp01(normalized01);
            UpdateGeometry();
        }

        public void StepNormalized(float delta01)
        {
            ApplyNormalized(_normalizedValue + delta01);
            OnDragEnded?.Invoke(Value);
        }

        private void Update()
        {
            if (!_isDragging) return;

            if (_inputService == null && !HvrServiceRegistry.TryResolve(out _inputService))
            {
                EndDrag();
                return;
            }

            HvrPointerState pointer = _inputService.PrimaryPointer;
            if (!pointer.IsConnected || !pointer.SelectHeld)
            {
                EndDrag();
                return;
            }

            if (TrySampleRay(pointer.WorldRay, out float t))
            {
                ApplyNormalized(t);
            }
        }

        private void OnDisable()
        {
            if (_isDragging)
            {
                _isDragging = false;
                _isHovered = false;
                RefreshVisuals();
                OnDragStateChanged?.Invoke(false);
            }
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            _isHovered = true;
            HvrUiAudioFeedback.PlayHover();
            RefreshVisuals();
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            _isHovered = false;
            RefreshVisuals();
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (_hitAreaRect == null) return;
            _isDragging = true;
            HvrUiAudioFeedback.PlayClick();
            RefreshVisuals();
            OnDragStarted?.Invoke(Value);
            OnDragStateChanged?.Invoke(true);

            Vector3 worldHit = eventData != null ? eventData.pointerCurrentRaycast.worldPosition : Vector3.zero;
            if (worldHit != Vector3.zero)
            {
                ApplyNormalized(WorldPointToNormalized(worldHit));
            }
            else if (HvrServiceRegistry.TryResolve(out _inputService) &&
                     TrySampleRay(_inputService.PrimaryPointer.WorldRay, out float rayT))
            {
                ApplyNormalized(rayT);
            }
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (_isDragging) EndDrag();
        }

        public void OnPointerClick(PointerEventData eventData) { }

        public void OnScroll(PointerEventData eventData)
        {
            if (eventData == null || Mathf.Abs(eventData.scrollDelta.y) < 0.01f) return;
            float sign = Mathf.Sign(eventData.scrollDelta.y);
            StepNormalized(sign * _wheelStep);
        }

        private void EndDrag()
        {
            if (!_isDragging) return;
            _isDragging = false;
            RefreshVisuals();
            OnDragStateChanged?.Invoke(false);
            OnDragEnded?.Invoke(Value);
        }

        private bool TrySampleRay(Ray worldRay, out float normalized01)
        {
            normalized01 = _normalizedValue;
            if (_hitAreaRect == null) return false;
            Plane plane = new Plane(_hitAreaRect.forward, _hitAreaRect.position);
            if (!plane.Raycast(worldRay, out float enterDist) || enterDist <= 0.02f || enterDist > 15f)
            {
                return false;
            }
            normalized01 = WorldPointToNormalized(worldRay.GetPoint(enterDist));
            return true;
        }

        private float WorldPointToNormalized(Vector3 worldPoint)
        {
            Vector3 localPt = _hitAreaRect.InverseTransformPoint(worldPoint);
            Rect rect = _hitAreaRect.rect;
            return Mathf.Clamp01(Mathf.InverseLerp(rect.xMin, rect.xMax, localPt.x));
        }

        private void ApplyNormalized(float nextNormalized)
        {
            float clamped = Mathf.Clamp01(nextNormalized);
            if (Mathf.Abs(clamped - _normalizedValue) > 0.0008f)
            {
                _normalizedValue = clamped;
                UpdateGeometry();
                OnValueChanged?.Invoke(Value);
            }
        }

        private void UpdateGeometry()
        {
            if (_fillRect != null)
            {
                _fillRect.anchorMax = new Vector2(_normalizedValue, 1f);
            }
            if (_handleRect != null)
            {
                _handleRect.anchorMin = new Vector2(_normalizedValue, 0.5f);
                _handleRect.anchorMax = new Vector2(_normalizedValue, 0.5f);
                _handleRect.anchoredPosition = Vector2.zero;
            }
        }

        private void RefreshVisuals()
        {
            if (_trackGlass != null)
            {
                _trackGlass.SetBaseColor((_isHovered || _isDragging) ? TrackHoverColor : TrackNormalColor);
            }
            if (_fillGlass != null)
            {
                _fillGlass.SetBaseColor(FillNormalColor);
            }
            if (_handleGlass != null)
            {
                _handleGlass.SetBaseColor(_isDragging ? HandleDragColor : HandleNormalColor);
                _handleGlass.SetRimColor(_isDragging ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.GlassRimAccent);
            }
            if (_handleRect != null)
            {
                _handleRect.localScale = Vector3.one * (_isDragging ? 1.28f : (_isHovered ? 1.15f : 1.0f));
            }
        }
    }
}
