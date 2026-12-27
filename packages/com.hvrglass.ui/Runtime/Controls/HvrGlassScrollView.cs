using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 支持鼠标滚轮、6DoF 摇杆与拖拽的磨砂玻璃垂直滚动容器（用于片库列表、设置长页、AI 长文本阅读）。
    /// </summary>
    [RequireComponent(typeof(Image))]
    public sealed class HvrGlassScrollView : MonoBehaviour, IScrollHandler, IBeginDragHandler, IDragHandler, IEndDragHandler
    {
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
        private bool _isDragging;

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
            _targetScrollY = Mathf.Clamp(_targetScrollY + deltaPixels, 0f, GetMaxScroll());
        }

        public void OnScroll(PointerEventData eventData)
        {
            if (eventData == null) return;
            // Positive wheel up -> scroll toward top (decrease Y)
            ScrollBy(-eventData.scrollDelta.y * 62f);
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (_viewportRect == null || eventData == null) return;
            _isDragging = true;
            _dragStartScrollY = _targetScrollY;
            Vector3 lp = _viewportRect.InverseTransformPoint(eventData.pointerCurrentRaycast.worldPosition);
            _dragStartPointerY = lp.y;
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (!_isDragging || _viewportRect == null || eventData == null) return;
            Vector3 lp = _viewportRect.InverseTransformPoint(eventData.pointerCurrentRaycast.worldPosition);
            float dy = lp.y - _dragStartPointerY;
            _targetScrollY = Mathf.Clamp(_dragStartScrollY + dy, 0f, GetMaxScroll());
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            _isDragging = false;
        }

        private void Update()
        {
            if (Mathf.Abs(_currentScrollY - _targetScrollY) > 0.05f)
            {
                _currentScrollY = Mathf.Lerp(_currentScrollY, _targetScrollY, 1f - Mathf.Exp(-16f * Time.unscaledDeltaTime));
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
