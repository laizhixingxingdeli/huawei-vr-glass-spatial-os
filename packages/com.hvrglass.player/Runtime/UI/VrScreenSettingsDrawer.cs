using System;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Core;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.Player.UI
{
    /// <summary>
    /// HVR Spatial OS 3D 影院专属三级分级抽屉（立体与投影 / 画面与巨幕 / 光影与色彩）：
    /// - 彻底告别 16 滑块同屏堆叠，高频项一眼直达，极客微调收纳于可折叠「高级微调 ▾」；
    /// - 拖动任意滑块时自动触发 16% 幽灵透视模式（Ghost Transparency），实时透视背后 3D 画面效果；
    /// - 硬件级近视配平 / IPD / 超采样 / 语音与 6DoF 标定直通共享全局控制中心。
    /// </summary>
    public sealed class VrScreenSettingsDrawer : MonoBehaviour
    {
        public enum DrawerTab
        {
            StereoProjection = 0,
            ScreenSpace = 1,
            OpticsColor = 2
        }

        private static readonly float[] FisheyeFovPresets = { 180f, 190f, 200f, 220f };

        private VrVideoProjectionRig _rig;
        private HvrCinemaPlayerController _controller;
        private HvrCanvasFader _hostFader;
        private DrawerTab _activeTab = DrawerTab.StereoProjection;

        private HvrGlassTheme.GlassButtonRefs _tabStereoBtn;
        private HvrGlassTheme.GlassButtonRefs _tabScreenBtn;
        private HvrGlassTheme.GlassButtonRefs _tabColorBtn;

        private GameObject _paneStereo;
        private GameObject _paneScreen;
        private GameObject _paneColor;

        // Tab 1: Stereo & Projection
        private readonly HvrGlassTheme.GlassButtonRefs[] _projBtns = new HvrGlassTheme.GlassButtonRefs[5];
        private readonly HvrGlassTheme.GlassButtonRefs[] _stereoBtns = new HvrGlassTheme.GlassButtonRefs[3];
        private HvrGlassTheme.GlassButtonRefs _btnSwapEyes;
        private HvrGlassTheme.GlassButtonRefs _btnAutofocus;
        private HvrGlassTheme.GlassButtonRefs _btnSingleEye;
        private HvrGlassSlider _convSlider;
        private Text _convVal;
        private HvrGlassSlider _zoomSlider;
        private Text _zoomVal;
        private HvrGlassSlider _verticalSlider;
        private Text _verticalVal;
        private HvrGlassSlider _fisheyeSlider;
        private Text _fisheyeVal;
        private HvrGlassTheme.GlassButtonRefs _fisheyePresetBtn;

        // Tab 2: Screen & Space
        private HvrGlassSlider _distSlider;
        private Text _distVal;
        private HvrGlassSlider _widthSlider;
        private Text _widthVal;
        private HvrGlassSlider _curveSlider;
        private Text _curveVal;
        private HvrGlassTheme.GlassButtonRefs _reclinePresetBtn;
        private HvrGlassTheme.GlassButtonRefs _envThemeBtn;
        private HvrGlassSlider _pitchSlider;
        private Text _pitchVal;
        private HvrGlassSlider _rollSlider;
        private Text _rollVal;

        // Tab 3: Optics & Color
        private HvrGlassSlider _sharpnessSlider;
        private Text _sharpnessVal;
        private HvrGlassSlider _brightnessSlider;
        private Text _brightnessVal;
        private HvrGlassSlider _contrastSlider;
        private Text _contrastVal;
        private HvrGlassSlider _saturationSlider;
        private Text _saturationVal;
        private HvrGlassSlider _gammaSlider;
        private Text _gammaVal;

        private bool _isAnySliderDragging;

        public event Action OnAnyInteraction;
        public event Action OnCloseRequested;
        public event Action OnOpenSystemControlCenterRequested;
        public event Action OnOpenBinocularCalibrationRequested;

        public bool IsAnySliderDragging => _isAnySliderDragging;

        public void Build(
            Transform parent,
            VrVideoProjectionRig projectionRig,
            HvrCinemaPlayerController controller,
            HvrCanvasFader hostFader = null)
        {
            _rig = projectionRig;
            _controller = controller;
            _hostFader = hostFader;

            RectTransform card = HvrGlassTheme.CreateGlassPanel(
                parent,
                "SettingsDrawerCard",
                Vector2.zero,
                new Vector2(920f, 500f),
                28f,
                HvrGlassTheme.GlassBasePrimary,
                HvrGlassTheme.GlassRimHighlight,
                true);

            // Top Segmented Tab Bar (Y = +218)
            _tabStereoBtn = HvrGlassTheme.CreateButton(
                card, "TabStereo", "立体与投影", HvrIconKind.Cinema3D,
                new Vector2(-344f, 218f), new Vector2(154f, 40f), 16,
                () => SwitchTab(DrawerTab.StereoProjection), HvrButtonStyle.FilledPill, showActiveDot: true);

            _tabScreenBtn = HvrGlassTheme.CreateButton(
                card, "TabScreen", "画面与巨幕", HvrIconKind.Display,
                new Vector2(-180f, 218f), new Vector2(154f, 40f), 16,
                () => SwitchTab(DrawerTab.ScreenSpace), HvrButtonStyle.FilledPill, showActiveDot: true);

            _tabColorBtn = HvrGlassTheme.CreateButton(
                card, "TabColor", "光影与色彩", HvrIconKind.Sun,
                new Vector2(-16f, 218f), new Vector2(154f, 40f), 16,
                () => SwitchTab(DrawerTab.OpticsColor), HvrButtonStyle.FilledPill, showActiveDot: true);

            HvrGlassTheme.CreateButton(
                card, "BtnLaunchBinoWiz", "双目标定", HvrIconKind.Sparkles,
                new Vector2(154f, 218f), new Vector2(118f, 38f), 15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    OnOpenBinocularCalibrationRequested?.Invoke();
                },
                HvrButtonStyle.AccentPill);

            HvrGlassTheme.CreateButton(
                card, "BtnJumpControlCenter", "系统设置 ›", HvrIconKind.Sliders,
                new Vector2(292f, 218f), new Vector2(134f, 38f), 15,
                () =>
                {
                    OnAnyInteraction?.Invoke();
                    OnOpenSystemControlCenterRequested?.Invoke();
                },
                HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateButton(
                card, "BtnCloseSettings", string.Empty, HvrIconKind.Close,
                new Vector2(416f, 218f), new Vector2(40f, 40f), 16,
                () => OnCloseRequested?.Invoke(), HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateDivider(card, "TopDivider", new Vector2(0f, 188f), new Vector2(868f, 1.2f));

            // Content Area
            var bodyGo = new GameObject("TabBodyRoot");
            bodyGo.transform.SetParent(card, false);
            var bodyRt = bodyGo.AddComponent<RectTransform>();
            bodyRt.anchorMin = new Vector2(0.5f, 0.5f);
            bodyRt.anchorMax = new Vector2(0.5f, 0.5f);
            bodyRt.anchoredPosition = new Vector2(0f, -26f);
            bodyRt.sizeDelta = new Vector2(868f, 412f);

            BuildStereoTab(bodyRt);
            BuildScreenTab(bodyRt);
            BuildColorTab(bodyRt);

            SwitchTab(DrawerTab.StereoProjection);
            SyncFromRig();
        }

        public void SwitchTab(DrawerTab tab)
        {
            _activeTab = tab;
            if (_paneStereo != null) _paneStereo.SetActive(tab == DrawerTab.StereoProjection);
            if (_paneScreen != null) _paneScreen.SetActive(tab == DrawerTab.ScreenSpace);
            if (_paneColor != null) _paneColor.SetActive(tab == DrawerTab.OpticsColor);

            _tabStereoBtn?.SetSelected(tab == DrawerTab.StereoProjection);
            _tabScreenBtn?.SetSelected(tab == DrawerTab.ScreenSpace);
            _tabColorBtn?.SetSelected(tab == DrawerTab.OpticsColor);

            SyncFromRig();
            OnAnyInteraction?.Invoke();
        }

        private void BuildStereoTab(RectTransform parent)
        {
            var scroll = HvrGlassScrollView.Create(parent, "StereoScroll", Vector2.zero, new Vector2(868f, 412f));
            _paneStereo = scroll.gameObject;
            RectTransform c = scroll.Content;

            // Projection Row
            HvrGlassTheme.CreateLabel(c, "ProjHeading", "投影格式", new Vector2(0f, -18f), new Vector2(820f, 22f), 14, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            string[] projLabels = { "2D 巨幕", "180° 半球", "360° 全景", "180° 鱼眼", "EAC 立方" };
            VrProjectionMode[] projModes =
            {
                VrProjectionMode.Flat2D,
                VrProjectionMode.Hemisphere180,
                VrProjectionMode.Sphere360,
                VrProjectionMode.Fisheye180,
                VrProjectionMode.Eac360
            };
            for (int i = 0; i < 5; i++)
            {
                VrProjectionMode m = projModes[i];
                _projBtns[i] = HvrGlassTheme.CreateButton(
                    c, $"Proj_{i}", projLabels[i], HvrIconKind.None,
                    new Vector2(-328f + i * 164f, -52f), new Vector2(152f, 38f), 15,
                    () => { _controller?.SetProjectionModeManual(m); SyncFromRig(); OnAnyInteraction?.Invoke(); },
                    HvrButtonStyle.FilledPill, showActiveDot: true);
            }

            // Stereo & Comfort Row
            HvrGlassTheme.CreateLabel(c, "StereoHeading", "立体排布与护眼", new Vector2(0f, -92f), new Vector2(820f, 22f), 14, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            string[] stLabels = { "单目 2D", "左右 SBS", "上下 TB" };
            VrStereoMode[] stModes = { VrStereoMode.Mono, VrStereoMode.SideBySide, VrStereoMode.TopBottom };
            for (int i = 0; i < 3; i++)
            {
                VrStereoMode sm = stModes[i];
                _stereoBtns[i] = HvrGlassTheme.CreateButton(
                    c, $"Stereo_{i}", stLabels[i], HvrIconKind.None,
                    new Vector2(-346f + i * 124f, -126f), new Vector2(114f, 38f), 15,
                    () => { _controller?.SetStereoModeManual(sm); SyncFromRig(); OnAnyInteraction?.Invoke(); },
                    HvrButtonStyle.FilledPill, showActiveDot: true);
            }

            _btnSwapEyes = HvrGlassTheme.CreateButton(
                c, "BtnSwap", "眼序 L/R", HvrIconKind.Reload,
                new Vector2(36f, -126f), new Vector2(112f, 38f), 15,
                () => { _controller?.ToggleSwapEyes(); SyncFromRig(); OnAnyInteraction?.Invoke(); },
                HvrButtonStyle.FilledPill, showActiveDot: true);

            _btnAutofocus = HvrGlassTheme.CreateButton(
                c, "BtnAutofocus", "自动防斗鸡眼", HvrIconKind.Recenter,
                new Vector2(174f, -126f), new Vector2(146f, 38f), 15,
                () => { _controller?.ToggleAutofocus(); SyncFromRig(); OnAnyInteraction?.Invoke(); },
                HvrButtonStyle.FilledPill, showActiveDot: true);

            _btnSingleEye = HvrGlassTheme.CreateButton(
                c, "BtnSingleEye", "防晕单眼", HvrIconKind.Passthrough,
                new Vector2(326f, -126f), new Vector2(138f, 38f), 15,
                () => { _controller?.ToggleSingleEyeAntiStrain(); SyncFromRig(); OnAnyInteraction?.Invoke(); },
                HvrButtonStyle.FilledPill, showActiveDot: true);

            // Core sliders
            CreateSliderRow(c, "防斗鸡眼汇聚", -178f, -12f, 12f, 0f, out _convSlider, out _convVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.StereoConvergenceDeg = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            CreateSliderRow(c, "沉浸视野缩放", -228f, 0.55f, 1.40f, 1.0f, out _zoomSlider, out _zoomVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.DomeZoom = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            // Collapsible Advanced Stereo Group
            var advGroup = HvrGlassDisclosureGroup.Create(
                c, "AdvStereoGroup", "高级立体与鱼眼镜头微调",
                new Vector2(0f, -278f), 820f, 168f, startExpanded: false);
            advGroup.OnExpandedChanged += expanded => scroll.SetContentHeight(expanded ? 486f : 412f);

            Transform advRoot = advGroup.ContentRoot.transform;
            CreateSliderRow(advRoot, "垂直眼高对齐", 54f, -4f, 4f, 0f, out _verticalSlider, out _verticalVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.StereoVerticalDeg = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            CreateSliderRow(advRoot, "鱼眼镜头 FOV", 4f, 140f, 230f, 180f, out _fisheyeSlider, out _fisheyeVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.FisheyeFovDeg = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            _fisheyePresetBtn = HvrGlassTheme.CreateButton(
                advRoot, "BtnFisheyePreset", "鱼眼预设: 180°", HvrIconKind.None,
                new Vector2(-246f, -52f), new Vector2(210f, 38f), 15,
                CycleFisheyePreset, HvrButtonStyle.FilledPill, showActiveDot: true);

            HvrGlassTheme.CreateButton(
                advRoot, "BtnComfortPreset", "近景护眼 (+2.5°)", HvrIconKind.Sparkles,
                new Vector2(-20f, -52f), new Vector2(210f, 38f), 15,
                () =>
                {
                    if (_rig == null) return;
                    var s = _rig.ScreenSettings;
                    s.StereoConvergenceDeg = 2.5f;
                    s.DomeZoom = 0.90f;
                    _rig.SetScreenSettings(s);
                    NotifyChanged();
                },
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                advRoot, "BtnResetStereo", "归零立体基准", HvrIconKind.Reload,
                new Vector2(204f, -52f), new Vector2(190f, 38f), 15,
                () => { _controller?.ResetStereoComfort(); SyncFromRig(); OnAnyInteraction?.Invoke(); },
                HvrButtonStyle.Borderless);

            scroll.SetContentHeight(412f, resetScroll: true);
        }

        private void BuildScreenTab(RectTransform parent)
        {
            var scroll = HvrGlassScrollView.Create(parent, "ScreenScroll", Vector2.zero, new Vector2(868f, 412f));
            _paneScreen = scroll.gameObject;
            RectTransform c = scroll.Content;

            CreateSliderRow(c, "巨幕观看距离", -34f, 1.5f, 8.0f, 3.4f, out _distSlider, out _distVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.ScreenDistanceMeters = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            CreateSliderRow(c, "巨幕物理宽度", -86f, 1.6f, 8.0f, 3.6f, out _widthSlider, out _widthVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.ScreenWidthMeters = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            CreateSliderRow(c, "巨幕环绕曲率", -138f, 0f, 110f, 25f, out _curveSlider, out _curveVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.ScreenCurvatureDeg = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            _reclinePresetBtn = HvrGlassTheme.CreateButton(
                c, "BtnReclinePreset", "躺看: 坐姿 0°", HvrIconKind.Recline,
                new Vector2(-262f, -198f), new Vector2(248f, 40f), 15,
                () =>
                {
                    if (_rig == null) return;
                    var s = _rig.ScreenSettings;
                    float nextPitch = s.DomePitchOffsetDeg < 20f ? 35f : (s.DomePitchOffsetDeg < 70f ? 85f : 0f);
                    s.DomePitchOffsetDeg = nextPitch;
                    _rig.SetScreenSettings(s);
                    HvrPassthroughRuntimeBridge.SetReclinedMode(nextPitch > 20f);
                    NotifyChanged();
                },
                HvrButtonStyle.FilledPill, showActiveDot: true);

            _envThemeBtn = HvrGlassTheme.CreateButton(
                c, "BtnEnvTheme", "空间: 柔光影院", HvrIconKind.Moon,
                new Vector2(2f, -198f), new Vector2(240f, 40f), 15,
                CycleEnvironmentTheme, HvrButtonStyle.FilledPill, showActiveDot: true);

            HvrGlassTheme.CreateButton(
                c, "BtnRecenterNow", "立即重居中", HvrIconKind.Recenter,
                new Vector2(262f, -198f), new Vector2(220f, 40f), 15,
                () => { _controller?.TriggerRecenter(); OnAnyInteraction?.Invoke(); },
                HvrButtonStyle.Borderless);

            // Collapsible Advanced Posture Offsets
            var advGroup = HvrGlassDisclosureGroup.Create(
                c, "AdvScreenGroup", "高级视角仰角与滚转微调",
                new Vector2(0f, -254f), 820f, 118f, startExpanded: false);
            advGroup.OnExpandedChanged += expanded => scroll.SetContentHeight(expanded ? 430f : 412f);

            Transform advRoot = advGroup.ContentRoot.transform;
            CreateSliderRow(advRoot, "画面仰角基准", 26f, -60f, 89f, 0f, out _pitchSlider, out _pitchVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.DomePitchOffsetDeg = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            CreateSliderRow(advRoot, "水平滚转纠偏", -26f, -15f, 15f, 0f, out _rollSlider, out _rollVal, val =>
            {
                if (_rig == null) return;
                var s = _rig.ScreenSettings;
                s.DomeRollOffsetDeg = val;
                _rig.SetScreenSettings(s);
                NotifyChanged();
            });

            scroll.SetContentHeight(412f, resetScroll: true);
        }

        private void BuildColorTab(RectTransform parent)
        {
            var scroll = HvrGlassScrollView.Create(parent, "ColorScroll", Vector2.zero, new Vector2(868f, 412f));
            _paneColor = scroll.gameObject;
            RectTransform c = scroll.Content;

            HvrGlassTheme.CreateButton(
                c, "PresetStd", "标准原色", HvrIconKind.None,
                new Vector2(-304f, -34f), new Vector2(180f, 40f), 15,
                () => { _rig?.ResetImageSettings(); NotifyChanged(); },
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                c, "PresetSharp", "高清锐化 (0.65)", HvrIconKind.Sparkles,
                new Vector2(-102f, -34f), new Vector2(196f, 40f), 15,
                () =>
                {
                    if (_rig == null) return;
                    var img = _rig.ImageSettings;
                    img.Sharpness = 0.65f;
                    img.Contrast = 1.06f;
                    _rig.SetImageSettings(img);
                    NotifyChanged();
                },
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                c, "PresetNight", "夜间护眼", HvrIconKind.Moon,
                new Vector2(104f, -34f), new Vector2(180f, 40f), 15,
                () =>
                {
                    if (_rig == null) return;
                    var img = _rig.ImageSettings;
                    img.Brightness = -0.14f;
                    img.Contrast = 0.96f;
                    img.Gamma = 1.08f;
                    _rig.SetImageSettings(img);
                    NotifyChanged();
                },
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                c, "PresetResetAll", "重置全部参数", HvrIconKind.Reload,
                new Vector2(304f, -34f), new Vector2(184f, 40f), 15,
                () =>
                {
                    HvrPassthroughRuntimeBridge.SetReclinedMode(false);
                    _rig?.ResetScreenSettings();
                    _rig?.ResetImageSettings();
                    NotifyChanged();
                },
                HvrButtonStyle.Borderless);

            CreateSliderRow(c, "AMD CAS 锐化", -94f, 0.0f, 1.0f, 0.30f, out _sharpnessSlider, out _sharpnessVal, val =>
            {
                if (_rig == null) return;
                var img = _rig.ImageSettings;
                img.Sharpness = val;
                _rig.SetImageSettings(img);
                NotifyChanged();
            });

            CreateSliderRow(c, "画面亮度微调", -146f, -0.5f, 0.5f, 0f, out _brightnessSlider, out _brightnessVal, val =>
            {
                if (_rig == null) return;
                var img = _rig.ImageSettings;
                img.Brightness = val;
                _rig.SetImageSettings(img);
                NotifyChanged();
            });

            var advGroup = HvrGlassDisclosureGroup.Create(
                c, "AdvColorGroup", "高级色彩与伽马调校",
                new Vector2(0f, -204f), 820f, 168f, startExpanded: false);
            advGroup.OnExpandedChanged += expanded => scroll.SetContentHeight(expanded ? 430f : 412f);

            Transform advRoot = advGroup.ContentRoot.transform;
            CreateSliderRow(advRoot, "画面对比度", 52f, 0.5f, 2.0f, 1.0f, out _contrastSlider, out _contrastVal, val =>
            {
                if (_rig == null) return;
                var img = _rig.ImageSettings;
                img.Contrast = val;
                _rig.SetImageSettings(img);
                NotifyChanged();
            });

            CreateSliderRow(advRoot, "色彩饱和度", 0f, 0.0f, 2.0f, 1.0f, out _saturationSlider, out _saturationVal, val =>
            {
                if (_rig == null) return;
                var img = _rig.ImageSettings;
                img.Saturation = val;
                _rig.SetImageSettings(img);
                NotifyChanged();
            });

            CreateSliderRow(advRoot, "暗部伽马", -52f, 0.5f, 2.0f, 1.0f, out _gammaSlider, out _gammaVal, val =>
            {
                if (_rig == null) return;
                var img = _rig.ImageSettings;
                img.Gamma = val;
                _rig.SetImageSettings(img);
                NotifyChanged();
            });

            scroll.SetContentHeight(412f, resetScroll: true);
        }

        public void SyncFromRig()
        {
            if (_rig == null) return;

            VrScreenSettings s = _rig.ScreenSettings;
            VrImageSettings img = _rig.ImageSettings;

            int pIdx = (int)_rig.ProjectionMode;
            for (int i = 0; i < _projBtns.Length; i++) _projBtns[i]?.SetSelected(i == pIdx);
            int stIdx = (int)_rig.StereoMode;
            for (int i = 0; i < _stereoBtns.Length; i++) _stereoBtns[i]?.SetSelected(i == stIdx);

            if (_btnSwapEyes != null)
            {
                _btnSwapEyes.SetSelected(_rig.SwapEyes);
                _btnSwapEyes.SetLabel(_rig.SwapEyes ? "眼序 R/L" : "眼序 L/R");
            }

            if (_btnAutofocus != null && _controller != null)
            {
                bool afOn = _controller.IsAutofocusEnabled;
                _btnAutofocus.SetSelected(afOn);
                _btnAutofocus.SetLabel(afOn ? $"对焦 {_rig.AutoConvergenceOffsetDeg:+0.0;-0.0;0.0}°" : "自动防斗鸡眼");
            }

            if (_btnSingleEye != null)
            {
                bool single = _rig.StereoEyeOverride != VrStereoEyeOverride.AutoXrStereo;
                _btnSingleEye.SetSelected(single);
            }

            if (_convSlider != null && !_convSlider.IsDragging) _convSlider.SetValueWithoutNotify(s.StereoConvergenceDeg);
            if (_zoomSlider != null && !_zoomSlider.IsDragging) _zoomSlider.SetValueWithoutNotify(s.DomeZoom <= 0.01f ? 1.0f : s.DomeZoom);
            if (_verticalSlider != null && !_verticalSlider.IsDragging) _verticalSlider.SetValueWithoutNotify(s.StereoVerticalDeg);
            if (_fisheyeSlider != null && !_fisheyeSlider.IsDragging) _fisheyeSlider.SetValueWithoutNotify(s.FisheyeFovDeg);

            if (_distSlider != null && !_distSlider.IsDragging) _distSlider.SetValueWithoutNotify(s.ScreenDistanceMeters);
            if (_widthSlider != null && !_widthSlider.IsDragging) _widthSlider.SetValueWithoutNotify(s.ScreenWidthMeters);
            if (_curveSlider != null && !_curveSlider.IsDragging) _curveSlider.SetValueWithoutNotify(s.ScreenCurvatureDeg);
            if (_pitchSlider != null && !_pitchSlider.IsDragging) _pitchSlider.SetValueWithoutNotify(s.DomePitchOffsetDeg);
            if (_rollSlider != null && !_rollSlider.IsDragging) _rollSlider.SetValueWithoutNotify(s.DomeRollOffsetDeg);

            if (_sharpnessSlider != null && !_sharpnessSlider.IsDragging) _sharpnessSlider.SetValueWithoutNotify(img.Sharpness);
            if (_brightnessSlider != null && !_brightnessSlider.IsDragging) _brightnessSlider.SetValueWithoutNotify(img.Brightness);
            if (_contrastSlider != null && !_contrastSlider.IsDragging) _contrastSlider.SetValueWithoutNotify(img.Contrast);
            if (_saturationSlider != null && !_saturationSlider.IsDragging) _saturationSlider.SetValueWithoutNotify(img.Saturation);
            if (_gammaSlider != null && !_gammaSlider.IsDragging) _gammaSlider.SetValueWithoutNotify(img.Gamma);

            if (_fisheyePresetBtn != null)
            {
                string lensName = Mathf.Abs(s.FisheyeFovDeg - 190f) < 3f ? "190° RF5.2"
                    : (Mathf.Abs(s.FisheyeFovDeg - 200f) < 3f ? "200° MKX"
                    : (Mathf.Abs(s.FisheyeFovDeg - 220f) < 3f ? "220° VRCA" : $"{s.FisheyeFovDeg:F0}°"));
                _fisheyePresetBtn.SetLabel($"鱼眼预设: {lensName}");
                _fisheyePresetBtn.SetSelected(_rig.ProjectionMode == VrProjectionMode.Fisheye180);
            }

            if (_reclinePresetBtn != null)
            {
                string recTag = s.DomePitchOffsetDeg >= 70f ? $"平躺 +{s.DomePitchOffsetDeg:F0}°"
                    : (s.DomePitchOffsetDeg >= 20f ? $"半躺 +{s.DomePitchOffsetDeg:F0}°" : "坐姿 0°");
                _reclinePresetBtn.SetLabel($"躺看: {recTag}");
                _reclinePresetBtn.SetSelected(s.DomePitchOffsetDeg >= 20f || HvrPassthroughRuntimeBridge.IsReclinedMode);
            }

            if (_envThemeBtn != null)
            {
                HvrEnvironmentTheme t = !_rig.CinemaEnvironmentEnabled ? HvrEnvironmentTheme.PureBlack : HvrUiPreferences.EnvironmentTheme;
                string label = t == HvrEnvironmentTheme.DarkCinemaGlow ? "空间: 柔光影院"
                    : (t == HvrEnvironmentTheme.StarryVoid ? "空间: 极暗星穹" : "空间: 纯黑沉浸");
                _envThemeBtn.SetLabel(label);
                _envThemeBtn.SetSelected(t != HvrEnvironmentTheme.PureBlack);
            }

            UpdateValueTexts();
        }

        private void CycleFisheyePreset()
        {
            if (_rig == null) return;
            var s = _rig.ScreenSettings;
            int nextIdx = 0;
            for (int i = 0; i < FisheyeFovPresets.Length; i++)
            {
                if (s.FisheyeFovDeg < FisheyeFovPresets[i] - 1f)
                {
                    nextIdx = i;
                    break;
                }
            }
            s.FisheyeFovDeg = FisheyeFovPresets[nextIdx];
            _rig.SetScreenSettings(s);
            NotifyChanged();
        }

        private void CycleEnvironmentTheme()
        {
            if (_rig == null) return;
            HvrEnvironmentTheme next = (HvrEnvironmentTheme)(((int)HvrUiPreferences.EnvironmentTheme + 1) % 3);
            _rig.SetEnvironmentTheme(next);
            _controller?.PersistCurrentSettings();
            SyncFromRig();
            OnAnyInteraction?.Invoke();
        }

        private void NotifyChanged()
        {
            UpdateValueTexts();
            _controller?.PersistCurrentSettings();
            OnAnyInteraction?.Invoke();
        }

        private void UpdateValueTexts()
        {
            if (_rig == null) return;
            VrScreenSettings s = _rig.ScreenSettings;
            VrImageSettings img = _rig.ImageSettings;
            float zoom = s.DomeZoom <= 0.01f ? 1.0f : s.DomeZoom;

            if (_convVal != null) _convVal.text = $"{s.StereoConvergenceDeg:+0.0;-0.0;0.0}°";
            if (_zoomVal != null) _zoomVal.text = $"{zoom:F2}x";
            if (_verticalVal != null) _verticalVal.text = $"{s.StereoVerticalDeg:+0.0;-0.0;0.0}°";
            if (_fisheyeVal != null) _fisheyeVal.text = $"{s.FisheyeFovDeg:F0}°";

            if (_distVal != null) _distVal.text = $"{s.ScreenDistanceMeters:F1} m";
            if (_widthVal != null) _widthVal.text = $"{s.ScreenWidthMeters:F1} m";
            if (_curveVal != null) _curveVal.text = s.ScreenCurvatureDeg < 1f ? "平面" : $"{s.ScreenCurvatureDeg:F0}°";
            if (_pitchVal != null) _pitchVal.text = $"{s.DomePitchOffsetDeg:+0;-0;0}°";
            if (_rollVal != null) _rollVal.text = $"{s.DomeRollOffsetDeg:+0.0;-0.0;0.0}°";

            if (_sharpnessVal != null) _sharpnessVal.text = $"{Mathf.RoundToInt(img.Sharpness * 100f)}%";
            if (_brightnessVal != null) _brightnessVal.text = $"{img.Brightness:+0.00;-0.00;0.00}";
            if (_contrastVal != null) _contrastVal.text = $"{img.Contrast:F2}x";
            if (_saturationVal != null) _saturationVal.text = $"{img.Saturation:F2}x";
            if (_gammaVal != null) _gammaVal.text = $"{img.Gamma:F2}";
        }

        private void HandleSliderDragState(bool dragging)
        {
            _isAnySliderDragging = dragging;
            _hostFader?.SetGhostTransparent(dragging);
            OnAnyInteraction?.Invoke();
        }

        private void CreateSliderRow(
            Transform parent,
            string title,
            float yPos,
            float min,
            float max,
            float initial,
            out HvrGlassSlider slider,
            out Text valueLabel,
            Action<float> onChanged)
        {
            HvrGlassTheme.CreateLabel(
                parent, $"Lbl_{title}", title,
                new Vector2(-334f, yPos), new Vector2(148f, 30f), 16,
                TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary);

            slider = HvrGlassSlider.Create(
                parent, $"Slider_{title}",
                new Vector2(36f, yPos), new Vector2(548f, 34f), 8f,
                min, max, initial);
            slider.OnDragStateChanged += HandleSliderDragState;
            if (onChanged != null)
            {
                slider.OnValueChanged += onChanged;
            }

            valueLabel = HvrGlassTheme.CreateLabel(
                parent, $"Val_{title}", string.Empty,
                new Vector2(366f, yPos), new Vector2(96f, 30f), 16,
                TextAnchor.MiddleRight, HvrGlassTheme.AccentPrimary, FontStyle.Bold);
        }
    }
}
