using System;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrApps.VrHome.UI
{
    /// <summary>
    /// 华为 VR Glass 统一射线平面滑块（兼容 6DoF / 3DoF / 头瞄 / 桌面鼠标拖拽），
    /// 供 VR 空间桌面内的光学畸变、头显安装倾角与光学中心实时热调。
    /// </summary>
    [RequireComponent(typeof(Image))]
    public sealed class VrHomeSpatialSlider : MonoBehaviour,
        IPointerEnterHandler,
        IPointerExitHandler,
        IPointerDownHandler,
        IPointerUpHandler,
        IPointerClickHandler
    {
        private RectTransform _hitAreaRect;
        private RectTransform _fillRect;
        private RectTransform _handleRect;
        private Image _trackImage;
        private Image _fillImage;
        private Image _handleImage;

        private IHvrInputService _inputService;

        private float _minValue;
        private float _maxValue = 1f;
        private float _normalizedValue;
        private bool _isHovered;
        private bool _isDragging;

        private readonly Color _trackNormalColor = new Color(0.16f, 0.23f, 0.34f, 0.92f);
        private readonly Color _trackHoverColor = new Color(0.24f, 0.34f, 0.48f, 0.96f);
        private readonly Color _fillColor = new Color(0.24f, 0.82f, 1.0f, 1.0f);
        private readonly Color _handleNormalColor = new Color(0.92f, 0.96f, 1.0f, 1.0f);
        private readonly Color _handleActiveColor = new Color(0.30f, 0.96f, 0.68f, 1.0f);

        public bool IsDragging => _isDragging;
        public float Value => Mathf.Lerp(_minValue, _maxValue, _normalizedValue);

        public event Action<float> OnValueChanged;
        public event Action<float> OnDragEnded;

        public static VrHomeSpatialSlider Create(
            Transform parent,
            string name,
            Vector2 anchoredPos,
            Vector2 hitSize,
            float trackHeight,
            float minValue,
            float maxValue,
            float initialValue)
        {
            var rootGo = new GameObject(name);
            rootGo.transform.SetParent(parent, false);

            var rootRt = rootGo.AddComponent<RectTransform>();
            rootRt.anchorMin = new Vector2(0.5f, 0.5f);
            rootRt.anchorMax = new Vector2(0.5f, 0.5f);
            rootRt.pivot = new Vector2(0.5f, 0.5f);
            rootRt.anchoredPosition = anchoredPos;
            rootRt.sizeDelta = hitSize;

            var hitImg = rootGo.AddComponent<Image>();
            hitImg.color = new Color(0f, 0f, 0f, 0.001f);
            hitImg.raycastTarget = true;

            var trackGo = new GameObject("Track");
            trackGo.transform.SetParent(rootGo.transform, false);
            var trackRt = trackGo.AddComponent<RectTransform>();
            trackRt.anchorMin = new Vector2(0f, 0.5f);
            trackRt.anchorMax = new Vector2(1f, 0.5f);
            trackRt.pivot = new Vector2(0.5f, 0.5f);
            trackRt.anchoredPosition = Vector2.zero;
            trackRt.sizeDelta = new Vector2(0f, trackHeight);
            var trackImg = trackGo.AddComponent<Image>();
            trackImg.raycastTarget = false;

            var fillGo = new GameObject("Fill");
            fillGo.transform.SetParent(trackGo.transform, false);
            var fillRt = fillGo.AddComponent<RectTransform>();
            fillRt.anchorMin = new Vector2(0f, 0f);
            fillRt.anchorMax = new Vector2(0f, 1f);
            fillRt.pivot = new Vector2(0f, 0.5f);
            fillRt.offsetMin = Vector2.zero;
            fillRt.offsetMax = Vector2.zero;
            var fillImg = fillGo.AddComponent<Image>();
            fillImg.raycastTarget = false;

            var handleGo = new GameObject("Handle");
            handleGo.transform.SetParent(rootGo.transform, false);
            var handleRt = handleGo.AddComponent<RectTransform>();
            handleRt.anchorMin = new Vector2(0f, 0.5f);
            handleRt.anchorMax = new Vector2(0f, 0.5f);
            handleRt.pivot = new Vector2(0.5f, 0.5f);
            float knobSize = Mathf.Max(trackHeight * 1.9f, 16f);
            handleRt.sizeDelta = new Vector2(knobSize, knobSize);
            var handleImg = handleGo.AddComponent<Image>();
            handleImg.raycastTarget = false;

            var slider = rootGo.AddComponent<VrHomeSpatialSlider>();
            slider.Initialize(rootRt, fillRt, handleRt, trackImg, fillImg, handleImg, minValue, maxValue, initialValue);
            return slider;
        }

        private void Initialize(
            RectTransform hitArea,
            RectTransform fillRect,
            RectTransform handleRect,
            Image trackImg,
            Image fillImg,
            Image handleImg,
            float minValue,
            float maxValue,
            float initialValue)
        {
            _hitAreaRect = hitArea;
            _fillRect = fillRect;
            _handleRect = handleRect;
            _trackImage = trackImg;
            _fillImage = fillImg;
            _handleImage = handleImg;

            _minValue = minValue;
            _maxValue = Mathf.Approximately(minValue, maxValue) ? minValue + 1f : maxValue;
            SetValueWithoutNotify(initialValue);
            RefreshVisuals();
        }

        public void SetValueWithoutNotify(float value)
        {
            _normalizedValue = Mathf.Clamp01(Mathf.InverseLerp(_minValue, _maxValue, value));
            UpdateGeometry();
        }

        private void Update()
        {
            if (!_isDragging)
            {
                return;
            }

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
            }
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            _isHovered = true;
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
            RefreshVisuals();

            Vector3 worldHit = eventData.pointerCurrentRaycast.worldPosition;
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

        private void EndDrag()
        {
            if (!_isDragging) return;
            _isDragging = false;
            RefreshVisuals();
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
            if (Mathf.Abs(clamped - _normalizedValue) > 0.001f)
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
            if (_trackImage != null)
            {
                _trackImage.color = (_isHovered || _isDragging) ? _trackHoverColor : _trackNormalColor;
            }
            if (_fillImage != null)
            {
                _fillImage.color = _fillColor;
            }
            if (_handleImage != null)
            {
                _handleImage.color = _isDragging ? _handleActiveColor : _handleNormalColor;
                if (_handleRect != null)
                {
                    _handleRect.localScale = Vector3.one * (_isDragging ? 1.32f : (_isHovered ? 1.16f : 1.0f));
                }
            }
        }
    }
}
