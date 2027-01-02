using System;
using HvrApps.VrHome.Driver;
using HvrApps.VrHome.Launcher;
using HvrGlass.Core;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrHome.UI
{
    public enum VrHomeTab
    {
        AppsHome = 0,
        DriverCalibration = 1
    }

    /// <summary>
    /// HVR Spatial OS 新一代「空间主页（Spatial Home）」：
    /// - 极简无底框空气顶栏（仅时间 + 极小 6DoF/166g 状态点 + 3 颗轻圆钮，彻底移除工程遥测刷屏）；
    /// - 错落暗色磨砂玻璃大卡片群：左侧 Hero「巨幕在线影院」（内置 Bilibili / YouTube / VR180 快捷胶囊），
    ///   右上「本地 3D 影院」（含选本地文件），右下「电脑曲面屏」；
    /// - 底部「继续观看」3 联宽银幕续播卡片，带冰蓝细进度条，点击秒进 3D 影院续播；
    /// - 标定与高级参数统一归口全局控制中心（兼容 SwitchTab(DriverCalibration) 跳转与单元测试）。
    /// </summary>
    public sealed class VrHomeDashboardPanel : MonoBehaviour
    {
        private const float CanvasWidth = 1040f;
        private const float CanvasHeight = 610f;
        private const float CanvasWorldScale = 0.00126f;
        private const float OptimalReadingDistanceMeters = 1.56f;

        private AppController _controller;
        private VrHomeAppCatalog _catalog;
        private HvrNativeDriverBridge _driverBridge;

        private HvrSweetSpotCanvasFollow _sweetSpotFollow;
        private HvrCanvasFader _fader;
        private HvrStaggeredRevealGroup _homeReveal;
        private VrHomeTab _activeTab = VrHomeTab.AppsHome;

        // Air-floating Top Bar (no heavy box!)
        private Text _clockText;
        private Image _statusDotImg;
        private RectTransform _statusPulseRingRt;
        private Image _statusPulseRingImg;
        private Text _statusChipText;
        private HvrGlassTheme.GlassButtonRefs _btnTopVoice;
        private HvrGlassTheme.GlassButtonRefs _btnTopPassthrough;
        private HvrGlassTheme.GlassButtonRefs _btnTopControl;

        // Continue Watching Strip
        private Transform _recentStripContainer;

        // Transient minimal footer toast (smooth fade + upward slide, UI Atlas #69)
        private GameObject _toastPillGo;
        private RectTransform _toastPillRt;
        private HvrCanvasFader _toastFader;
        private Text _toastText;
        private float _toastTimer;
        private float _uiRefreshTimer;

        public VrHomeTab ActiveTab => _activeTab;

        public void Initialize(AppController controller, VrHomeAppCatalog catalog, HvrNativeDriverBridge driverBridge)
        {
            _controller = controller;
            _catalog = catalog;
            _driverBridge = driverBridge;

            BuildSpatialHomeHierarchy();
            RebuildContinueWatchingStrip();
            RefreshLiveStatus();
        }

        public void SetDashboardVisible(bool visible, bool immediate = false)
        {
            bool wasShown = _fader != null && _fader.IsShown;
            if (_fader != null)
            {
                _fader.SetVisible(visible, immediate);
            }
            else if (_sweetSpotFollow != null)
            {
                _sweetSpotFollow.gameObject.SetActive(visible);
            }

            if (visible)
            {
                if (_sweetSpotFollow != null) _sweetSpotFollow.SnapToViewImmediate();
                if (immediate) _homeReveal?.RevealImmediate();
                else if (!wasShown) _homeReveal?.PlayReveal(0.26f);
            }
        }

        public void SnapToSweetSpot(bool includePitch = false)
        {
            _sweetSpotFollow?.SnapToViewImmediate(includePitch);
        }

        public void SwitchTab(VrHomeTab tab)
        {
            _activeTab = tab;
            if (_controller != null)
            {
                if (tab == VrHomeTab.DriverCalibration)
                {
                    _controller.OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
                }
                else
                {
                    _controller.CloseControlCenter();
                }
            }
        }

        public void ToggleCalibrationTab()
        {
            SwitchTab(_activeTab == VrHomeTab.DriverCalibration
                ? VrHomeTab.AppsHome
                : VrHomeTab.DriverCalibration);
        }

        public void RefreshCatalogLists()
        {
            _catalog?.Refresh();
            RebuildContinueWatchingStrip();
        }

        public void SyncVoiceAndPassthroughBadges(bool isListening, HvrPassthroughMode ptMode, bool isAiBusyOrSpeaking = false)
        {
            if (_btnTopVoice != null)
            {
                bool active = isListening || isAiBusyOrSpeaking;
                _btnTopVoice.SetSelected(active);
                _btnTopVoice.SetIconColor(active ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.StatusEmerald);
            }
            if (_btnTopPassthrough != null)
            {
                _btnTopPassthrough.SetSelected(ptMode != HvrPassthroughMode.Off);
            }
        }

        public void SyncControlCenterBadge(bool isOpen)
        {
            _btnTopControl?.SetSelected(isOpen);
        }

        public void ShowToast(string message, bool isError = false, float durationSec = 3.0f)
        {
            if (_toastPillGo == null || _toastText == null) return;
            _toastText.text = message ?? string.Empty;
            _toastText.color = isError ? HvrGlassTheme.StatusDanger : HvrGlassTheme.TextPrimary;
            bool show = !string.IsNullOrEmpty(message);
            if (_toastFader != null)
            {
                if (show && _toastPillRt != null) _toastPillRt.anchoredPosition = new Vector2(0f, -292f);
                _toastFader.SetVisible(show);
            }
            else
            {
                _toastPillGo.SetActive(show);
            }
            _toastTimer = show ? durationSec : 0f;
        }

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;

            if (_toastTimer > 0f)
            {
                _toastTimer -= dt;
                if (_toastPillRt != null)
                {
                    Vector2 targetPos = new Vector2(0f, -278f);
                    _toastPillRt.anchoredPosition = Vector2.Lerp(_toastPillRt.anchoredPosition, targetPos, 1f - Mathf.Exp(-16f * dt));
                }
                if (_toastTimer <= 0f)
                {
                    if (_toastFader != null) _toastFader.SetVisible(false);
                    else if (_toastPillGo != null) _toastPillGo.SetActive(false);
                }
            }

            // UI Atlas #12 Pulse Animation on live tracking status dot (2.2s gentle heartbeat)
            if (_statusPulseRingRt != null && _statusPulseRingImg != null && _statusDotImg != null && (_fader == null || _fader.IsShown))
            {
                float phase = Mathf.Repeat(Time.unscaledTime / 2.2f, 1f);
                float ease = 1f - (1f - phase) * (1f - phase);
                float scale = Mathf.Lerp(1.0f, 2.35f, ease);
                _statusPulseRingRt.localScale = new Vector3(scale, scale, 1f);
                Color ringCol = _statusDotImg.color;
                ringCol.a = (1f - phase) * (1f - phase) * 0.48f;
                _statusPulseRingImg.color = ringCol;
            }

            _uiRefreshTimer += dt;
            if (_uiRefreshTimer >= 0.40f)
            {
                _uiRefreshTimer = 0f;
                RefreshLiveStatus();
            }
        }

        private void RefreshLiveStatus()
        {
            if (_clockText != null)
            {
                _clockText.text = DateTime.Now.ToString("HH:mm");
            }

            if (_driverBridge == null || _statusChipText == null) return;
            HvrRuntimeTelemetrySnapshot t = _driverBridge.Telemetry;
            bool fresh = _driverBridge.HasFreshTelemetry;

            if (!fresh)
            {
                _statusChipText.text = "CV10 空间桌面";
                if (_statusDotImg != null) _statusDotImg.color = HvrGlassTheme.AccentPrimary;
            }
            else if (t.vio_tracking_active)
            {
                _statusChipText.text = $"6DoF · {t.compositor_fps:F0}Hz";
                if (_statusDotImg != null) _statusDotImg.color = HvrGlassTheme.StatusEmerald;
            }
            else if (t.bare_glasses_mode)
            {
                _statusChipText.text = $"166g 裸镜 · {t.compositor_fps:F0}Hz";
                if (_statusDotImg != null) _statusDotImg.color = HvrGlassTheme.StatusEmerald;
            }
            else
            {
                _statusChipText.text = $"3DoF · {t.compositor_fps:F0}Hz";
                if (_statusDotImg != null) _statusDotImg.color = HvrGlassTheme.AccentPrimary;
            }
        }

        private void BuildSpatialHomeHierarchy()
        {
            var canvasGo = new GameObject("VrHomeSpatialCanvas");
            canvasGo.transform.SetParent(transform, false);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 20;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;

            var rt = canvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(CanvasWidth, CanvasHeight);
            canvasGo.transform.localScale = Vector3.one * CanvasWorldScale;

            _sweetSpotFollow = canvasGo.AddComponent<HvrSweetSpotCanvasFollow>();
            _sweetSpotFollow.SetCustomDistance(OptimalReadingDistanceMeters);
            canvasGo.AddComponent<GraphicRaycaster>();
            canvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            _fader = canvasGo.AddComponent<HvrCanvasFader>();
            _fader.EnsureInit(rt, disableWhenHidden: true);
            _homeReveal = canvasGo.AddComponent<HvrStaggeredRevealGroup>();

            // 1. Air-floating Top Bar (ZERO outer box — pure floating clock + status dot + 3 circular glass pills!)
            BuildAirFloatingTopBar(rt);

            // 2. Staggered Hero + Secondary Glass Cards Cluster
            BuildMainCardsCluster(rt);

            // 3. Bottom Continue Watching Filmstrip Row
            BuildContinueWatchingSection(rt);

            // 4. Minimal Floating Toast Pill (smooth fade + upward glide)
            RectTransform toastRt = HvrGlassTheme.CreateGlassPanel(
                rt, "HomeToastPill", new Vector2(0f, -278f), new Vector2(640f, 40f), 20f,
                HvrGlassTheme.GlassBaseElevated, HvrGlassTheme.GlassRimHighlight, false);
            _toastText = HvrGlassTheme.CreateLabel(
                toastRt, "ToastLabel", string.Empty, Vector2.zero, new Vector2(600f, 32f),
                17, TextAnchor.MiddleCenter, HvrGlassTheme.TextPrimary);
            _toastPillRt = toastRt;
            _toastPillGo = toastRt.gameObject;
            _toastFader = _toastPillGo.AddComponent<HvrCanvasFader>();
            _toastFader.EnsureInit(toastRt, disableWhenHidden: true);
            _toastFader.SetVisible(false, immediate: true);
        }

        private void BuildAirFloatingTopBar(Transform parent)
        {
            _clockText = HvrGlassTheme.CreateLabel(
                parent, "AirClock", "13:48",
                new Vector2(-438f, 258f), new Vector2(124f, 44f),
                32, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary);

            // Minimal translucent status pill chip next to clock
            RectTransform chip = HvrGlassTheme.CreateGlassPanel(
                parent, "StatusChip", new Vector2(-282f, 258f), new Vector2(168f, 34f), 17f,
                new Color(1f, 1f, 1f, 0.055f), new Color(1f, 1f, 1f, 0.10f), false);

            // Outer subtle pulse ring behind status dot (UI Atlas #12 Pulse Animation)
            var pulseGo = new GameObject("DotPulseRing");
            pulseGo.transform.SetParent(chip, false);
            _statusPulseRingRt = pulseGo.AddComponent<RectTransform>();
            _statusPulseRingRt.anchoredPosition = new Vector2(-64f, 0f);
            _statusPulseRingRt.sizeDelta = new Vector2(9f, 9f);
            _statusPulseRingImg = pulseGo.AddComponent<Image>();
            _statusPulseRingImg.color = new Color(0.204f, 0.827f, 0.600f, 0.45f);
            _statusPulseRingImg.raycastTarget = false;
            pulseGo.AddComponent<HvrGlassGraphic>().Configure(HvrGlassTheme.StatusEmerald, 4.5f, Color.clear, 0f);

            var dotGo = new GameObject("Dot");
            dotGo.transform.SetParent(chip, false);
            var dotRt = dotGo.AddComponent<RectTransform>();
            dotRt.anchoredPosition = new Vector2(-64f, 0f);
            dotRt.sizeDelta = new Vector2(9f, 9f);
            _statusDotImg = dotGo.AddComponent<Image>();
            _statusDotImg.color = HvrGlassTheme.StatusEmerald;
            _statusDotImg.raycastTarget = false;
            dotGo.AddComponent<HvrGlassGraphic>().Configure(HvrGlassTheme.StatusEmerald, 4.5f, Color.clear, 0f);

            _statusChipText = HvrGlassTheme.CreateLabel(
                chip, "ChipText", "6DoF · 90Hz",
                new Vector2(12f, 0f), new Vector2(132f, 26f),
                15, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            // Top-right 3 borderless circular glass icons (Mic, Passthrough, Control Center)
            _btnTopVoice = HvrGlassTheme.CreateButton(
                parent, "TopMic", string.Empty, HvrIconKind.Mic,
                new Vector2(360f, 258f), new Vector2(46f, 46f), 16,
                () => _controller?.ToggleVoiceListening(),
                HvrButtonStyle.FilledPill);
            _btnTopVoice.SetIconColor(HvrGlassTheme.StatusEmerald);

            _btnTopPassthrough = HvrGlassTheme.CreateButton(
                parent, "TopPt", string.Empty, HvrIconKind.Passthrough,
                new Vector2(416f, 258f), new Vector2(46f, 46f), 16,
                () => _controller?.CyclePassthroughMode(),
                HvrButtonStyle.FilledPill);

            _btnTopControl = HvrGlassTheme.CreateButton(
                parent, "TopCtrl", string.Empty, HvrIconKind.Sliders,
                new Vector2(472f, 258f), new Vector2(46f, 46f), 16,
                () => _controller?.ToggleControlCenter(),
                HvrButtonStyle.FilledPill);
        }

        private void BuildMainCardsCluster(Transform parent)
        {
            // ---- Left Hero Card: Online Cinema (512 x 296) ----
            var heroCard = HvrGlassTheme.CreateButton(
                parent, "CardHeroCinema", string.Empty, HvrIconKind.None,
                new Vector2(-244f, 66f), new Vector2(512f, 296f), 20,
                () => _controller?.EnterEmbeddedBrowser("https://www.bilibili.com"),
                HvrButtonStyle.GlassCard,
                false,
                TextAnchor.MiddleLeft,
                new Color(0.32f, 0.56f, 0.96f, 0.28f));

            RectTransform heroRt = heroCard.Rect;

            // Soft icon badge at upper-center-left
            RectTransform heroIconBox = HvrGlassTheme.CreateGlassPanel(
                heroRt, "HeroIconBadge", new Vector2(-192f, 88f), new Vector2(62f, 62f), 18f,
                new Color(1f, 1f, 1f, 0.08f), new Color(1f, 1f, 1f, 0.16f), false);
            HvrGlassTheme.CreateIcon(heroIconBox, "HeroIco", HvrIconKind.Browser, Vector2.zero, 34f, HvrGlassTheme.AccentPrimary);

            HvrGlassTheme.CreateLabel(
                heroRt, "HeroTitle", "巨幕在线影院",
                new Vector2(-14f, 16f), new Vector2(420f, 40f),
                29, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);

            HvrGlassTheme.CreateLabel(
                heroRt, "HeroSub", "B站 4K 弹幕 · YouTube · 一键直通真 3D 影院",
                new Vector2(-14f, -24f), new Vector2(420f, 28f),
                17, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            // 3 sleek quick-launch site pills inside Hero Card
            HvrGlassTheme.CreateButton(
                heroRt, "QuickBili", "Bilibili", HvrIconKind.None,
                new Vector2(-146f, -94f), new Vector2(130f, 44f), 17,
                () => _controller?.EnterEmbeddedBrowser("https://www.bilibili.com"),
                HvrButtonStyle.AccentPill);

            HvrGlassTheme.CreateButton(
                heroRt, "QuickYt", "YouTube", HvrIconKind.None,
                new Vector2(-2f, -94f), new Vector2(130f, 44f), 17,
                () => _controller?.EnterEmbeddedBrowser("https://www.youtube.com"),
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                heroRt, "QuickVr180", "VR180", HvrIconKind.None,
                new Vector2(142f, -94f), new Vector2(130f, 44f), 17,
                () => _controller?.EnterEmbeddedBrowser("https://www.youtube.com/results?search_query=vr180+3d+4k"),
                HvrButtonStyle.FilledPill);

            // ---- Top-Right Card: Local 3D Cinema (468 x 138) ----
            var playerCard = HvrGlassTheme.CreateButton(
                parent, "CardLocal3D", string.Empty, HvrIconKind.None,
                new Vector2(266f, 145f), new Vector2(468f, 138f), 20,
                () =>
                {
                    VrHomeAppEntry app = _catalog?.FindAppById("vr-player");
                    if (app != null) _controller?.LaunchApp(app, null);
                },
                HvrButtonStyle.GlassCard,
                false,
                TextAnchor.MiddleLeft,
                new Color(0.24f, 0.72f, 0.94f, 0.22f));

            RectTransform plRt = playerCard.Rect;
            HvrGlassTheme.CreateLabel(plRt, "Title3D", "本地 3D 影院", new Vector2(-56f, 28f), new Vector2(290f, 34f), 24, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            HvrGlassTheme.CreateLabel(plRt, "Sub3D", "180° / 360° 立体自动防斗鸡眼", new Vector2(-56f, -6f), new Vector2(290f, 24f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            RectTransform plIconBox = HvrGlassTheme.CreateGlassPanel(plRt, "Icon3DBox", new Vector2(174f, 18f), new Vector2(54f, 54f), 16f, new Color(1f, 1f, 1f, 0.08f), HvrGlassTheme.GlassRimHighlight, false);
            HvrGlassTheme.CreateIcon(plIconBox, "Ico3D", HvrIconKind.Cinema3D, Vector2.zero, 30f, HvrGlassTheme.AccentPrimary);

            HvrGlassTheme.CreateButton(
                plRt, "BtnQuickPickLocal", "挑选本地影片", HvrIconKind.Search,
                new Vector2(-120f, -42f), new Vector2(166f, 34f), 14,
                () => _controller?.PickVideoAndLaunchPlayer(),
                HvrButtonStyle.FilledPill);

            // ---- Bottom-Right Left Card: 90Hz Curved PC Desktop Screen (226 x 138) ----
            var deskCard = HvrGlassTheme.CreateButton(
                parent, "CardDesktopMirror", string.Empty, HvrIconKind.None,
                new Vector2(145f, -13f), new Vector2(226f, 138f), 20,
                () => _controller?.EnterVirtualDesktopCinema(),
                HvrButtonStyle.GlassCard,
                false,
                TextAnchor.MiddleLeft,
                new Color(0.62f, 0.68f, 0.78f, 0.16f));

            RectTransform dkRt = deskCard.Rect;
            RectTransform dkIconBox = HvrGlassTheme.CreateGlassPanel(dkRt, "IconDeskBox", new Vector2(-68f, 32f), new Vector2(44f, 44f), 14f, new Color(1f, 1f, 1f, 0.08f), HvrGlassTheme.GlassRimHighlight, false);
            HvrGlassTheme.CreateIcon(dkIconBox, "IcoDesk", HvrIconKind.Desktop, Vector2.zero, 24f, HvrGlassTheme.TextPrimary);
            HvrGlassTheme.CreateLabel(dkRt, "TitleDesk", "电脑曲面屏", new Vector2(0f, -12f), new Vector2(188f, 30f), 21, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            HvrGlassTheme.CreateLabel(dkRt, "SubDesk", "90Hz PC 桌面投屏", new Vector2(0f, -42f), new Vector2(188f, 22f), 14, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            // ---- Bottom-Right Right Card: HVR Spatial Piano (226 x 138) ----
            var pianoCard = HvrGlassTheme.CreateButton(
                parent, "CardSpatialPiano", string.Empty, HvrIconKind.None,
                new Vector2(387f, -13f), new Vector2(226f, 138f), 20,
                () =>
                {
                    VrHomeAppEntry app = _catalog?.FindAppById("vr-piano");
                    if (app != null) _controller?.LaunchApp(app, null);
                },
                HvrButtonStyle.GlassCard,
                false,
                TextAnchor.MiddleLeft,
                new Color(0.56f, 0.36f, 0.94f, 0.24f));

            RectTransform pnRt = pianoCard.Rect;
            RectTransform pnIconBox = HvrGlassTheme.CreateGlassPanel(pnRt, "IconPianoBox", new Vector2(-68f, 32f), new Vector2(44f, 44f), 14f, new Color(1f, 1f, 1f, 0.08f), HvrGlassTheme.GlassRimHighlight, false);
            HvrGlassTheme.CreateIcon(pnIconBox, "IcoPiano", HvrIconKind.Sparkles, Vector2.zero, 24f, new Color(0.98f, 0.82f, 0.32f, 1f));
            HvrGlassTheme.CreateLabel(pnRt, "TitlePiano", "空间钢琴", new Vector2(0f, -12f), new Vector2(188f, 30f), 21, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            HvrGlassTheme.CreateLabel(pnRt, "SubPiano", "3D 钢琴 · 瀑布流音游", new Vector2(0f, -42f), new Vector2(188f, 22f), 14, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            // Register main Bento cards for UI Atlas #58 Staggered Reveal choreography
            _homeReveal?.RegisterItem(heroRt, 0.045f);
            _homeReveal?.RegisterItem(plRt, 0.045f);
            _homeReveal?.RegisterItem(dkRt, 0.045f);
            _homeReveal?.RegisterItem(pnRt, 0.045f);
        }

        private void BuildContinueWatchingSection(Transform parent)
        {
            HvrGlassTheme.CreateLabel(
                parent, "ContinueHeader", "继续观看",
                new Vector2(-380f, -116f), new Vector2(240f, 28f),
                17, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary, FontStyle.Bold);

            HvrGlassTheme.CreateButton(
                parent, "BtnRefreshRecent", "刷新片库", HvrIconKind.Reload,
                new Vector2(436f, -116f), new Vector2(126f, 34f), 14,
                () =>
                {
                    RefreshCatalogLists();
                    ShowToast("已刷新最近观看列表", false, 2.0f);
                },
                HvrButtonStyle.Borderless);

            var stripGo = new GameObject("ContinueWatchingStrip");
            stripGo.transform.SetParent(parent, false);
            var stripRt = stripGo.AddComponent<RectTransform>();
            stripRt.anchorMin = new Vector2(0.5f, 0.5f);
            stripRt.anchorMax = new Vector2(0.5f, 0.5f);
            stripRt.anchoredPosition = new Vector2(0f, -190f);
            stripRt.sizeDelta = new Vector2(1000f, 118f);
            _recentStripContainer = stripRt;
            _homeReveal?.RegisterItem(stripRt, 0.045f);
        }

        private void RebuildContinueWatchingStrip()
        {
            if (_recentStripContainer == null || _catalog == null) return;
            for (int i = _recentStripContainer.childCount - 1; i >= 0; i--)
            {
                Destroy(_recentStripContainer.GetChild(i).gameObject);
            }

            if (_catalog.RecentVideos.Count == 0)
            {
                RectTransform emptyCard = HvrGlassTheme.CreateGlassPanel(
                    _recentStripContainer, "EmptyRecentCard", Vector2.zero, new Vector2(1000f, 102f), 20f,
                    new Color(1f, 1f, 1f, 0.04f), new Color(1f, 1f, 1f, 0.09f), false);

                HvrGlassTheme.CreateLabel(
                    emptyCard, "EmptyTip", "暂无最近观看记录 · 点击右侧挑选本地视频即可自动记住进度与 3D 参数",
                    new Vector2(-106f, 0f), new Vector2(680f, 32f),
                    17, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

                HvrGlassTheme.CreateButton(
                    emptyCard, "BtnEmptyPick", "挑选本地影片", HvrIconKind.Play,
                    new Vector2(368f, 0f), new Vector2(178f, 44f), 16,
                    () => _controller?.PickVideoAndLaunchPlayer(),
                    HvrButtonStyle.AccentPill);
                return;
            }

            int maxShow = Math.Min(3, _catalog.RecentVideos.Count);
            float cardW = 318f;
            float spacing = 22f;
            float totalW = maxShow * cardW + (maxShow - 1) * spacing;
            float startX = -totalW * 0.5f + cardW * 0.5f;

            Color[] cardTints =
            {
                new Color(0.24f, 0.54f, 0.86f, 0.24f),
                new Color(0.50f, 0.36f, 0.78f, 0.22f),
                new Color(0.20f, 0.62f, 0.64f, 0.22f)
            };

            for (int i = 0; i < maxShow; i++)
            {
                VrRecentVideoEntry video = _catalog.RecentVideos[i];
                string pathCopy = video.FilePath;
                float x = startX + i * (cardW + spacing);

                var cardBtn = HvrGlassTheme.CreateButton(
                    _recentStripContainer, $"RecentCard_{i}", string.Empty, HvrIconKind.None,
                    new Vector2(x, 0f), new Vector2(cardW, 104f), 16,
                    () => _controller?.LaunchPlayerWithVideo(pathCopy),
                    HvrButtonStyle.GlassCard,
                    false,
                    TextAnchor.MiddleLeft,
                    cardTints[i % cardTints.Length]);

                RectTransform crt = cardBtn.Rect;
                string title = HvrGlassTheme.Truncate(video.DisplayTitle, 20);
                float ratio = video.DurationSeconds > 1.0
                    ? Mathf.Clamp01((float)(video.LastPositionSeconds / video.DurationSeconds))
                    : 0f;
                string timeStr = video.DurationSeconds > 1.0
                    ? $"续播 {HvrGlassTheme.FormatTime(video.LastPositionSeconds)}  ·  {Mathf.RoundToInt(ratio * 100f)}%"
                    : "立即播放";

                HvrGlassTheme.CreateLabel(crt, "RecTitle", title, new Vector2(-12f, 20f), new Vector2(266f, 28f), 18, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
                HvrGlassTheme.CreateLabel(crt, "RecMeta", timeStr, new Vector2(-12f, -8f), new Vector2(266f, 22f), 14, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

                // Sleek 4px progress track at bottom
                RectTransform track = HvrGlassTheme.CreateGlassPanel(crt, "ProgTrack", new Vector2(0f, -34f), new Vector2(282f, 4.5f), 2.2f, new Color(1f, 1f, 1f, 0.14f), Color.clear, false);
                var fillGo = new GameObject("ProgFill");
                fillGo.transform.SetParent(track, false);
                var fillRt = fillGo.AddComponent<RectTransform>();
                fillRt.anchorMin = new Vector2(0f, 0f);
                fillRt.anchorMax = new Vector2(Mathf.Max(0.04f, ratio), 1f);
                fillRt.offsetMin = Vector2.zero;
                fillRt.offsetMax = Vector2.zero;
                fillGo.AddComponent<Image>().raycastTarget = false;
                fillGo.AddComponent<HvrGlassGraphic>().Configure(HvrGlassTheme.AccentPrimary, 2.2f, Color.clear, 0f);
            }
        }
    }
}
