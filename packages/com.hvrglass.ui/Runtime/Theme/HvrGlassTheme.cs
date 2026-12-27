using System;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    public enum HvrButtonStyle
    {
        /// <summary>visionOS Ornament 风格：常态透明无框，悬停浮现通透玻璃胶囊，选中亮柔和冰蓝</summary>
        Borderless = 0,
        /// <summary>填充玻璃胶囊：次级独立按钮、芯片胶囊</summary>
        FilledPill = 1,
        /// <summary>大圆角空间卡片：空间主页入口、续播卡、磁贴</summary>
        GlassCard = 2,
        /// <summary>主强调胶囊：如「▶ 3D影院」「搜索」等单一视觉焦点</summary>
        AccentPill = 3
    }

    /// <summary>
    /// HVR Spatial OS 统一视觉设计 Token 与控件工厂（vr-home 与 vr-player 100% 共享）：
    /// 面向华为 VR Glass CV10 短焦折叠光路调优的「极简暗色磨砂玻璃 + 柔和冰蓝强调色」体系。
    /// </summary>
    public static class HvrGlassTheme
    {
        // ---- Obsidian Frosted Glass Surfaces (Linear-calibrated for CV10 Pancake Optics) ----
        public static readonly Color GlassBasePrimary = new Color(0.042f, 0.055f, 0.082f, 0.90f);     // Deep obsidian glass
        public static readonly Color GlassBaseElevated = new Color(0.068f, 0.088f, 0.128f, 0.92f);    // Elevated obsidian glass
        public static readonly Color GlassCardBg = new Color(0.052f, 0.068f, 0.102f, 0.86f);          // Deep spatial card
        public static readonly Color GlassSubtleFill = new Color(0.145f, 0.180f, 0.245f, 0.56f);      // Subtle dark slate pill (no white haze in Linear!)
        public static readonly Color GlassHoverFill = new Color(0.215f, 0.275f, 0.370f, 0.76f);       // Crisp glass hover
        public static readonly Color GlassPressedFill = new Color(0.220f, 0.560f, 0.780f, 0.58f);     // Soft ice-blue press
        public static readonly Color GlassSelectedFill = new Color(0.180f, 0.450f, 0.660f, 0.54f);    // Active ice-blue pill

        public static readonly Color GlassRimHighlight = new Color(1.0f, 1.0f, 1.0f, 0.14f);
        public static readonly Color GlassRimHover = new Color(1.0f, 1.0f, 1.0f, 0.26f);
        public static readonly Color GlassRimAccent = new Color(0.353f, 0.784f, 0.980f, 0.52f);
        public static readonly Color GlassRimEmerald = new Color(0.204f, 0.827f, 0.600f, 0.50f);
        public static readonly Color DividerLine = new Color(1.0f, 1.0f, 1.0f, 0.10f);

        // ---- Restrained Typography & Accents ----
        public static readonly Color TextPrimary = new Color(0.957f, 0.969f, 0.984f, 1.0f);           // #F4F7FB
        public static readonly Color TextSecondary = new Color(0.580f, 0.639f, 0.722f, 1.0f);         // #94A3B8
        public static readonly Color TextMuted = new Color(0.455f, 0.518f, 0.610f, 1.0f);
        public static readonly Color AccentPrimary = new Color(0.353f, 0.784f, 0.980f, 1.0f);         // #5AC8FA
        public static readonly Color AccentSoftText = new Color(0.478f, 0.839f, 1.0f, 1.0f);          // #7AD6FF
        public static readonly Color StatusEmerald = new Color(0.204f, 0.827f, 0.600f, 1.0f);         // #34D399
        public static readonly Color StatusWarning = new Color(0.984f, 0.749f, 0.286f, 1.0f);
        public static readonly Color StatusDanger = new Color(0.973f, 0.443f, 0.443f, 1.0f);          // #F87171

        public const float RadiusCard = 22f;
        public const float RadiusTile = 16f;
        public const float RadiusPill = 999f;

        public sealed class GlassButtonRefs
        {
            public GameObject Root;
            public RectTransform Rect;
            public HvrSpatialButton Button;
            public HvrGlassGraphic Glass;
            public Image Icon;
            public Text Label;
            public Image ActiveDot;

            public void SetSelected(bool selected)
            {
                if (Button != null) Button.SetSelected(selected);
                if (ActiveDot != null) ActiveDot.enabled = selected;
                if (Label != null) Label.color = selected ? AccentSoftText : TextPrimary;
                if (Icon != null) Icon.color = selected ? AccentPrimary : TextPrimary;
            }

            public void SetLabel(string text)
            {
                if (Label != null) Label.text = text ?? string.Empty;
            }

            public void SetIcon(HvrIconKind kind)
            {
                if (Icon == null) return;
                Sprite sp = HvrGlassIconAtlas.GetIcon(kind);
                Icon.sprite = sp;
                Icon.enabled = sp != null;
            }

            public void SetIconColor(Color c)
            {
                if (Icon != null) Icon.color = c;
            }
        }

        public static RectTransform CreateGlassPanel(
            Transform parent,
            string name,
            Vector2 anchoredPos,
            Vector2 size,
            float cornerRadius = RadiusCard,
            Color? bgColor = null,
            Color? rimColor = null,
            bool raycastTarget = true,
            Color? accentGlow = null,
            float accentGlowStrength = 0f)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);

            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            var img = go.AddComponent<Image>();
            img.raycastTarget = raycastTarget;

            var glass = go.AddComponent<HvrGlassGraphic>();
            glass.Configure(
                bgColor ?? GlassBasePrimary,
                cornerRadius,
                rimColor ?? GlassRimHighlight,
                1.25f,
                accentGlow,
                accentGlowStrength);

            return rt;
        }

        public static RectTransform CreateDivider(Transform parent, string name, Vector2 anchoredPos, Vector2 size)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            var img = go.AddComponent<Image>();
            img.color = DividerLine;
            img.raycastTarget = false;
            return rt;
        }

        public static Image CreateIcon(
            Transform parent,
            string name,
            HvrIconKind kind,
            Vector2 anchoredPos,
            float size,
            Color? color = null)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = new Vector2(size, size);

            var img = go.AddComponent<Image>();
            img.sprite = HvrGlassIconAtlas.GetIcon(kind);
            img.preserveAspect = true;
            img.color = color ?? TextPrimary;
            img.raycastTarget = false;
            return img;
        }

        public static Text CreateLabel(
            Transform parent,
            string name,
            string text,
            Vector2 anchoredPos,
            Vector2 size,
            int fontSize,
            TextAnchor alignment = TextAnchor.MiddleLeft,
            Color? color = null,
            FontStyle style = FontStyle.Normal,
            bool richText = true,
            HorizontalWrapMode hWrap = HorizontalWrapMode.Wrap)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);

            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            var txt = go.AddComponent<Text>();
            txt.font = HvrFontUtils.GetBuiltinDefaultFont();
            txt.text = text ?? string.Empty;
            txt.fontSize = fontSize;
            txt.fontStyle = style;
            txt.alignment = alignment;
            txt.color = color ?? TextPrimary;
            txt.supportRichText = richText;
            txt.horizontalOverflow = hWrap;
            txt.verticalOverflow = VerticalWrapMode.Truncate;
            txt.raycastTarget = false;
            return txt;
        }

        public static GlassButtonRefs CreateButton(
            Transform parent,
            string name,
            string label,
            HvrIconKind icon,
            Vector2 anchoredPos,
            Vector2 size,
            int fontSize,
            UnityAction onClick,
            HvrButtonStyle style = HvrButtonStyle.FilledPill,
            bool showActiveDot = false,
            TextAnchor labelAlignment = TextAnchor.MiddleCenter,
            Color? cardAccentGlow = null)
        {
            var btnGo = new GameObject(name);
            btnGo.transform.SetParent(parent, false);

            var rt = btnGo.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            var bg = btnGo.AddComponent<Image>();
            bg.raycastTarget = true;

            float radius = style == HvrButtonStyle.GlassCard ? RadiusCard : (size.y * 0.5f);
            var glass = btnGo.AddComponent<HvrGlassGraphic>();
            var spatialBtn = btnGo.AddComponent<HvrSpatialButton>();
            spatialBtn.ConfigureStyle(style, radius, cardAccentGlow);

            if (onClick != null)
            {
                spatialBtn.OnClicked.AddListener(onClick);
            }

            bool hasIcon = icon != HvrIconKind.None;
            bool hasLabel = !string.IsNullOrEmpty(label);

            Image iconImg = null;
            if (hasIcon)
            {
                bool compactBtn = hasLabel && size.x <= 136f;
                float iconSz = Mathf.Clamp(size.y * (compactBtn ? 0.40f : 0.44f), 16f, 30f);
                float iconX = hasLabel
                    ? (compactBtn ? (-size.x * 0.5f + 19f) : (labelAlignment == TextAnchor.MiddleLeft ? (-size.x * 0.5f + 22f) : (-size.x * 0.5f + 24f)))
                    : 0f;
                iconImg = CreateIcon(btnGo.transform, "Icon", icon, new Vector2(iconX, 0f), iconSz, TextPrimary);
            }

            Text txt = null;
            if (hasLabel)
            {
                bool compactBtn = hasIcon && size.x <= 136f;
                var lblGo = new GameObject("Label");
                lblGo.transform.SetParent(btnGo.transform, false);
                var lblRt = lblGo.AddComponent<RectTransform>();
                lblRt.anchorMin = Vector2.zero;
                lblRt.anchorMax = Vector2.one;
                float leftPad = hasIcon ? (compactBtn ? 33f : 42f) : 10f;
                float rightPad = compactBtn ? -6f : -10f;
                lblRt.offsetMin = new Vector2(leftPad, 2f);
                lblRt.offsetMax = new Vector2(rightPad, -2f);

                txt = lblGo.AddComponent<Text>();
                txt.font = HvrFontUtils.GetBuiltinDefaultFont();
                txt.text = label;
                txt.fontSize = fontSize;
                txt.alignment = hasIcon && labelAlignment == TextAnchor.MiddleCenter ? TextAnchor.MiddleLeft : labelAlignment;
                txt.color = style == HvrButtonStyle.AccentPill ? AccentSoftText : TextPrimary;
                txt.supportRichText = true;
                txt.horizontalOverflow = size.y <= 54f ? HorizontalWrapMode.Overflow : HorizontalWrapMode.Wrap;
                txt.verticalOverflow = VerticalWrapMode.Truncate;
                txt.raycastTarget = false;
            }

            Image activeDot = null;
            if (showActiveDot)
            {
                var dotGo = new GameObject("ActiveDot");
                dotGo.transform.SetParent(btnGo.transform, false);
                var dotRt = dotGo.AddComponent<RectTransform>();
                dotRt.anchorMin = new Vector2(0.5f, 0f);
                dotRt.anchorMax = new Vector2(0.5f, 0f);
                dotRt.anchoredPosition = new Vector2(0f, 5f);
                dotRt.sizeDelta = new Vector2(5f, 5f);

                activeDot = dotGo.AddComponent<Image>();
                activeDot.color = AccentPrimary;
                activeDot.raycastTarget = false;
                var dotGlass = dotGo.AddComponent<HvrGlassGraphic>();
                dotGlass.Configure(AccentPrimary, 2.5f, Color.clear, 0f);
                activeDot.enabled = false;
            }

            return new GlassButtonRefs
            {
                Root = btnGo,
                Rect = rt,
                Button = spatialBtn,
                Glass = glass,
                Icon = iconImg,
                Label = txt,
                ActiveDot = activeDot
            };
        }

        public static string FormatTime(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0.0)
            {
                return "00:00";
            }

            TimeSpan ts = TimeSpan.FromSeconds(seconds);
            if (ts.TotalHours >= 1.0)
            {
                return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
            }
            return $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }

        public static string Truncate(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text ?? string.Empty;
            return text.Substring(0, Math.Max(3, maxChars - 1)) + "…";
        }
    }
}
