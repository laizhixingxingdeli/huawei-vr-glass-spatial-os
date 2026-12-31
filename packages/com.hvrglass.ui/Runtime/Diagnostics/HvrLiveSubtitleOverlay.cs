using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 共享空间「实时 AI 同声翻译字幕」光学甜区悬浮层（vr-home 内置浏览器/投屏 与 vr-player 3D影院 通用）：
    /// - 固定对焦距离 ~1.92m，零射线拦截，零双目重影；
    /// - 复用 HvrSweetSpotCanvasFollow 随头部转向与躺看模式平滑跟回甜区；
    /// - 实时显示中文同声译文（主行高亮）+ 外语原文（次行淡灰），静默 5.5 秒自动平滑隐去。
    /// </summary>
    public sealed class HvrLiveSubtitleOverlay : MonoBehaviour
    {
        private const float SubtitleScale = 0.00126f;
        private const float HoldDurationSeconds = 7.5f;

        private HvrVoiceAssistantService _voiceService;
        private GameObject _rigRoot;
        private HvrSweetSpotCanvasFollow _sweetSpotFollow;
        private GameObject _canvasGo;
        private HvrCanvasFader _fader;
        private Text _badgeText;
        private Text _primaryText;
        private Text _secondaryText;

        private bool _enabled;
        private bool _pinned = true;
        private float _clearTimer;
        private float _verticalOffsetMeters = -0.22f;

        public bool IsEnabled => _enabled;
        public bool IsPinned => _pinned;
        public string LastTranslatedText { get; private set; } = string.Empty;
        public string LastOriginalText { get; private set; } = string.Empty;

        public static HvrLiveSubtitleOverlay EnsureInstalled(Transform parent, HvrVoiceAssistantService voiceService)
        {
            var existing = FindObjectOfType<HvrLiveSubtitleOverlay>(true);
            if (existing != null)
            {
                existing.Bind(voiceService);
                return existing;
            }

            var go = new GameObject("HvrLiveSubtitleOverlay");
            if (parent != null) go.transform.SetParent(parent, false);
            var overlay = go.AddComponent<HvrLiveSubtitleOverlay>();
            overlay.Bind(voiceService);
            return overlay;
        }

        public void Bind(HvrVoiceAssistantService voiceService)
        {
            if (_voiceService != null)
            {
                _voiceService.OnLiveSubtitleReceived -= HandleLiveSubtitleReceived;
                _voiceService.OnLiveSubtitlesStateChanged -= HandleLiveSubtitlesStateChanged;
            }

            _voiceService = voiceService;
            if (_canvasGo == null)
            {
                BuildOverlayHierarchy();
            }

            if (_voiceService != null)
            {
                _voiceService.OnLiveSubtitleReceived += HandleLiveSubtitleReceived;
                _voiceService.OnLiveSubtitlesStateChanged += HandleLiveSubtitlesStateChanged;
                HandleLiveSubtitlesStateChanged(_voiceService.IsLiveSubtitlesEnabled);
            }
        }

        private void OnDestroy()
        {
            if (_voiceService != null)
            {
                _voiceService.OnLiveSubtitleReceived -= HandleLiveSubtitleReceived;
                _voiceService.OnLiveSubtitlesStateChanged -= HandleLiveSubtitlesStateChanged;
            }
        }

        public void SetPinned(bool pinned)
        {
            _pinned = pinned;
            if (_enabled && _pinned)
            {
                SnapToSweetSpot(includePitch: true);
                if (string.IsNullOrWhiteSpace(LastTranslatedText))
                {
                    ShowSubtitle("AI 双语字幕已常驻 · 正在聆听影片对白…", string.Empty, "LIVE", HoldDurationSeconds);
                }
                else
                {
                    _fader?.SetVisible(true);
                }
            }
        }

        public void SetEnabled(bool enabled)
        {
            _enabled = enabled;
            if (_canvasGo == null)
            {
                BuildOverlayHierarchy();
            }

            if (!enabled)
            {
                _clearTimer = 0f;
                LastTranslatedText = string.Empty;
                LastOriginalText = string.Empty;
                _fader?.SetVisible(false);
            }
            else
            {
                SnapToSweetSpot(includePitch: true);
                ShowSubtitle("AI 双语字幕已开启 · 正在聆听影片对白…", string.Empty, "LIVE", HoldDurationSeconds);
            }
        }

        public void ShowSubtitle(string translated, string original = "", string langCode = "", float holdSec = HoldDurationSeconds)
        {
            if (_canvasGo == null)
            {
                BuildOverlayHierarchy();
            }

            string mainLine = !string.IsNullOrWhiteSpace(translated) ? translated.Trim() : (original ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(mainLine))
            {
                return;
            }

            LastTranslatedText = mainLine;
            LastOriginalText = (original ?? string.Empty).Trim();

            bool showSecondary = !string.IsNullOrWhiteSpace(LastOriginalText) &&
                                 !string.Equals(LastOriginalText, mainLine, System.StringComparison.OrdinalIgnoreCase);

            if (_badgeText != null)
            {
                string tag = string.IsNullOrWhiteSpace(langCode) ? "AI 同声字幕" : $"AI 同声字幕 · {langCode.ToUpperInvariant()}";
                _badgeText.text = tag;
            }
            if (_primaryText != null)
            {
                _primaryText.text = mainLine;
            }
            if (_secondaryText != null)
            {
                _secondaryText.gameObject.SetActive(showSecondary);
                _secondaryText.text = showSecondary ? LastOriginalText : string.Empty;
            }

            _clearTimer = Mathf.Clamp(holdSec, 2.0f, 15.0f);
            if (_canvasGo != null && !_canvasGo.activeSelf)
            {
                SnapToSweetSpot(includePitch: true);
            }
            _fader?.SetVisible(true);
        }

        public void SnapToSweetSpot(bool includePitch = false)
        {
            _sweetSpotFollow?.SnapToViewImmediate(includePitch);
        }

        private void HandleLiveSubtitlesStateChanged(bool enabled)
        {
            if (_enabled != enabled)
            {
                SetEnabled(enabled);
            }
        }

        private void HandleLiveSubtitleReceived(HvrLiveSubtitleEvent ev)
        {
            if (!_enabled || ev == null)
            {
                return;
            }
            ShowSubtitle(ev.translated, ev.original, ev.lang, HoldDurationSeconds);
        }

        private void Update()
        {
            if (!_enabled) return;

            if (_clearTimer > 0f)
            {
                _clearTimer -= Time.unscaledDeltaTime;
                if (_clearTimer <= 0f)
                {
                    _clearTimer = 0f;
                    if (_pinned)
                    {
                        // 常驻模式：无新台词时保持轻量待机提示，绝不凭空消失让用户找不到字幕位置
                        if (_badgeText != null) _badgeText.text = "AI 双语字幕 · 常驻聆听中";
                        _fader?.SetVisible(true);
                    }
                    else
                    {
                        _fader?.SetVisible(false);
                    }
                }
            }
        }

        private void BuildOverlayHierarchy()
        {
            _rigRoot = new GameObject("HvrLiveSubtitleSweetSpotRig");
            _rigRoot.transform.SetParent(transform, false);
            _sweetSpotFollow = _rigRoot.AddComponent<HvrSweetSpotCanvasFollow>();
            // 1.42m 位于所有 2D/浏览器屏幕 (>=1.45m) 与 180°/360° 穹顶前方，且完全落在 CV10 光学甜区内
            _sweetSpotFollow.SetCustomDistance(1.42f);

            _canvasGo = new GameObject("LiveSubtitleCanvas");
            _canvasGo.transform.SetParent(_rigRoot.transform, false);
            _canvasGo.transform.localPosition = new Vector3(0f, _verticalOffsetMeters, 0f);
            _canvasGo.transform.localRotation = Quaternion.identity;

            Canvas canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 60;

            CanvasScaler scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;

            RectTransform canvasRt = _canvasGo.GetComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(1020f, 146f);
            canvasRt.localScale = Vector3.one * SubtitleScale;

            _fader = _canvasGo.AddComponent<HvrCanvasFader>();
            _fader.EnsureInit(canvasRt, disableWhenHidden: true);

            RectTransform card = HvrGlassTheme.CreateGlassPanel(
                canvasRt,
                "LiveSubtitleGlassCard",
                Vector2.zero,
                new Vector2(1020f, 146f),
                20f,
                new Color(0.02f, 0.03f, 0.06f, 0.74f),
                new Color(0.32f, 0.85f, 1.0f, 0.24f),
                false);

            _badgeText = HvrGlassTheme.CreateLabel(
                card,
                "LiveSubBadge",
                "AI 同声字幕",
                new Vector2(-380f, 52f),
                new Vector2(220f, 24f),
                14,
                TextAnchor.MiddleLeft,
                HvrGlassTheme.AccentSoftText,
                FontStyle.Bold);

            _primaryText = HvrGlassTheme.CreateLabel(
                card,
                "LiveSubPrimary",
                string.Empty,
                new Vector2(0f, 10f),
                new Vector2(968f, 64f),
                28,
                TextAnchor.MiddleCenter,
                new Color(0.99f, 0.99f, 1.0f, 1.0f),
                FontStyle.Bold);
            _primaryText.lineSpacing = 1.12f;
            var outline = _primaryText.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.85f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            _secondaryText = HvrGlassTheme.CreateLabel(
                card,
                "LiveSubSecondary",
                string.Empty,
                new Vector2(0f, -44f),
                new Vector2(950f, 34f),
                18,
                TextAnchor.MiddleCenter,
                new Color(0.76f, 0.84f, 0.92f, 0.92f));
            _secondaryText.gameObject.SetActive(false);

            _fader.SetVisible(false, immediate: true);
        }
    }
}
