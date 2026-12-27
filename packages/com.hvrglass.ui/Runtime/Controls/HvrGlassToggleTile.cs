using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 一级快捷控制浮岛 2×2 圆角磨砂场景磁贴（图标 + 主标题 + 副状态标签 + 激活光晕）。
    /// </summary>
    public sealed class HvrGlassToggleTile : MonoBehaviour
    {
        private HvrSpatialButton _button;
        private HvrGlassGraphic _glass;
        private Image _icon;
        private Text _titleText;
        private Text _subtitleText;
        private Color _activeAccent = HvrGlassTheme.AccentPrimary;

        public HvrSpatialButton Button => _button;

        public static HvrGlassToggleTile Create(
            Transform parent,
            string name,
            HvrIconKind iconKind,
            string title,
            string subtitle,
            Vector2 anchoredPos,
            Vector2 size,
            UnityAction onClick,
            Color? activeAccent = null)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);

            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            go.AddComponent<Image>().raycastTarget = true;
            var glass = go.AddComponent<HvrGlassGraphic>();
            var btn = go.AddComponent<HvrSpatialButton>();
            btn.ConfigureStyle(HvrButtonStyle.GlassCard, HvrGlassTheme.RadiusTile);
            if (onClick != null) btn.OnClicked.AddListener(onClick);

            var tile = go.AddComponent<HvrGlassToggleTile>();
            tile._button = btn;
            tile._glass = glass;
            tile._activeAccent = activeAccent ?? HvrGlassTheme.AccentPrimary;

            float padX = -size.x * 0.5f + 26f;
            tile._icon = HvrGlassTheme.CreateIcon(
                go.transform,
                "TileIcon",
                iconKind,
                new Vector2(padX, size.y * 0.22f),
                24f,
                HvrGlassTheme.TextPrimary);

            tile._titleText = HvrGlassTheme.CreateLabel(
                go.transform,
                "TileTitle",
                title,
                new Vector2(0f, -size.y * 0.08f),
                new Vector2(size.x - 28f, 26f),
                18,
                TextAnchor.MiddleLeft,
                HvrGlassTheme.TextPrimary,
                FontStyle.Bold);

            tile._subtitleText = HvrGlassTheme.CreateLabel(
                go.transform,
                "TileSubtitle",
                subtitle,
                new Vector2(0f, -size.y * 0.30f),
                new Vector2(size.x - 28f, 22f),
                14,
                TextAnchor.MiddleLeft,
                HvrGlassTheme.TextSecondary);

            return tile;
        }

        public void SetState(bool active, string subtitle = null, string title = null)
        {
            if (!string.IsNullOrEmpty(title) && _titleText != null) _titleText.text = title;
            if (subtitle != null && _subtitleText != null) _subtitleText.text = subtitle;

            _button?.SetSelected(active);
            if (_icon != null) _icon.color = active ? _activeAccent : HvrGlassTheme.TextPrimary;
            if (_titleText != null) _titleText.color = active ? HvrGlassTheme.TextPrimary : HvrGlassTheme.TextPrimary;
            if (_subtitleText != null) _subtitleText.color = active ? _activeAccent : HvrGlassTheme.TextSecondary;
            if (_glass != null)
            {
                Color glow = _activeAccent;
                glow.a = 0.24f;
                _glass.SetAccentGlow(glow, active ? 0.9f : 0f);
            }
        }
    }
}
