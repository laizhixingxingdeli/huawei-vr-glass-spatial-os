using System;
using HvrGlass.Core;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    public enum HvrActiveAppSlot
    {
        Home = 0,
        Browser = 1,
        Cinema3D = 2,
        DesktopMirror = 3
    }

    /// <summary>
    /// 全系统唯一共享底部磨砂玻璃胶囊 Dock（vr-home 与 vr-player 100% 统一）：
    /// 常态仅呈现 7 颗无框图标胶囊（主页 / 浏览器 / 3D影院 / 电脑屏 | 语音AI / 透视 / 控制中心），
    /// 悬停时浮现柔和追光玻璃，选中时在下方亮起极细冰蓝指示点。
    /// </summary>
    public sealed class HvrUnifiedSystemDock : MonoBehaviour
    {
        private HvrCanvasFader _fader;
        private HvrSlidingPillIndicator _activeSlotIndicator;
        private HvrGlassTheme.GlassButtonRefs _btnHome;
        private HvrGlassTheme.GlassButtonRefs _btnBrowser;
        private HvrGlassTheme.GlassButtonRefs _btnCinema3D;
        private HvrGlassTheme.GlassButtonRefs _btnDesktop;
        private HvrGlassTheme.GlassButtonRefs _btnVoice;
        private HvrGlassTheme.GlassButtonRefs _btnPassthrough;
        private HvrGlassTheme.GlassButtonRefs _btnControlCenter;
        private HvrSpatialButton[] _dockButtons;
        private int _lastHoveredDockIndex = -1;
        private bool _hasSetActiveAppOnce;

        public event Action OnHomeClicked;
        public event Action OnBrowserClicked;
        public event Action OnCinema3DClicked;
        public event Action OnDesktopMirrorClicked;
        public event Action OnVoiceClicked;
        public event Action OnPassthroughClicked;
        public event Action OnControlCenterClicked;

        public HvrCanvasFader Fader => _fader;

        public static HvrUnifiedSystemDock Create(
            Transform parent,
            Vector3 localPos,
            Vector3 localEuler,
            float worldScale = 0.00126f,
            int sortingOrder = 35)
        {
            var canvasGo = new GameObject("HvrUnifiedSystemDockCanvas");
            canvasGo.transform.SetParent(parent, false);
            canvasGo.transform.localPosition = localPos;
            canvasGo.transform.localRotation = Quaternion.Euler(localEuler);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = sortingOrder;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;

            canvasGo.AddComponent<GraphicRaycaster>();
            canvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = canvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(616f, 68f);
            rt.localScale = Vector3.one * worldScale;

            var fader = canvasGo.AddComponent<HvrCanvasFader>();
            fader.EnsureInit(rt, disableWhenHidden: true);

            var dock = canvasGo.AddComponent<HvrUnifiedSystemDock>();
            dock._fader = fader;
            dock.BuildUi(rt);
            return dock;
        }

        private void BuildUi(RectTransform root)
        {
            RectTransform pill = HvrGlassTheme.CreateGlassPanel(
                root,
                "DockPillGlass",
                Vector2.zero,
                new Vector2(616f, 68f),
                34f,
                HvrGlassTheme.GlassBasePrimary,
                HvrGlassTheme.GlassRimHighlight,
                true);

            // Shared sliding ice-blue capsule behind the 4 app slots (UI Atlas #84 Sliding Tab Indicator)
            _activeSlotIndicator = HvrSlidingPillIndicator.Create(pill, "DockActiveSlidePill", 25f, null, null, 0);

            // Left App Group (4 compact borderless pills backed by the shared sliding pill indicator)
            _btnHome = HvrGlassTheme.CreateButton(pill, "DockHome", "主页", HvrIconKind.Home, new Vector2(-248f, 0f), new Vector2(88f, 50f), 16, () => OnHomeClicked?.Invoke(), HvrButtonStyle.Borderless, true);
            _btnBrowser = HvrGlassTheme.CreateButton(pill, "DockBrowser", "影院", HvrIconKind.Browser, new Vector2(-156f, 0f), new Vector2(88f, 50f), 16, () => OnBrowserClicked?.Invoke(), HvrButtonStyle.Borderless, true);
            _btnCinema3D = HvrGlassTheme.CreateButton(pill, "DockCinema3D", "3D", HvrIconKind.Cinema3D, new Vector2(-66f, 0f), new Vector2(84f, 50f), 16, () => OnCinema3DClicked?.Invoke(), HvrButtonStyle.Borderless, true);
            _btnDesktop = HvrGlassTheme.CreateButton(pill, "DockDesktop", "电脑", HvrIconKind.Desktop, new Vector2(22f, 0f), new Vector2(86f, 50f), 16, () => OnDesktopMirrorClicked?.Invoke(), HvrButtonStyle.Borderless, true);
            _btnHome.Button.UseExternalSelectionPill = true;
            _btnBrowser.Button.UseExternalSelectionPill = true;
            _btnCinema3D.Button.UseExternalSelectionPill = true;
            _btnDesktop.Button.UseExternalSelectionPill = true;

            // Subtle glass divider
            HvrGlassTheme.CreateDivider(pill, "DockDivider", new Vector2(74f, 0f), new Vector2(1.5f, 30f));

            // Right System Group (3 pure icon pills for maximum calm clarity)
            _btnVoice = HvrGlassTheme.CreateButton(pill, "DockVoice", string.Empty, HvrIconKind.Mic, new Vector2(114f, 0f), new Vector2(52f, 50f), 16, () => OnVoiceClicked?.Invoke(), HvrButtonStyle.Borderless, true);
            _btnVoice.SetIconColor(HvrGlassTheme.StatusEmerald);

            _btnPassthrough = HvrGlassTheme.CreateButton(pill, "DockPassthrough", string.Empty, HvrIconKind.Passthrough, new Vector2(174f, 0f), new Vector2(52f, 50f), 16, () => OnPassthroughClicked?.Invoke(), HvrButtonStyle.Borderless, true);

            _btnControlCenter = HvrGlassTheme.CreateButton(pill, "DockControlCenter", "控制", HvrIconKind.Sliders, new Vector2(248f, 0f), new Vector2(88f, 50f), 16, () => OnControlCenterClicked?.Invoke(), HvrButtonStyle.Borderless, true);

            _dockButtons = new[]
            {
                _btnHome.Button,
                _btnBrowser.Button,
                _btnCinema3D.Button,
                _btnDesktop.Button,
                _btnVoice.Button,
                _btnPassthrough.Button,
                _btnControlCenter.Button
            };
        }

        private void Update()
        {
            if (_dockButtons == null || (_fader != null && !_fader.IsShown)) return;

            int hoveredIdx = -1;
            for (int i = 0; i < _dockButtons.Length; i++)
            {
                if (_dockButtons[i] != null && _dockButtons[i].IsHovered)
                {
                    hoveredIdx = i;
                    break;
                }
            }

            if (hoveredIdx == _lastHoveredDockIndex) return;
            _lastHoveredDockIndex = hoveredIdx;

            // UI Atlas #141 Dock Magnification (optics-safe restrained neighbor lift)
            for (int i = 0; i < _dockButtons.Length; i++)
            {
                HvrSpatialButton btn = _dockButtons[i];
                if (btn == null) continue;
                if (hoveredIdx < 0)
                {
                    btn.SetExternalHoverBoost(0f, 0f);
                }
                else
                {
                    int dist = Math.Abs(i - hoveredIdx);
                    if (dist == 0) btn.SetExternalHoverBoost(0.035f, -3.0f);
                    else if (dist == 1) btn.SetExternalHoverBoost(0.028f, -2.5f);
                    else btn.SetExternalHoverBoost(0f, 0f);
                }
            }
        }

        public void SetActiveApp(HvrActiveAppSlot activeSlot)
        {
            _btnHome?.SetSelected(activeSlot == HvrActiveAppSlot.Home);
            _btnBrowser?.SetSelected(activeSlot == HvrActiveAppSlot.Browser);
            _btnCinema3D?.SetSelected(activeSlot == HvrActiveAppSlot.Cinema3D);
            _btnDesktop?.SetSelected(activeSlot == HvrActiveAppSlot.DesktopMirror);

            RectTransform targetRt = activeSlot switch
            {
                HvrActiveAppSlot.Home => _btnHome?.Rect,
                HvrActiveAppSlot.Browser => _btnBrowser?.Rect,
                HvrActiveAppSlot.Cinema3D => _btnCinema3D?.Rect,
                HvrActiveAppSlot.DesktopMirror => _btnDesktop?.Rect,
                _ => _btnHome?.Rect
            };
            if (_activeSlotIndicator != null && targetRt != null)
            {
                _activeSlotIndicator.MoveTo(targetRt, immediate: !_hasSetActiveAppOnce);
                _hasSetActiveAppOnce = true;
            }
        }

        public void SyncSystemStates(bool voiceActive, HvrPassthroughMode ptMode, bool controlCenterOpen)
        {
            if (_btnVoice != null)
            {
                _btnVoice.SetSelected(voiceActive);
                _btnVoice.SetIconColor(voiceActive ? HvrGlassTheme.AccentPrimary : HvrGlassTheme.StatusEmerald);
            }
            if (_btnPassthrough != null)
            {
                _btnPassthrough.SetSelected(ptMode != HvrPassthroughMode.Off);
            }
            if (_btnControlCenter != null)
            {
                _btnControlCenter.SetSelected(controlCenterOpen);
            }
        }

        public void SetVisible(bool visible, bool immediate = false)
        {
            _fader?.SetVisible(visible, immediate);
        }
    }
}
