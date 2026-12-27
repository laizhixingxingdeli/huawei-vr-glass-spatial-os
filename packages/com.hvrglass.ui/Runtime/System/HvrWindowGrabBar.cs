using System;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// Apple visionOS 风格「底部细长窗口抓手（Window Bar）」：
    /// - 常态为极低存在感的柔和半透白条，悬停时轻盈加宽变亮；
    /// - 左键/扳机按住直接拖移巨幕空间方向（水平偏航 + 仰角直达天花板），滚轮实时推远/拉近屏幕距离；
    /// - 两侧仅伴随两颗轻圆钮（重居中 / 影院熄灯），彻底替代杂乱的推远/拉近/尺寸按钮栏。
    /// </summary>
    public sealed class HvrWindowGrabBar : MonoBehaviour,
        IPointerEnterHandler,
        IPointerExitHandler,
        IBeginDragHandler,
        IDragHandler,
        IEndDragHandler,
        IScrollHandler
    {
        private RectTransform _barVisualRect;
        private HvrGlassGraphic _barGlass;
        private IHvrInputService _inputService;

        private bool _isHovered;
        private bool _isDragging;
        private Vector3 _dragPrevRayDir;
        private HvrGlassTheme.GlassButtonRefs _btnLights;

        public bool IsDragging => _isDragging;

        /// <summary>拖拽窗口抓手时发出：当前视线/射线方向的平滑目标前向向量</summary>
        public event Action<Vector3> OnWindowDraggedDirection;

        /// <summary>滚轮推拉屏幕距离增量（正值推远 / 负值拉近）</summary>
        public event Action<float> OnWindowDistanceScrolled;

        public event Action OnRecenterClicked;
        public event Action OnLightsToggleClicked;

        public static HvrWindowGrabBar Create(
            Transform parent,
            Vector3 localPos,
            Vector3 localEuler,
            float worldScale = 0.00128f)
        {
            var canvasGo = new GameObject("HvrWindowGrabBarCanvas");
            canvasGo.transform.SetParent(parent, false);
            canvasGo.transform.localPosition = localPos;
            canvasGo.transform.localRotation = Quaternion.Euler(localEuler);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 29;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;

            canvasGo.AddComponent<GraphicRaycaster>();
            canvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = canvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(400f, 52f);
            rt.localScale = Vector3.one * worldScale;

            var fader = canvasGo.AddComponent<HvrCanvasFader>();
            fader.EnsureInit(rt, disableWhenHidden: true);

            // Generous invisible grab hit zone around the thin bar
            var grabGo = new GameObject("GrabBarHitZone");
            grabGo.transform.SetParent(rt, false);
            var grabRt = grabGo.AddComponent<RectTransform>();
            grabRt.anchorMin = new Vector2(0.5f, 0.5f);
            grabRt.anchorMax = new Vector2(0.5f, 0.5f);
            grabRt.anchoredPosition = Vector2.zero;
            grabRt.sizeDelta = new Vector2(246f, 44f);
            var grabImg = grabGo.AddComponent<Image>();
            grabImg.color = new Color(0f, 0f, 0f, 0.002f);
            grabImg.raycastTarget = true;

            // The sleek translucent pill bar visual
            var visGo = new GameObject("BarPillVisual");
            visGo.transform.SetParent(grabRt, false);
            var visRt = visGo.AddComponent<RectTransform>();
            visRt.anchorMin = new Vector2(0.5f, 0.5f);
            visRt.anchorMax = new Vector2(0.5f, 0.5f);
            visRt.anchoredPosition = Vector2.zero;
            visRt.sizeDelta = new Vector2(196f, 9f);
            visGo.AddComponent<Image>().raycastTarget = false;
            var barGlass = visGo.AddComponent<HvrGlassGraphic>();
            barGlass.Configure(new Color(1f, 1f, 1f, 0.36f), 4.5f, new Color(1f, 1f, 1f, 0.25f), 0.8f);

            var bar = grabGo.AddComponent<HvrWindowGrabBar>();
            bar._barVisualRect = visRt;
            bar._barGlass = barGlass;

            // Flanking left Recenter circular icon pill
            HvrGlassTheme.CreateButton(
                rt,
                "BtnBarRecenter",
                string.Empty,
                HvrIconKind.Recenter,
                new Vector2(-156f, 0f),
                new Vector2(40f, 40f),
                16,
                () => bar.OnRecenterClicked?.Invoke(),
                HvrButtonStyle.FilledPill);

            // Flanking right Lights-Out circular icon pill
            bar._btnLights = HvrGlassTheme.CreateButton(
                rt,
                "BtnBarLightsOut",
                string.Empty,
                HvrIconKind.Moon,
                new Vector2(156f, 0f),
                new Vector2(40f, 40f),
                16,
                () => bar.OnLightsToggleClicked?.Invoke(),
                HvrButtonStyle.FilledPill);

            return bar;
        }

        public HvrCanvasFader GetFader()
        {
            var canvas = GetComponentInParent<Canvas>();
            return canvas != null ? canvas.GetComponent<HvrCanvasFader>() : null;
        }

        public void SetLightsOutActive(bool lightsOut)
        {
            _btnLights?.SetSelected(lightsOut);
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            _isHovered = true;
            HvrUiAudioFeedback.PlayHover();
            RefreshVisual();
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            _isHovered = false;
            RefreshVisual();
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            _isDragging = true;
            if (_inputService != null)
            {
                _dragPrevRayDir = _inputService.PrimaryPointer.WorldRay.direction.normalized;
            }
            HvrUiAudioFeedback.PlayClick();
            RefreshVisual();
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (!_isDragging) return;
            if (_inputService == null && !HvrServiceRegistry.TryResolve(out _inputService)) return;
            HvrPointerState ptr = _inputService.PrimaryPointer;
            if (!ptr.IsConnected) return;

            Vector3 dir = ptr.WorldRay.direction.normalized;
            if ((dir - _dragPrevRayDir).sqrMagnitude > 0.000004f)
            {
                _dragPrevRayDir = dir;
                // Offset slightly upward because the grab bar sits below the screen center
                Vector3 screenAim = (dir + Vector3.up * 0.24f).normalized;
                OnWindowDraggedDirection?.Invoke(screenAim);
            }
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            _isDragging = false;
            RefreshVisual();
        }

        public void OnScroll(PointerEventData eventData)
        {
            if (eventData == null || Mathf.Abs(eventData.scrollDelta.y) < 0.01f) return;
            OnWindowDistanceScrolled?.Invoke(-eventData.scrollDelta.y * 0.18f);
        }

        private void Update()
        {
            if (_barVisualRect == null) return;
            float targetW = _isDragging ? 228f : (_isHovered ? 214f : 192f);
            float targetH = _isDragging ? 11f : (_isHovered ? 10f : 8.5f);
            float k = 1f - Mathf.Exp(-16f * Time.unscaledDeltaTime);
            _barVisualRect.sizeDelta = Vector2.Lerp(_barVisualRect.sizeDelta, new Vector2(targetW, targetH), k);
        }

        private void RefreshVisual()
        {
            if (_barGlass == null) return;
            if (_isDragging)
            {
                _barGlass.SetBaseColor(HvrGlassTheme.AccentPrimary);
                _barGlass.SetRimColor(Color.white);
            }
            else if (_isHovered)
            {
                _barGlass.SetBaseColor(new Color(1f, 1f, 1f, 0.78f));
                _barGlass.SetRimColor(HvrGlassTheme.GlassRimHover);
            }
            else
            {
                _barGlass.SetBaseColor(new Color(1f, 1f, 1f, 0.36f));
                _barGlass.SetRimColor(new Color(1f, 1f, 1f, 0.20f));
            }
        }
    }
}
