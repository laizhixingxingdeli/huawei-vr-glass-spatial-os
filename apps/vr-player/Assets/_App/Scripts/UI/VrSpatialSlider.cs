using System;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrApps.VrPlayer.UI
{
    /// <summary>
    /// 专为华为 VR Glass 统一射线桥接器 (HvrWorldCanvasPointerBridge) 定制的空间进度条 / 参数滑块：
    /// - 直接利用 PrimaryPointer.WorldRay 与滑块 RectTransform 世界平面求交，彻底规避 uGUI 默认 Slider
    ///   在 WorldSpace 射线模式下缺少 pressEventCamera 导致无法拖拽的问题；
    /// - 兼容 6DoF 双手柄、3DoF 肘部运动学手柄、头瞄与桌面鼠标左键点选/拖拽；
    /// - 借鉴 SeekBarCtrl 的防抖状态分离模式：拖拽期间向外暴露 IsDragging，防止播放进度回拉抖动。
    /// </summary>
    [RequireComponent(typeof(Image))]
    public sealed class VrSpatialSlider : MonoBehaviour,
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

        private readonly Color _trackNormalColor = new Color(0.18f, 0.24f, 0.34f, 0.92f);
        private readonly Color _trackHoverColor = new Color(0.24f, 0.33f, 0.46f, 0.96f);
        private readonly Color _fillColor = new Color(0.24f, 0.78f, 1.0f, 1.0f);
        private readonly Color _handleNormalColor = new Color(0.92f, 0.96f, 1.0f, 1.0f);
        private readonly Color _handleActiveColor = new Color(0.32f, 0.96f, 0.72f, 1.0f);

        public bool IsHovered => _isHovered;
        public bool IsDragging => _isDragging;
        public float NormalizedValue => _normalizedValue;
        public float Value => Mathf.Lerp(_minValue, _maxValue, _normalizedValue);

        public event Action<float> OnValueChanged;
        public event Action<float> OnDragStarted;
        public event Action<float> OnDragEnded;

        public static VrSpatialSlider Create(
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

            // 透明宽大命中热区，方便 3DoF/头瞄精准命中
            var hitImg = rootGo.AddComponent<Image>();
            hitImg.color = new Color(0f, 0f, 0f, 0.001f);
            hitImg.raycastTarget = true;

            // 轨道底条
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

            // 进度填充条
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

            // 滑块圆点/方块手柄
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

            var slider = rootGo.AddComponent<VrSpatialSlider>();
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

        public void SetRange(float minValue, float maxValue)
        {
            float current = Value;
            _minValue = minValue;
            _maxValue = Mathf.Approximately(minValue, maxValue) ? minValue + 1f : maxValue;
            SetValueWithoutNotify(current);
        }

        public void SetValueWithoutNotify(float value)
        {
            float t = Mathf.InverseLerp(_minValue, _maxValue, value);
            _normalizedValue = Mathf.Clamp01(t);
            UpdateGeometry();
        }

        public void SetNormalizedWithoutNotify(float normalized01)
        {
            _normalizedValue = Mathf.Clamp01(normalized01);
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

            if (TrySampleRayOnSlider(pointer.WorldRay, out float t))
            {
                ApplyNormalizedFromInput(t);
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
            if (_hitAreaRect == null)
            {
                return;
            }

            _isDragging = true;
            RefreshVisuals();

            Vector3 worldHit = eventData.pointerCurrentRaycast.worldPosition;
            if (worldHit != Vector3.zero)
            {
                float t = WorldPointToNormalized(worldHit);
                ApplyNormalizedFromInput(t);
            }
            else if (HvrServiceRegistry.TryResolve(out _inputService) &&
                     TrySampleRayOnSlider(_inputService.PrimaryPointer.WorldRay, out float rayT))
            {
                ApplyNormalizedFromInput(rayT);
            }

            OnDragStarted?.Invoke(Value);
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (_isDragging)
            {
                EndDrag();
            }
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            // 已在 OnPointerDown / OnPointerUp 精确处理点击与拖拽，保留接口以便 Bridge 发现并反馈微震动
        }

        private void EndDrag()
        {
            if (!_isDragging)
            {
                return;
            }

            _isDragging = false;
            RefreshVisuals();
            OnDragEnded?.Invoke(Value);
        }

        private bool TrySampleRayOnSlider(Ray worldRay, out float normalized01)
        {
            normalized01 = _normalizedValue;
            if (_hitAreaRect == null)
            {
                return false;
            }

            Plane sliderPlane = new Plane(_hitAreaRect.forward, _hitAreaRect.position);
            if (!sliderPlane.Raycast(worldRay, out float enterDist) || enterDist <= 0.02f || enterDist > 15f)
            {
                return false;
            }

            Vector3 hitWorld = worldRay.GetPoint(enterDist);
            normalized01 = WorldPointToNormalized(hitWorld);
            return true;
        }

        private float WorldPointToNormalized(Vector3 worldPoint)
        {
            Vector3 localPt = _hitAreaRect.InverseTransformPoint(worldPoint);
            Rect rect = _hitAreaRect.rect;
            return Mathf.Clamp01(Mathf.InverseLerp(rect.xMin, rect.xMax, localPt.x));
        }

        private void ApplyNormalizedFromInput(float nextNormalized)
        {
            float clamped = Mathf.Clamp01(nextNormalized);
            if (Mathf.Abs(clamped - _normalizedValue) > 0.0005f)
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
                float scale = _isDragging ? 1.32f : (_isHovered ? 1.18f : 1.0f);
                if (_handleRect != null)
                {
                    _handleRect.localScale = Vector3.one * scale;
                }
            }
        }
    }
}
