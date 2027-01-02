using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.Player.UI
{
    /// <summary>
    /// 华为 VR Glass 光学甜区空间字幕叠加层（固定对焦距离 ~1.95m，零射线拦截，零双目重影）：
    /// - 复用 HvrSweetSpotCanvasFollow 随头部大幅转向平滑跟回甜区；
    /// - 仅在当前时间点有台词时显示半透明暗底与高对比度白字，平时彻底隐藏不遮挡画面。
    /// </summary>
    public sealed class VrSubtitleOverlay : MonoBehaviour
    {
        private const float SubtitleScale = 0.00142f;

        private IVrVideoBackend _backend;
        private VrSubtitleEngine _engine;

        private GameObject _rigRoot;
        private HvrSweetSpotCanvasFollow _sweetSpotFollow;
        private GameObject _canvasGo;
        private RectTransform _cardRect;
        private Image _cardBg;
        private Text _subtitleText;

        private bool _subtitlesEnabled = true;
        private int _fontSize = 28;
        private float _verticalOffsetMeters = -0.26f;
        private string _lastDisplayedText = string.Empty;
        private float _pollTimer;

        public bool SubtitlesEnabled => _subtitlesEnabled;
        public int FontSize => _fontSize;
        public float VerticalOffsetMeters => _verticalOffsetMeters;

        public void Initialize(IVrVideoBackend backend, VrSubtitleEngine engine)
        {
            _backend = backend;
            _engine = engine;
            BuildOverlayHierarchy();
        }

        public void RebindBackend(IVrVideoBackend backend)
        {
            _backend = backend;
            SetDisplayedText(string.Empty);
        }

        public void SetEnabled(bool enabled)
        {
            _subtitlesEnabled = enabled;
            if (!enabled)
            {
                SetDisplayedText(string.Empty);
            }
        }

        public void SetFontSize(int size)
        {
            _fontSize = Mathf.Clamp(size, 18, 44);
            if (_subtitleText != null)
            {
                _subtitleText.fontSize = _fontSize;
            }
        }

        public void SetVerticalOffset(float offsetMeters)
        {
            _verticalOffsetMeters = Mathf.Clamp(offsetMeters, -0.50f, 0.12f);
            if (_canvasGo != null)
            {
                _canvasGo.transform.localPosition = new Vector3(0f, _verticalOffsetMeters, 0.15f);
            }
        }

        public void SnapToSweetSpot(bool includePitch = false)
        {
            _sweetSpotFollow?.SnapToViewImmediate(includePitch);
        }

        private void Update()
        {
            if (!_subtitlesEnabled || _backend == null || _engine == null || !_engine.HasSubtitles)
            {
                if (!string.IsNullOrEmpty(_lastDisplayedText))
                {
                    SetDisplayedText(string.Empty);
                }
                return;
            }

            _pollTimer += Time.unscaledDeltaTime;
            if (_pollTimer < 0.05f) // 20Hz 足够精准同步字幕且零 GC 压力
            {
                return;
            }
            _pollTimer = 0f;

            string active = _engine.GetActiveSubtitleText(_backend.CurrentTimeSeconds);
            if (!string.Equals(active, _lastDisplayedText, System.StringComparison.Ordinal))
            {
                SetDisplayedText(active);
            }
        }

        private void SetDisplayedText(string text)
        {
            _lastDisplayedText = text ?? string.Empty;
            bool visible = !string.IsNullOrEmpty(_lastDisplayedText);

            if (_canvasGo != null && _canvasGo.activeSelf != visible)
            {
                _canvasGo.SetActive(visible);
            }

            if (visible && _subtitleText != null)
            {
                _subtitleText.text = _lastDisplayedText;
            }
        }

        private void BuildOverlayHierarchy()
        {
            _rigRoot = new GameObject("HvrSubtitleSweetSpotRig");
            _rigRoot.transform.SetParent(transform, false);
            _sweetSpotFollow = _rigRoot.AddComponent<HvrSweetSpotCanvasFollow>();

            _canvasGo = new GameObject("SubtitleCanvas");
            _canvasGo.transform.SetParent(_rigRoot.transform, false);
            _canvasGo.transform.localPosition = new Vector3(0f, _verticalOffsetMeters, 0.15f);
            _canvasGo.transform.localRotation = Quaternion.identity;

            Canvas canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;

            CanvasScaler scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;

            RectTransform canvasRt = _canvasGo.GetComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(980f, 120f);
            canvasRt.localScale = Vector3.one * SubtitleScale;

            var cardGo = new GameObject("SubtitleCard");
            cardGo.transform.SetParent(_canvasGo.transform, false);
            _cardRect = cardGo.AddComponent<RectTransform>();
            _cardRect.anchorMin = Vector2.zero;
            _cardRect.anchorMax = Vector2.one;
            _cardRect.offsetMin = Vector2.zero;
            _cardRect.offsetMax = Vector2.zero;

            _cardBg = cardGo.AddComponent<Image>();
            _cardBg.color = new Color(0.02f, 0.03f, 0.05f, 0.68f);
            _cardBg.raycastTarget = false;

            var textGo = new GameObject("SubtitleText");
            textGo.transform.SetParent(cardGo.transform, false);
            RectTransform txtRt = textGo.AddComponent<RectTransform>();
            txtRt.anchorMin = Vector2.zero;
            txtRt.anchorMax = Vector2.one;
            txtRt.offsetMin = new Vector2(20f, 8f);
            txtRt.offsetMax = new Vector2(-20f, -8f);

            _subtitleText = textGo.AddComponent<Text>();
            _subtitleText.font = HvrFontUtils.GetBuiltinDefaultFont();
            _subtitleText.fontSize = _fontSize;
            _subtitleText.alignment = TextAnchor.MiddleCenter;
            _subtitleText.color = new Color(0.98f, 0.99f, 1.0f, 1.0f);
            _subtitleText.lineSpacing = 1.15f;
            _subtitleText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _subtitleText.verticalOverflow = VerticalWrapMode.Overflow;
            _subtitleText.raycastTarget = false;

            var outline = textGo.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.85f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            _canvasGo.SetActive(false);
        }
    }
}
