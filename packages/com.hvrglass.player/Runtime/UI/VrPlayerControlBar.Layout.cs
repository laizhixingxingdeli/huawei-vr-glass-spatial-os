using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.Player.UI
{
    public sealed partial class VrPlayerControlBar
    {
        private void BuildSpatialHudHierarchy()
        {
            _hudRigRoot = new GameObject("HvrPlayerSpatialOsHudRig");
            _hudRigRoot.transform.SetParent(transform, false);
            _sweetSpotFollow = _hudRigRoot.AddComponent<HvrSweetSpotCanvasFollow>();
            _sweetSpotFollow.SetCustomDistance(OptimalReadingDistanceMeters);

            // 1. 极简两层暗色磨砂玻璃播控胶囊 (940x168)
            _controlBarCanvasGo = CreateWorldCanvas(
                "ControlBarCanvas", _hudRigRoot.transform,
                new Vector2(940f, 168f), new Vector3(0f, -0.21f, 0f),
                Vector3.zero, interactive: true, sortingOrder: 24);
            _controlBarFader = _controlBarCanvasGo.AddComponent<HvrCanvasFader>();
            _controlBarFader.EnsureInit(_controlBarCanvasGo.GetComponent<RectTransform>(), disableWhenHidden: true);
            BuildControlBarContents(_controlBarCanvasGo.transform);

            // 2. 共享系统胶囊 Dock（主页/影院/3D/电脑 | 语音/透视/控制中心）
            _systemDock = HvrUnifiedSystemDock.Create(
                _hudRigRoot.transform,
                new Vector3(0f, -0.385f, -0.02f),
                new Vector3(8f, 0f, 0f),
                worldScale: 0.00120f,
                sortingOrder: 32);
            _systemDock.SetActiveApp(HvrActiveAppSlot.Cinema3D);
            _systemDock.OnHomeClicked += () => _controller?.ReturnToVrHome();
            _systemDock.OnBrowserClicked += () => _controller?.RequestOpenBrowser();
            _systemDock.OnCinema3DClicked += ToggleBrowserDrawer;
            _systemDock.OnDesktopMirrorClicked += () => _controller?.RequestOpenDesktopMirror();
            _systemDock.OnVoiceClicked += () => { ResetIdleTimer(); _controller?.ToggleVoiceListening(); };
            _systemDock.OnPassthroughClicked += () => { ResetIdleTimer(); _controller?.CyclePassthroughMode(); };
            _systemDock.OnControlCenterClicked += ToggleControlCenter;

            // 3. 上方可展开抽屉（片库 / 3D 立体与画质）
            _drawerCanvasGo = CreateWorldCanvas(
                "DrawerCanvas", _hudRigRoot.transform,
                new Vector2(960f, 504f), new Vector3(0f, 0.25f, 0.02f),
                Vector3.zero, interactive: true, sortingOrder: 26);
            _drawerFader = _drawerCanvasGo.AddComponent<HvrCanvasFader>();
            _drawerFader.EnsureInit(_drawerCanvasGo.GetComponent<RectTransform>(), disableWhenHidden: true);

            GameObject browserHost = new GameObject("MediaBrowserPanel");
            browserHost.transform.SetParent(_drawerCanvasGo.transform, false);
            _browserPanel = browserHost.AddComponent<VrMediaBrowserPanel>();
            _browserPanel.Build(browserHost.transform, _controller != null ? _controller.MemoryStore : null);
            _browserPanel.OnVideoFileSelected += path => _controller?.OpenVideo(path);
            _browserPanel.OnRequestSystemFileDialog += () => _controller?.OpenSystemFileDialog();
            _browserPanel.OnRequestClipboardOnlineUrl += () => _controller?.OpenOnlineUrlFromClipboard();
            _browserPanel.OnCycleCookieSource += () => _controller != null ? _controller.CycleOnlineCookieSource() : VrBrowserCookieSource.None;
            _browserPanel.OnRequestTestPattern += () => _controller?.ActivateTestPattern();
            _browserPanel.OnCloseRequested += CloseDrawers;
            _browserPanel.OnAnyInteraction += ResetIdleTimer;

            GameObject settingsHost = new GameObject("ScreenSettingsDrawer");
            settingsHost.transform.SetParent(_drawerCanvasGo.transform, false);
            _settingsDrawer = settingsHost.AddComponent<VrScreenSettingsDrawer>();
            _settingsDrawer.Build(settingsHost.transform, _projectionRig, _controller, _drawerFader);
            _settingsDrawer.OnAnyInteraction += ResetIdleTimer;
            _settingsDrawer.OnCloseRequested += CloseDrawers;
            _settingsDrawer.OnOpenSystemControlCenterRequested += () => OpenControlCenterCategory(HvrSettingsCategory.DisplayComfort);
            _settingsDrawer.OnOpenBinocularCalibrationRequested += () => OpenBinocularCalibrationWizard(1);

            // 4. 共享全局控制中心（右下快捷控制浮岛 + 二级完整分级设置）
            if (_controller is IHvrControlCenterHost ccHost)
            {
                _controlCenter = HvrControlCenterPanel.Create(_hudRigRoot.transform, ccHost, worldScale: 0.00122f);
                _controlCenter.OnViewStateChanged += _ =>
                {
                    SyncControlBarOcclusionState();
                    RefreshDynamicPlaybackFields();
                };
            }

            // 5. 纯享模式短暂唤醒胶囊（无 PointerBridge，不拦截射线）
            _wakePillCanvasGo = CreateWorldCanvas(
                "WakeHintCanvas", _hudRigRoot.transform,
                new Vector2(540f, 44f), new Vector3(0f, -0.35f, 0f),
                Vector3.zero, interactive: false, sortingOrder: 30);
            _wakePillFader = _wakePillCanvasGo.AddComponent<HvrCanvasFader>();
            _wakePillFader.EnsureInit(_wakePillCanvasGo.GetComponent<RectTransform>(), disableWhenHidden: true);

            RectTransform pillCard = HvrGlassTheme.CreateGlassPanel(
                _wakePillCanvasGo.transform, "WakePillBg",
                Vector2.zero, new Vector2(540f, 44f), 22f,
                HvrGlassTheme.GlassBaseElevated, HvrGlassTheme.GlassRimHighlight, false);
            _wakePillText = HvrGlassTheme.CreateLabel(
                pillCard, "WakeHintText", string.Empty,
                Vector2.zero, new Vector2(508f, 32f), 16,
                TextAnchor.MiddleCenter, HvrGlassTheme.TextSecondary);
            _wakePillFader.SetVisible(false, immediate: true);

            SyncDrawerVisibility();
        }

        private void BuildControlBarContents(Transform canvasParent)
        {
            RectTransform card = HvrGlassTheme.CreateGlassPanel(
                canvasParent,
                "ControlBarGlass",
                Vector2.zero,
                new Vector2(940f, 168f),
                32f,
                HvrGlassTheme.GlassBasePrimary,
                HvrGlassTheme.GlassRimHighlight,
                true);

            // Row 1 (Y = +52): 标题 + 格式快捷胶囊 + 片库 + 3D画质 + 全局设置
            _titleText = HvrGlassTheme.CreateLabel(
                card, "TitleText", "VR 3D 影院",
                new Vector2(-264f, 52f), new Vector2(360f, 30f), 18,
                TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);

            _btnFormatPill = HvrGlassTheme.CreateButton(
                card, "BtnFormatPill", "2D · 单目 ▾", HvrIconKind.Cinema3D,
                new Vector2(24f, 52f), new Vector2(182f, 34f), 14,
                () =>
                {
                    OpenSettingsDrawerExplicit();
                    _settingsDrawer?.SwitchTab(VrScreenSettingsDrawer.DrawerTab.StereoProjection);
                },
                HvrButtonStyle.FilledPill, showActiveDot: true);

            _btnBrowser = HvrGlassTheme.CreateButton(
                card, "BtnBrowser", "片库", HvrIconKind.Library,
                new Vector2(174f, 52f), new Vector2(92f, 34f), 15,
                ToggleBrowserDrawer, HvrButtonStyle.Borderless, showActiveDot: true);

            _btnSettings = HvrGlassTheme.CreateButton(
                card, "BtnSettings", "画质", HvrIconKind.Sun,
                new Vector2(276f, 52f), new Vector2(92f, 34f), 15,
                ToggleSettingsDrawer, HvrButtonStyle.Borderless, showActiveDot: true);

            HvrGlassTheme.CreateButton(
                card, "BtnControlCenterTop", "设置", HvrIconKind.Sliders,
                new Vector2(382f, 52f), new Vector2(96f, 34f), 15,
                ToggleControlCenter, HvrButtonStyle.FilledPill, showActiveDot: true);

            // Toast overlay softly floating above capsule
            _toastText = HvrGlassTheme.CreateLabel(
                card, "ToastBanner", string.Empty,
                new Vector2(0f, 106f), new Vector2(880f, 30f), 17,
                TextAnchor.MiddleCenter, HvrGlassTheme.TextPrimary);
            _toastText.gameObject.SetActive(false);

            // Row 2 (Y = +8): 宽幅时间轴进度条
            _currentTimeText = HvrGlassTheme.CreateLabel(
                card, "CurrentTime", "00:00",
                new Vector2(-416f, 8f), new Vector2(68f, 24f), 15,
                TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            _seekSlider = HvrGlassSlider.Create(
                card, "SeekBarSlider",
                new Vector2(0f, 8f), new Vector2(732f, 30f), 8f,
                0f, 1f, 0f);
            _seekSlider.OnDragStateChanged += dragging =>
            {
                ResetIdleTimer();
                if (!dragging && _backend != null)
                {
                    _backend.SeekNormalized(_seekSlider.NormalizedValue);
                }
            };
            _seekSlider.OnValueChanged += normalized =>
            {
                ResetIdleTimer();
                if (_backend != null && _currentTimeText != null)
                {
                    _currentTimeText.text = VrUiStyle.FormatTime(normalized * _backend.DurationSeconds);
                }
            };

            _durationTimeText = HvrGlassTheme.CreateLabel(
                card, "DurationTime", "00:00",
                new Vector2(416f, 8f), new Vector2(68f, 24f), 15,
                TextAnchor.MiddleRight, HvrGlassTheme.TextSecondary);

            // Row 3 (Y = -44): 左侧轻工具 | 居中 5 颗核心播控 | 右侧音量
            _btnSpeed = HvrGlassTheme.CreateButton(
                card, "BtnSpeed", "1x", HvrIconKind.None,
                new Vector2(-404f, -44f), new Vector2(64f, 38f), 15,
                () => { ResetIdleTimer(); _controller?.CyclePlaybackSpeed(); },
                HvrButtonStyle.Borderless, showActiveDot: true);

            _btnSubtitle = HvrGlassTheme.CreateButton(
                card, "BtnSubtitle", "字幕", HvrIconKind.None,
                new Vector2(-330f, -44f), new Vector2(68f, 38f), 15,
                () => { ResetIdleTimer(); _controller?.ToggleSubtitles(); },
                HvrButtonStyle.Borderless, showActiveDot: true);

            _btnAbLoop = HvrGlassTheme.CreateButton(
                card, "BtnAbLoop", "A-B", HvrIconKind.None,
                new Vector2(-258f, -44f), new Vector2(62f, 38f), 15,
                () => { ResetIdleTimer(); _controller?.CycleAbLoop(); },
                HvrButtonStyle.Borderless, showActiveDot: true);

            // Center 5 Hero Transport Buttons
            HvrGlassTheme.CreateButton(
                card, "BtnPrevVideo", string.Empty, HvrIconKind.Prev,
                new Vector2(-148f, -44f), new Vector2(46f, 44f), 16,
                () => { ResetIdleTimer(); _controller?.PlayPreviousVideo(); },
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateButton(
                card, "BtnSeekBack", "-10s", HvrIconKind.None,
                new Vector2(-84f, -44f), new Vector2(62f, 44f), 15,
                () => { ResetIdleTimer(); _controller?.SeekRelative(-10.0); },
                HvrButtonStyle.Borderless);

            _btnPlayPause = HvrGlassTheme.CreateButton(
                card, "BtnPlayPause", string.Empty, HvrIconKind.Play,
                new Vector2(0f, -44f), new Vector2(78f, 48f), 18,
                () => { ResetIdleTimer(); _controller?.TogglePlayPause(); },
                HvrButtonStyle.AccentPill, showActiveDot: true);

            HvrGlassTheme.CreateButton(
                card, "BtnSeekFwd", "+10s", HvrIconKind.None,
                new Vector2(84f, -44f), new Vector2(62f, 44f), 15,
                () => { ResetIdleTimer(); _controller?.SeekRelative(10.0); },
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateButton(
                card, "BtnNextVideo", string.Empty, HvrIconKind.Next,
                new Vector2(148f, -44f), new Vector2(46f, 44f), 16,
                () => { ResetIdleTimer(); _controller?.PlayNextVideo(); },
                HvrButtonStyle.Borderless);

            // Right compact volume control
            _btnMute = HvrGlassTheme.CreateButton(
                card, "BtnMute", string.Empty, HvrIconKind.Volume,
                new Vector2(262f, -44f), new Vector2(44f, 40f), 15,
                () => { ResetIdleTimer(); _controller?.ToggleMute(); },
                HvrButtonStyle.Borderless, showActiveDot: true);

            _volumeSlider = HvrGlassSlider.Create(
                card, "VolumeSlider",
                new Vector2(362f, -44f), new Vector2(142f, 30f), 7f,
                0f, 1f, 0.85f);
            _volumeSlider.OnValueChanged += vol =>
            {
                ResetIdleTimer();
                _controller?.SetVolume(vol);
            };
        }

        private static GameObject CreateWorldCanvas(
            string name,
            Transform parent,
            Vector2 sizeDelta,
            Vector3 localPos,
            Vector3 localEuler,
            bool interactive,
            int sortingOrder)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localRotation = Quaternion.Euler(localEuler);

            Canvas canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = sortingOrder;

            CanvasScaler scaler = go.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;

            if (interactive)
            {
                go.AddComponent<GraphicRaycaster>();
                go.AddComponent<HvrWorldCanvasPointerBridge>();
            }

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = sizeDelta;
            rt.localScale = Vector3.one * CanvasWorldScale;
            return go;
        }

        private static string TrimTitle(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            {
                return text ?? string.Empty;
            }
            return text.Substring(0, maxChars - 3) + "...";
        }
    }
}
