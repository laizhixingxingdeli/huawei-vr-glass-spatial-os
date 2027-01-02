using System;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// HVR Spatial OS 伴随式双轨语音与多模态 AI 空间 HUD（vr-home 与 vr-player 共享）：
    /// - 轨道 A（沉浸静默控机态）：极纤细暗色磨砂数值微胶囊（图标 + 数值 + 迷你进度条 + clickable [↩ 撤销]），2.8s 淡出，零观影打断；
    /// - 轨道 B（AI 问答 / 画面翻译 / 透视识物态）：**世界锚定（不再追着头晃！）** 暗玻璃阅读卡 + 滚轮滚动长文 +
    ///   顶部 7.5s 呼吸追问倒计时微光条 + 底部极简 3 按钮（[追问] [静音] [关闭] + 可选 [撤销]）；
    /// - 聆听/识别态：流光声纹微胶囊 + 干净实时字幕回显，彻底去除一切工程师调试日志与计时器。
    /// </summary>
    public sealed class HvrVoiceFloatingHud : MonoBehaviour
    {
        private enum HudVisualMode
        {
            Hidden = 0,
            ListeningPill = 1,
            SilentControlPill = 2,
            AiReadingCard = 3
        }

        private HvrVoiceAssistantService _voiceService;
        private IHvrInputService _inputService;

        private GameObject _canvasGo;
        private RectTransform _canvasRt;
        private HvrCanvasFader _fader;

        // Mode 1: Listening / Thinking Slim Wave Pill
        private GameObject _listenPillGo;
        private HvrGlassGraphic _listenPillGlass;
        private readonly RectTransform[] _waveBars = new RectTransform[5];
        private readonly Image[] _waveBarImgs = new Image[5];
        private Text _listenLabel;

        // Mode 2: Immersive Silent Fast Control Capsule
        private GameObject _silentPillGo;
        private Image _silentIcon;
        private Text _silentText;
        private GameObject _silentBarRoot;
        private RectTransform _silentBarFill;
        private HvrGlassTheme.GlassButtonRefs _btnSilentUndo;
        private Action _pendingUndoAction;

        // Mode 3: World-Anchored AI Reading Card
        private GameObject _aiCardGo;
        private HvrGlassGraphic _aiCardGlass;
        private Text _aiBadgeText;
        private RectTransform _aiFollowUpBarFill;
        private Image _aiFollowUpBarImg;
        private HvrGlassScrollView _aiScrollView;
        private Text _aiBodyText;
        private HvrGlassTheme.GlassButtonRefs _btnAiFollowUp;
        private HvrGlassTheme.GlassButtonRefs _btnAiMute;
        private HvrGlassTheme.GlassButtonRefs _btnAiUndo;

        private HudVisualMode _mode = HudVisualMode.Hidden;
        private float _autoHideTimer;
        private bool _actionLockedThisTurn;
        private bool _worldAnchoredCurrentCard;

        public static HvrVoiceFloatingHud EnsureInstalled(Transform parent, HvrVoiceAssistantService voiceService)
        {
            var existing = FindObjectOfType<HvrVoiceFloatingHud>(true);
            if (existing != null)
            {
                existing.Bind(voiceService);
                return existing;
            }

            var go = new GameObject("HvrVoiceFloatingHud");
            if (parent != null) go.transform.SetParent(parent, false);
            var hud = go.AddComponent<HvrVoiceFloatingHud>();
            hud.Bind(voiceService);
            return hud;
        }

        public void Bind(HvrVoiceAssistantService voiceService)
        {
            if (_voiceService != null)
            {
                _voiceService.OnStateChanged -= HandleVoiceStateChanged;
                _voiceService.OnTranscriptReady -= HandleTranscriptReady;
                _voiceService.OnAiResponseReady -= HandleAiResponseReady;
                _voiceService.OnVoiceNotice -= HandleVoiceNotice;
            }

            _voiceService = voiceService;
            if (_canvasGo == null) BuildCanvas();

            if (_voiceService != null)
            {
                _voiceService.OnStateChanged += HandleVoiceStateChanged;
                _voiceService.OnTranscriptReady += HandleTranscriptReady;
                _voiceService.OnAiResponseReady += HandleAiResponseReady;
                _voiceService.OnVoiceNotice += HandleVoiceNotice;
            }
        }

        private void OnDestroy()
        {
            if (_voiceService != null)
            {
                _voiceService.OnStateChanged -= HandleVoiceStateChanged;
                _voiceService.OnTranscriptReady -= HandleTranscriptReady;
                _voiceService.OnAiResponseReady -= HandleAiResponseReady;
                _voiceService.OnVoiceNotice -= HandleVoiceNotice;
            }
        }

        /// <summary>
        /// 轨道 A：沉浸静默控机反馈胶囊（图标 + 数值/状态 + 可选迷你进度条 + 5~8秒可点击撤销）。
        /// </summary>
        public void ShowSilentControlFeedback(
            HvrIconKind icon,
            string summaryText,
            float? normalizedProgress01 = null,
            Action undoAction = null,
            float durationSec = 2.8f)
        {
            if (_canvasGo == null) BuildCanvas();
            _actionLockedThisTurn = true;
            _pendingUndoAction = undoAction;

            SwitchMode(HudVisualMode.SilentControlPill, worldAnchor: true);

            if (_silentIcon != null)
            {
                Sprite sp = HvrGlassIconAtlas.GetIcon(icon != HvrIconKind.None ? icon : HvrIconKind.Check);
                _silentIcon.sprite = sp;
                _silentIcon.color = HvrGlassTheme.AccentPrimary;
            }
            if (_silentText != null) _silentText.text = summaryText ?? string.Empty;

            if (_silentBarRoot != null)
            {
                bool hasBar = normalizedProgress01.HasValue;
                _silentBarRoot.SetActive(hasBar);
                if (hasBar && _silentBarFill != null)
                {
                    _silentBarFill.anchorMax = new Vector2(Mathf.Clamp01(normalizedProgress01.Value), 1f);
                }
            }

            if (_btnSilentUndo != null)
            {
                _btnSilentUndo.Root.SetActive(undoAction != null);
            }

            _autoHideTimer = Mathf.Clamp(durationSec, 1.5f, 6.0f);
        }

        public void ShowCommandExecutionFeedback(string recognizedTranscript, string executionDetail, float durationSec = 3.2f)
        {
            ShowSilentControlFeedback(HvrIconKind.Check, executionDetail, null, null, durationSec);
        }

        public void ShowTransientBanner(string title, string detail, float durationSec = 2.5f)
        {
            if (_voiceService != null && (_voiceService.IsThinking || _voiceService.IsSpeaking)) return;
            string clean = StripRichTags(string.IsNullOrEmpty(title) ? detail : title);
            ShowSilentControlFeedback(HvrIconKind.Sparkles, clean, null, null, durationSec);
        }

        public void ShowAiReplyCard(string headerClean, string replyText, float holdAfterSpeechSec = 7.5f, Action undoAction = null)
        {
            if (_canvasGo == null) BuildCanvas();
            _pendingUndoAction = undoAction;

            SwitchMode(HudVisualMode.AiReadingCard, worldAnchor: true);

            if (_aiBadgeText != null)
            {
                _aiBadgeText.text = string.IsNullOrEmpty(headerClean) ? "小艺助手" : headerClean;
            }
            if (_aiBodyText != null)
            {
                _aiBodyText.text = replyText ?? string.Empty;
                float estLines = Mathf.Ceil(Mathf.Max(1, (replyText?.Length ?? 1) / 26f));
                float textH = Mathf.Max(110f, estLines * 32f + 16f);
                _aiBodyText.rectTransform.sizeDelta = new Vector2(560f, textH);
                _aiScrollView?.SetContentHeight(textH, resetScroll: true);
            }
            if (_btnAiUndo != null)
            {
                _btnAiUndo.Root.SetActive(undoAction != null);
            }

            _autoHideTimer = holdAfterSpeechSec;
        }

        public void AttachUndoToActiveCard(Action undoAction)
        {
            if (undoAction == null) return;
            _pendingUndoAction = undoAction;
            if (_btnAiUndo != null && _mode == HudVisualMode.AiReadingCard)
            {
                _btnAiUndo.Root.SetActive(true);
            }
            if (_btnSilentUndo != null && _mode == HudVisualMode.SilentControlPill)
            {
                _btnSilentUndo.Root.SetActive(true);
            }
        }

        public void HideImmediate()
        {
            _mode = HudVisualMode.Hidden;
            _autoHideTimer = 0f;
            _voiceService?.EndFollowUpWindow();
            _fader?.SetVisible(false);
        }

        private void Update()
        {
            if (_mode == HudVisualMode.Hidden || _canvasGo == null || !_canvasGo.activeSelf) return;

            float dt = Time.unscaledDeltaTime;

            if (_mode == HudVisualMode.ListeningPill)
            {
                float t = Time.unscaledTime;
                bool isThinking = _voiceService != null && (_voiceService.IsThinking || _voiceService.IsTranscribing);
                float audioLvl = _voiceService != null ? Mathf.Clamp01(_voiceService.LiveAudioLevel01) : 0f;

                for (int i = 0; i < _waveBars.Length; i++)
                {
                    if (_waveBars[i] == null) continue;
                    float wave = 0.5f + 0.5f * Mathf.Sin(t * (isThinking ? 5.2f : 9.0f) + i * 0.95f);
                    float amp = isThinking ? (0.35f + 0.55f * wave) : Mathf.Lerp(0.26f + 0.25f * wave, 1.0f, Mathf.Sqrt(audioLvl));
                    _waveBars[i].sizeDelta = new Vector2(5f, Mathf.Lerp(8f, 30f, amp));
                    if (_waveBarImgs[i] != null)
                    {
                        _waveBarImgs[i].color = Color.Lerp(HvrGlassTheme.StatusEmerald, HvrGlassTheme.AccentPrimary, (i / 4f) * (isThinking ? 1f : 0.65f));
                    }
                }

                if (!_worldAnchoredCurrentCard) FollowGazeGently(dt);
                return;
            }

            if (_mode == HudVisualMode.AiReadingCard)
            {
                bool speaking = _voiceService != null && _voiceService.IsSpeaking;
                bool inFollowUp = _voiceService != null && _voiceService.IsInFollowUpWindow;

                if (_btnAiMute != null) _btnAiMute.Root.SetActive(speaking);

                if (_aiFollowUpBarFill != null && _aiFollowUpBarImg != null)
                {
                    if (speaking)
                    {
                        float pulse = 0.55f + 0.45f * Mathf.Clamp01(_voiceService.LiveAudioLevel01);
                        _aiFollowUpBarFill.anchorMax = new Vector2(pulse, 1f);
                        _aiFollowUpBarImg.color = HvrGlassTheme.AccentPrimary;
                        _aiCardGlass?.SetFlowBorder(0.55f, 1.9f, HvrGlassTheme.AccentPrimary, HvrGlassTheme.StatusEmerald);
                        _autoHideTimer = Mathf.Max(_autoHideTimer, 7.5f);
                        return;
                    }
                    if (inFollowUp)
                    {
                        float prog = _voiceService.FollowUpProgress01;
                        _aiFollowUpBarFill.anchorMax = new Vector2(prog, 1f);
                        _aiFollowUpBarImg.color = Color.Lerp(HvrGlassTheme.AccentPrimary, HvrGlassTheme.StatusEmerald, prog);
                        _aiCardGlass?.SetFlowBorder(0.32f * prog, 1.4f, HvrGlassTheme.StatusEmerald, HvrGlassTheme.AccentPrimary);
                        _autoHideTimer = Mathf.Max(_autoHideTimer, _voiceService.FollowUpRemainingSeconds + 0.5f);
                        return;
                    }
                    _aiFollowUpBarFill.anchorMax = new Vector2(0f, 1f);
                    _aiCardGlass?.SetFlowBorder(0f);
                }
            }

            if (_autoHideTimer > 0f)
            {
                _autoHideTimer -= dt;
                if (_autoHideTimer <= 0f)
                {
                    _mode = HudVisualMode.Hidden;
                    _fader?.SetVisible(false);
                }
            }
        }

        private void HandleVoiceStateChanged(HvrVoiceServiceState state, string message)
        {
            if (_canvasGo == null) BuildCanvas();

            if (state == HvrVoiceServiceState.Listening)
            {
                _actionLockedThisTurn = false;
                SwitchMode(HudVisualMode.ListeningPill, worldAnchor: false);
                _listenPillGlass?.SetFlowBorder(0.72f, 2.2f, HvrGlassTheme.StatusEmerald, HvrGlassTheme.AccentPrimary);
                _autoHideTimer = 0f;
                if (_listenLabel != null)
                {
                    _listenLabel.text = string.IsNullOrEmpty(message)
                        ? "正在聆听… 请说出指令或问题"
                        : HvrGlassTheme.Truncate(message, 26);
                }
            }
            else if (state == HvrVoiceServiceState.Transcribing)
            {
                _actionLockedThisTurn = false;
                SwitchMode(HudVisualMode.ListeningPill, worldAnchor: false);
                _listenPillGlass?.SetFlowBorder(0.82f, 2.8f, HvrGlassTheme.StatusEmerald, HvrGlassTheme.AccentPrimary);
                _autoHideTimer = 0f;
                if (_listenLabel != null) _listenLabel.text = "识别中…";
            }
            else if (state == HvrVoiceServiceState.Thinking)
            {
                SwitchMode(HudVisualMode.ListeningPill, worldAnchor: true);
                _listenPillGlass?.SetFlowBorder(0.95f, 3.6f, HvrGlassTheme.AccentPrimary, new Color(0.64f, 0.54f, 0.98f, 1f));
                _autoHideTimer = 0f;
                if (_listenLabel != null)
                {
                    string q = _voiceService != null ? HvrGlassTheme.Truncate(_voiceService.LastTranscript, 22) : string.Empty;
                    _listenLabel.text = string.IsNullOrEmpty(q) ? "小艺思考中…" : $"“{q}”";
                }
            }
        }

        private void HandleTranscriptReady(string transcript, float latencyMs)
        {
            if (_voiceService != null && (_voiceService.IsThinking || _voiceService.IsSpeaking)) return;
            if (_actionLockedThisTurn)
            {
                _actionLockedThisTurn = false;
                return;
            }
            ShowSilentControlFeedback(HvrIconKind.Mic, $"“{HvrGlassTheme.Truncate(transcript, 24)}”", null, null, 2.4f);
        }

        private void HandleAiResponseReady(HvrAiAssistantResponse resp)
        {
            if (resp == null) return;
            string badge = resp.used_vision
                ? (resp.vision_source == "passthrough" ? "小艺 · 实景识物" : "小艺 · 画面理解")
                : (resp.needs_api_key ? "小艺 · 待配置密钥" : "小艺助手 · 7秒内可直接追问");

            float hold = Mathf.Clamp(6.0f + (resp.reply_text != null ? resp.reply_text.Length * 0.08f : 0f), 7.5f, 14f);
            ShowAiReplyCard(badge, resp.reply_text, hold, null);
        }

        private void HandleVoiceNotice(string notice)
        {
            if (string.IsNullOrEmpty(notice)) return;
            ShowSilentControlFeedback(HvrIconKind.Mic, StripRichTags(notice), null, null, 2.6f);
        }

        private void SwitchMode(HudVisualMode next, bool worldAnchor)
        {
            bool wasHidden = _mode == HudVisualMode.Hidden || !_canvasGo.activeSelf;
            _mode = next;
            _worldAnchoredCurrentCard = worldAnchor;

            if (_listenPillGo != null) _listenPillGo.SetActive(next == HudVisualMode.ListeningPill);
            if (_silentPillGo != null) _silentPillGo.SetActive(next == HudVisualMode.SilentControlPill);
            if (_aiCardGo != null) _aiCardGo.SetActive(next == HudVisualMode.AiReadingCard);

            if (_canvasRt != null)
            {
                if (next == HudVisualMode.AiReadingCard) _canvasRt.sizeDelta = new Vector2(640f, 248f);
                else if (next == HudVisualMode.SilentControlPill) _canvasRt.sizeDelta = new Vector2(540f, 66f);
                else _canvasRt.sizeDelta = new Vector2(500f, 60f);
            }

            if (wasHidden || next == HudVisualMode.AiReadingCard)
            {
                SnapInFrontOfGaze(next == HudVisualMode.AiReadingCard ? 0.16f : 0.24f);
            }

            _fader?.SetVisible(next != HudVisualMode.Hidden);
        }

        private void SnapInFrontOfGaze(float downOffset)
        {
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            Vector3 headPos = _inputService != null ? _inputService.HeadWorldPosition : new Vector3(0f, 1.25f, 0f);
            Quaternion headRot = _inputService != null ? _inputService.HeadWorldRotation : Quaternion.identity;

            Vector3 fwd = headRot * Vector3.forward;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            fwd.Normalize();

            Vector3 upAxis = HvrSweetSpotCanvasFollow.ComputeGimbalFreeUpVector(fwd, headRot);
            _canvasGo.transform.position = headPos + fwd * 1.48f - upAxis * downOffset;
            Vector3 look = _canvasGo.transform.position - headPos;
            _canvasGo.transform.rotation = Quaternion.LookRotation(look.normalized, upAxis);
        }

        private void FollowGazeGently(float dt)
        {
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            if (_inputService == null) return;

            Vector3 headPos = _inputService.HeadWorldPosition;
            Quaternion headRot = _inputService.HeadWorldRotation;
            Vector3 fwd = (headRot * Vector3.forward).normalized;
            Vector3 upAxis = HvrSweetSpotCanvasFollow.ComputeGimbalFreeUpVector(fwd, headRot);
            Vector3 targetPos = headPos + fwd * 1.48f - upAxis * 0.24f;
            _canvasGo.transform.position = Vector3.Lerp(_canvasGo.transform.position, targetPos, 1f - Mathf.Exp(-7f * dt));
            Vector3 look = _canvasGo.transform.position - headPos;
            if (look.sqrMagnitude > 0.001f)
            {
                _canvasGo.transform.rotation = Quaternion.Slerp(_canvasGo.transform.rotation, Quaternion.LookRotation(look.normalized, upAxis), 1f - Mathf.Exp(-8f * dt));
            }
        }

        private void TriggerPendingUndo()
        {
            Action act = _pendingUndoAction;
            _pendingUndoAction = null;
            if (act != null)
            {
                act.Invoke();
                ShowSilentControlFeedback(HvrIconKind.Undo, "已撤销上一步语音操作", null, null, 2.0f);
            }
        }

        private void BuildCanvas()
        {
            _canvasGo = new GameObject("HvrVoiceCompanionCanvas");
            _canvasGo.transform.SetParent(transform, false);

            var canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 62;
            _canvasGo.AddComponent<CanvasScaler>().dynamicPixelsPerUnit = 4.0f;
            _canvasGo.AddComponent<GraphicRaycaster>();
            _canvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            _canvasRt = _canvasGo.GetComponent<RectTransform>();
            _canvasRt.sizeDelta = new Vector2(540f, 66f);
            _canvasGo.transform.localScale = Vector3.one * 0.00136f;
            _fader = _canvasGo.AddComponent<HvrCanvasFader>();
            _fader.EnsureInit(_canvasRt, disableWhenHidden: true);

            BuildListeningPill(_canvasRt);
            BuildSilentControlPill(_canvasRt);
            BuildAiReadingCard(_canvasRt);

            _fader.SetVisible(false, immediate: true);
        }

        private void BuildListeningPill(RectTransform parent)
        {
            RectTransform pill = HvrGlassTheme.CreateGlassPanel(
                parent, "ListeningWavePill", Vector2.zero, new Vector2(500f, 60f), 30f,
                HvrGlassTheme.GlassBasePrimary, HvrGlassTheme.GlassRimEmerald, false);
            _listenPillGo = pill.gameObject;
            _listenPillGlass = pill.GetComponent<HvrGlassGraphic>();

            for (int i = 0; i < 5; i++)
            {
                var barGo = new GameObject($"WaveBar_{i}");
                barGo.transform.SetParent(pill, false);
                var brt = barGo.AddComponent<RectTransform>();
                brt.anchoredPosition = new Vector2(-206f + i * 11f, 0f);
                brt.sizeDelta = new Vector2(5f, 16f);
                var bimg = barGo.AddComponent<Image>();
                bimg.color = HvrGlassTheme.StatusEmerald;
                bimg.raycastTarget = false;
                barGo.AddComponent<HvrGlassGraphic>().Configure(HvrGlassTheme.StatusEmerald, 2.5f, Color.clear, 0f);
                _waveBars[i] = brt;
                _waveBarImgs[i] = bimg;
            }

            _listenLabel = HvrGlassTheme.CreateLabel(
                pill, "ListenLabel", "正在聆听…",
                new Vector2(30f, 0f), new Vector2(370f, 36f),
                19, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary);
        }

        private void BuildSilentControlPill(RectTransform parent)
        {
            RectTransform pill = HvrGlassTheme.CreateGlassPanel(
                parent, "SilentControlPill", Vector2.zero, new Vector2(540f, 66f), 33f,
                HvrGlassTheme.GlassBasePrimary, HvrGlassTheme.GlassRimHighlight, true);
            _silentPillGo = pill.gameObject;

            _silentIcon = HvrGlassTheme.CreateIcon(pill, "SilentIcon", HvrIconKind.Check, new Vector2(-232f, 0f), 26f, HvrGlassTheme.AccentPrimary);

            _silentText = HvrGlassTheme.CreateLabel(
                pill, "SilentText", string.Empty,
                new Vector2(-26f, 8f), new Vector2(340f, 28f),
                18, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);

            // Mini ice-blue numeric progress track
            RectTransform barTrack = HvrGlassTheme.CreateGlassPanel(
                pill, "SilentMiniTrack", new Vector2(-26f, -15f), new Vector2(340f, 5f), 2.5f,
                new Color(1f, 1f, 1f, 0.14f), Color.clear, false);
            _silentBarRoot = barTrack.gameObject;

            var fillGo = new GameObject("SilentMiniFill");
            fillGo.transform.SetParent(barTrack, false);
            _silentBarFill = fillGo.AddComponent<RectTransform>();
            _silentBarFill.anchorMin = new Vector2(0f, 0f);
            _silentBarFill.anchorMax = new Vector2(0.8f, 1f);
            _silentBarFill.offsetMin = Vector2.zero;
            _silentBarFill.offsetMax = Vector2.zero;
            fillGo.AddComponent<Image>().raycastTarget = false;
            fillGo.AddComponent<HvrGlassGraphic>().Configure(HvrGlassTheme.AccentPrimary, 2.5f, Color.clear, 0f);

            _btnSilentUndo = HvrGlassTheme.CreateButton(
                pill, "BtnSilentUndo", "撤销", HvrIconKind.Undo,
                new Vector2(204f, 0f), new Vector2(96f, 40f), 15,
                TriggerPendingUndo,
                HvrButtonStyle.FilledPill);
            _btnSilentUndo.Root.SetActive(false);
        }

        private void BuildAiReadingCard(RectTransform parent)
        {
            RectTransform card = HvrGlassTheme.CreateGlassPanel(
                parent, "AiReadingGlassCard", Vector2.zero, new Vector2(640f, 248f), HvrGlassTheme.RadiusCard,
                HvrGlassTheme.GlassBasePrimary, HvrGlassTheme.GlassRimAccent, true);
            _aiCardGo = card.gameObject;
            _aiCardGlass = card.GetComponent<HvrGlassGraphic>();

            // Top Follow-Up Breathing Countdown Bar
            RectTransform topTrack = HvrGlassTheme.CreateGlassPanel(
                card, "AiFollowUpTrack", new Vector2(0f, 114f), new Vector2(588f, 4f), 2f,
                new Color(1f, 1f, 1f, 0.10f), Color.clear, false);
            var fillGo = new GameObject("AiFollowUpFill");
            fillGo.transform.SetParent(topTrack, false);
            _aiFollowUpBarFill = fillGo.AddComponent<RectTransform>();
            _aiFollowUpBarFill.anchorMin = new Vector2(0f, 0f);
            _aiFollowUpBarFill.anchorMax = new Vector2(1f, 1f);
            _aiFollowUpBarFill.offsetMin = Vector2.zero;
            _aiFollowUpBarFill.offsetMax = Vector2.zero;
            _aiFollowUpBarImg = fillGo.AddComponent<Image>();
            _aiFollowUpBarImg.color = HvrGlassTheme.AccentPrimary;
            _aiFollowUpBarImg.raycastTarget = false;

            _aiBadgeText = HvrGlassTheme.CreateLabel(
                card, "AiBadge", "小艺助手",
                new Vector2(-20f, 88f), new Vector2(540f, 26f),
                16, TextAnchor.MiddleLeft, HvrGlassTheme.AccentSoftText, FontStyle.Bold);

            // Scrollable Clean AI Answer Text
            _aiScrollView = HvrGlassScrollView.Create(card, "AiBodyScroll", new Vector2(0f, 8f), new Vector2(588f, 124f));
            _aiBodyText = HvrGlassTheme.CreateLabel(
                _aiScrollView.Content, "AiBodyText", string.Empty,
                new Vector2(0f, -62f), new Vector2(560f, 120f),
                19, TextAnchor.UpperLeft, HvrGlassTheme.TextPrimary);
            _aiBodyText.lineSpacing = 1.24f;
            _aiBodyText.rectTransform.anchorMin = new Vector2(0.5f, 1f);
            _aiBodyText.rectTransform.anchorMax = new Vector2(0.5f, 1f);
            _aiBodyText.rectTransform.pivot = new Vector2(0.5f, 1f);
            _aiBodyText.rectTransform.anchoredPosition = new Vector2(0f, -6f);

            // Bottom Minimal Action Row: [追问] [静音] [撤销] [关闭]
            _btnAiFollowUp = HvrGlassTheme.CreateButton(
                card, "BtnAiAsk", "追问", HvrIconKind.Mic,
                new Vector2(-236f, -88f), new Vector2(108f, 40f), 15,
                () => _voiceService?.ToggleListening(),
                HvrButtonStyle.AccentPill);

            _btnAiMute = HvrGlassTheme.CreateButton(
                card, "BtnAiMute", "静音", HvrIconKind.VolumeMute,
                new Vector2(-116f, -88f), new Vector2(106f, 40f), 15,
                () => _voiceService?.StopSpeaking(),
                HvrButtonStyle.FilledPill);

            _btnAiUndo = HvrGlassTheme.CreateButton(
                card, "BtnAiUndo", "撤销", HvrIconKind.Undo,
                new Vector2(4f, -88f), new Vector2(104f, 40f), 15,
                TriggerPendingUndo,
                HvrButtonStyle.FilledPill);
            _btnAiUndo.Root.SetActive(false);

            HvrGlassTheme.CreateButton(
                card, "BtnAiClose", "关闭", HvrIconKind.Close,
                new Vector2(246f, -88f), new Vector2(96f, 40f), 15,
                HideImmediate,
                HvrButtonStyle.Borderless);
        }

        private static string StripRichTags(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return System.Text.RegularExpressions.Regex.Replace(text, "<.*?>", string.Empty).Trim();
        }
    }
}
