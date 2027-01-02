using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 支持鼠标滚轮、6DoF 摇杆与惯性拖拽（UI Atlas #273 Kinetic Scrolling）的磨砂玻璃垂直滚动容器：
    /// 松手按指数阻尼滑行、边界柔和橡皮筋回弹、再次按下即刹停（用于片库列表、设置长页、AI 长文本阅读）。
    /// </summary>
    [RequireComponent(typeof(Image))]
    public sealed class HvrGlassScrollView : MonoBehaviour,
        IScrollHandler,
        IPointerDownHandler,
        IBeginDragHandler,
        IDragHandler,
        IEndDragHandler
    {
        private const float MomentumDamping = 6.6f;
        private const float MaxOverscrollPx = 44f;

        private RectTransform _viewportRect;
        private RectTransform _contentRect;
        private RectTransform _contentOriginRect;
        private RectTransform _scrollbarThumb;
        private Image _scrollbarTrackImg;

        private float _contentHeight;
        private float _targetScrollY;
        private float _currentScrollY;
        private float _dragStartPointerY;
        private float _dragStartScrollY;
        private float _lastDragPointerY;
        private float _dragVelocityY;
        private bool _isDragging;
        private bool _isCoasting;

        /// <summary>
        /// 位于滚动容器正顶端的零高度锚点节点（Y=0 即视口最顶边，向下为负 Y）：
        /// 无论子控件采用 (0.5, 0.5) 居中锚点还是 (0.5, 1.0) 顶边锚点，都不会因内容增高而整体下沉产生顶部大块空白。
        /// </summary>
        public RectTransform Content => _contentOriginRect != null ? _contentOriginRect : _contentRect;
        public float ScrollPositionY => _currentScrollY;

        public static HvrGlassScrollView Create(Transform parent, string name, Vector2 anchoredPos, Vector2 size)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            var bg = go.AddComponent<Image>();
            bg.color = new Color(0f, 0f, 0f, 0.001f);
            bg.raycastTarget = true;

            go.AddComponent<RectMask2D>();

            var contentGo = new GameObject("Content");
            contentGo.transform.SetParent(rt, false);
            var contentRt = contentGo.AddComponent<RectTransform>();
            contentRt.anchorMin = new Vector2(0.5f, 1f);
            contentRt.anchorMax = new Vector2(0.5f, 1f);
            contentRt.pivot = new Vector2(0.5f, 1f);
            contentRt.anchoredPosition = Vector2.zero;
            contentRt.sizeDelta = new Vector2(size.x - 14f, size.y);

            var originGo = new GameObject("TopOrigin");
            originGo.transform.SetParent(contentRt, false);
            var originRt = originGo.AddComponent<RectTransform>();
            originRt.anchorMin = new Vector2(0.5f, 1f);
            originRt.anchorMax = new Vector2(0.5f, 1f);
            originRt.pivot = new Vector2(0.5f, 1f);
            originRt.anchoredPosition = Vector2.zero;
            originRt.sizeDelta = new Vector2(size.x - 14f, 0f);

            // Subtle vertical scrollbar track & pill thumb on right edge
            var trackGo = new GameObject("ScrollbarTrack");
            trackGo.transform.SetParent(rt, false);
            var trackRt = trackGo.AddComponent<RectTransform>();
            trackRt.anchorMin = new Vector2(1f, 0f);
            trackRt.anchorMax = new Vector2(1f, 1f);
            trackRt.pivot = new Vector2(1f, 0.5f);
            trackRt.anchoredPosition = new Vector2(-3f, 0f);
            trackRt.sizeDelta = new Vector2(5f, -12f);
            var trackImg = trackGo.AddComponent<Image>();
            trackImg.color = new Color(1f, 1f, 1f, 0.08f);
            trackImg.raycastTarget = false;

            var thumbGo = new GameObject("ScrollbarThumb");
            thumbGo.transform.SetParent(trackRt, false);
            var thumbRt = thumbGo.AddComponent<RectTransform>();
            thumbRt.anchorMin = new Vector2(0.5f, 1f);
            thumbRt.anchorMax = new Vector2(0.5f, 1f);
            thumbRt.pivot = new Vector2(0.5f, 1f);
            thumbRt.anchoredPosition = Vector2.zero;
            thumbRt.sizeDelta = new Vector2(5f, 48f);
            thumbGo.AddComponent<Image>().raycastTarget = false;
            var thumbGlass = thumbGo.AddComponent<HvrGlassGraphic>();
            thumbGlass.Configure(new Color(0.75f, 0.86f, 0.98f, 0.42f), 2.5f, Color.clear, 0f);

            var sv = go.AddComponent<HvrGlassScrollView>();
            sv._viewportRect = rt;
            sv._contentRect = contentRt;
            sv._contentOriginRect = originRt;
            sv._scrollbarThumb = thumbRt;
            sv._scrollbarTrackImg = trackImg;
            sv.SetContentHeight(size.y);
            return sv;
        }

        public void SetContentHeight(float totalHeight, bool resetScroll = false)
        {
            _contentHeight = Mathf.Max(totalHeight, _viewportRect != null ? _viewportRect.rect.height : 100f);
            if (_contentRect != null)
            {
                _contentRect.sizeDelta = new Vector2(_contentRect.sizeDelta.x, _contentHeight);
            }
            if (resetScroll)
            {
                _targetScrollY = 0f;
                _currentScrollY = 0f;
            }
            else
            {
                _targetScrollY = Mathf.Clamp(_targetScrollY, 0f, GetMaxScroll());
            }
            ApplyScrollGeometry();
        }

        public void ScrollBy(float deltaPixels)
        {
            _isCoasting = false;
            _dragVelocityY = 0f;
            _targetScrollY = Mathf.Clamp(_targetScrollY + deltaPixels, 0f, GetMaxScroll());
        }

        public void OnScroll(PointerEventData eventData)
        {
            if (eventData == null) return;
            // Positive wheel up -> scroll toward top (decrease Y)
            ScrollBy(-eventData.scrollDelta.y * 62f);
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            // Tap immediately brakes momentum coast (UI Atlas #273 Kinetic Scrolling spec)
            if (_isCoasting)
            {
                _isCoasting = false;
                _dragVelocityY = 0f;
                _targetScrollY = Mathf.Clamp(_currentScrollY, 0f, GetMaxScroll());
            }
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (_viewportRect == null || eventData == null) return;
            _isDragging = true;
            _isCoasting = false;
            _dragVelocityY = 0f;
            _dragStartScrollY = _currentScrollY;
            Vector3 lp = _viewportRect.InverseTransformPoint(eventData.pointerCurrentRaycast.worldPosition);
            _dragStartPointerY = lp.y;
            _lastDragPointerY = lp.y;
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (!_isDragging || _viewportRect == null || eventData == null) return;
            Vector3 lp = _viewportRect.InverseTransformPoint(eventData.pointerCurrentRaycast.worldPosition);
            float dy = lp.y - _dragStartPointerY;
            float frameDy = lp.y - _lastDragPointerY;
            _lastDragPointerY = lp.y;

            float dt = Mathf.Max(Time.unscaledDeltaTime, 0.004f);
            float instVel = Mathf.Clamp(frameDy / dt, -2400f, 2400f);
            _dragVelocityY = Mathf.Lerp(_dragVelocityY, instVel, 0.45f);

            float raw = _dragStartScrollY + dy;
            float maxScroll = GetMaxScroll();
            if (raw < 0f)
            {
                raw = -MaxOverscrollPx * (1f - Mathf.Exp(raw / (MaxOverscrollPx * 2.2f)));
            }
            else if (raw > maxScroll)
            {
                float over = raw - maxScroll;
                raw = maxScroll + MaxOverscrollPx * (1f - Mathf.Exp(-over / (MaxOverscrollPx * 2.2f)));
            }

            _targetScrollY = raw;
            _currentScrollY = raw;
            ApplyScrollGeometry();
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            _isDragging = false;
            float maxScroll = GetMaxScroll();
            if (_currentScrollY < 0f || _currentScrollY > maxScroll)
            {
                _dragVelocityY = 0f;
                _isCoasting = false;
                _targetScrollY = Mathf.Clamp(_currentScrollY, 0f, maxScroll);
            }
            else if (Mathf.Abs(_dragVelocityY) > 36f)
            {
                _isCoasting = true;
            }
            else
            {
                _dragVelocityY = 0f;
                _targetScrollY = Mathf.Clamp(_currentScrollY, 0f, maxScroll);
            }
        }

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;
            float maxScroll = GetMaxScroll();

            if (_isCoasting && !_isDragging)
            {
                _currentScrollY += _dragVelocityY * dt;
                _dragVelocityY *= Mathf.Exp(-MomentumDamping * dt);

                if (_currentScrollY < 0f || _currentScrollY > maxScroll)
                {
                    _currentScrollY = Mathf.Clamp(_currentScrollY, -MaxOverscrollPx * 0.45f, maxScroll + MaxOverscrollPx * 0.45f);
                    _dragVelocityY *= 0.35f;
                    if (Mathf.Abs(_dragVelocityY) < 40f)
                    {
                        _isCoasting = false;
                        _dragVelocityY = 0f;
                        _targetScrollY = Mathf.Clamp(_currentScrollY, 0f, maxScroll);
                    }
                }
                else if (Mathf.Abs(_dragVelocityY) < 12f)
                {
                    _isCoasting = false;
                    _dragVelocityY = 0f;
                    _targetScrollY = Mathf.Clamp(_currentScrollY, 0f, maxScroll);
                }

                ApplyScrollGeometry();
                return;
            }

            if (!_isDragging && Mathf.Abs(_currentScrollY - _targetScrollY) > 0.05f)
            {
                _currentScrollY = Mathf.Lerp(_currentScrollY, _targetScrollY, 1f - Mathf.Exp(-16f * dt));
                if (Mathf.Abs(_currentScrollY - _targetScrollY) <= 0.05f)
                {
                    _currentScrollY = _targetScrollY;
                }
                ApplyScrollGeometry();
            }
        }

        private float GetMaxScroll()
        {
            float vpH = _viewportRect != null ? _viewportRect.rect.height : 100f;
            return Mathf.Max(0f, _contentHeight - vpH);
        }

        private void ApplyScrollGeometry()
        {
            if (_contentRect != null)
            {
                _contentRect.anchoredPosition = new Vector2(0f, _currentScrollY);
            }

            float maxScroll = GetMaxScroll();
            bool needBar = maxScroll > 4f;
            if (_scrollbarTrackImg != null) _scrollbarTrackImg.gameObject.SetActive(needBar);
            if (!needBar || _scrollbarThumb == null || _viewportRect == null) return;

            float vpH = Mathf.Max(40f, _viewportRect.rect.height - 12f);
            float ratio = Mathf.Clamp(_viewportRect.rect.height / Mathf.Max(1f, _contentHeight), 0.14f, 1f);
            float thumbH = Mathf.Max(28f, vpH * ratio);
            float travel = Mathf.Max(0f, vpH - thumbH);
            float t = maxScroll > 0.01f ? (_currentScrollY / maxScroll) : 0f;

            _scrollbarThumb.sizeDelta = new Vector2(5f, thumbH);
            _scrollbarThumb.anchoredPosition = new Vector2(0f, -t * travel);
        }
    }
}
