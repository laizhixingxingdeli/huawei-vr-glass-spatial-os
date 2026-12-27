using System;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace HvrApps.VrHome.UI
{
    /// <summary>
    /// 面向华为 VR Glass (3200x1600 短焦折叠光路) 调优的 VR 空间桌面 UI 视觉工厂。
    /// 高对比暗玻璃基底 + 清晰青绿重点色，确保 ±25° 光学甜区内文字锐利、无泛白眩光。
    /// </summary>
    public static class VrHomeUiStyle
    {
        public static readonly Color DeckBackground = new Color(0.068f, 0.095f, 0.155f, 0.95f);
        public static readonly Color CardBackground = new Color(0.105f, 0.148f, 0.232f, 0.95f);
        public static readonly Color SubPanelBackground = new Color(0.082f, 0.118f, 0.190f, 0.93f);
        public static readonly Color TopBarBackground = new Color(0.052f, 0.078f, 0.130f, 0.97f);
        public static readonly Color BorderAccent = new Color(0.28f, 0.78f, 1.0f, 0.72f);
        public static readonly Color BorderSubtle = new Color(0.30f, 0.52f, 0.78f, 0.45f);

        public static readonly Color TextPrimary = new Color(0.95f, 0.98f, 1.0f, 1.0f);
        public static readonly Color TextSecondary = new Color(0.68f, 0.78f, 0.90f, 1.0f);
        public static readonly Color TextAccent = new Color(0.32f, 0.88f, 1.0f, 1.0f);
        public static readonly Color TextSuccess = new Color(0.30f, 0.96f, 0.64f, 1.0f);
        public static readonly Color TextWarning = new Color(1.0f, 0.76f, 0.34f, 1.0f);
        public static readonly Color TextDanger = new Color(1.0f, 0.44f, 0.44f, 1.0f);

        public sealed class SpatialButtonRefs
        {
            public GameObject Root;
            public RectTransform Rect;
            public HvrSpatialButton Button;
            public Image Background;
            public Text Label;
            public Image ActiveIndicator;

            public void SetSelected(bool selected)
            {
                if (ActiveIndicator != null)
                {
                    ActiveIndicator.enabled = selected;
                }
                if (Label != null)
                {
                    Label.color = selected ? TextAccent : TextPrimary;
                }
            }

            public void SetLabel(string text)
            {
                if (Label != null)
                {
                    Label.text = text;
                }
            }
        }

        public static RectTransform CreatePanel(
            Transform parent,
            string name,
            Vector2 anchoredPos,
            Vector2 size,
            Color bgColor,
            bool withTopLine = true,
            bool raycastTarget = true)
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
            img.color = bgColor;
            img.raycastTarget = raycastTarget;

            if (withTopLine)
            {
                var lineGo = new GameObject("TopAccentLine");
                lineGo.transform.SetParent(go.transform, false);
                var lineRt = lineGo.AddComponent<RectTransform>();
                lineRt.anchorMin = new Vector2(0f, 1f);
                lineRt.anchorMax = new Vector2(1f, 1f);
                lineRt.pivot = new Vector2(0.5f, 1f);
                lineRt.anchoredPosition = Vector2.zero;
                lineRt.sizeDelta = new Vector2(0f, 2.5f);

                var lineImg = lineGo.AddComponent<Image>();
                lineImg.color = BorderAccent;
                lineImg.raycastTarget = false;
            }

            return rt;
        }

        public static Text CreateLabel(
            Transform parent,
            string name,
            string text,
            Vector2 anchoredPos,
            Vector2 size,
            int fontSize,
            TextAnchor alignment,
            Color color,
            bool richText = true)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);

            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            var txt = go.AddComponent<Text>();
            txt.font = HvrFontUtils.GetBuiltinDefaultFont();
            txt.text = text;
            txt.fontSize = fontSize;
            txt.alignment = alignment;
            txt.color = color;
            txt.supportRichText = richText;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            txt.verticalOverflow = VerticalWrapMode.Truncate;
            txt.raycastTarget = false;
            return txt;
        }

        public static SpatialButtonRefs CreateSpatialButton(
            Transform parent,
            string name,
            string label,
            Vector2 anchoredPos,
            Vector2 size,
            int fontSize,
            UnityAction onClick,
            bool withSelectionBar = false,
            TextAnchor labelAlignment = TextAnchor.MiddleCenter)
        {
            var btnGo = new GameObject(name);
            btnGo.transform.SetParent(parent, false);

            var rt = btnGo.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            var bg = btnGo.AddComponent<Image>();
            bg.raycastTarget = true;

            var spatialBtn = btnGo.AddComponent<HvrSpatialButton>();
            if (onClick != null)
            {
                spatialBtn.OnClicked.AddListener(onClick);
            }

            var lblGo = new GameObject("Label");
            lblGo.transform.SetParent(btnGo.transform, false);
            var lblRt = lblGo.AddComponent<RectTransform>();
            lblRt.anchorMin = Vector2.zero;
            lblRt.anchorMax = Vector2.one;
            lblRt.offsetMin = new Vector2(12f, 5f);
            lblRt.offsetMax = new Vector2(-12f, -5f);

            var txt = lblGo.AddComponent<Text>();
            txt.font = HvrFontUtils.GetBuiltinDefaultFont();
            txt.text = label;
            txt.fontSize = fontSize;
            txt.alignment = labelAlignment;
            txt.color = TextPrimary;
            txt.supportRichText = true;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            txt.verticalOverflow = VerticalWrapMode.Truncate;
            txt.raycastTarget = false;

            Image indicatorImg = null;
            if (withSelectionBar)
            {
                var indGo = new GameObject("ActiveIndicator");
                indGo.transform.SetParent(btnGo.transform, false);
                var indRt = indGo.AddComponent<RectTransform>();
                indRt.anchorMin = new Vector2(0.10f, 0f);
                indRt.anchorMax = new Vector2(0.90f, 0f);
                indRt.pivot = new Vector2(0.5f, 0f);
                indRt.anchoredPosition = new Vector2(0f, 2f);
                indRt.sizeDelta = new Vector2(0f, 3.5f);

                indicatorImg = indGo.AddComponent<Image>();
                indicatorImg.color = TextAccent;
                indicatorImg.raycastTarget = false;
                indicatorImg.enabled = false;
            }

            return new SpatialButtonRefs
            {
                Root = btnGo,
                Rect = rt,
                Button = spatialBtn,
                Background = bg,
                Label = txt,
                ActiveIndicator = indicatorImg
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

        public static string TruncateTitle(string title, int maxChars)
        {
            if (string.IsNullOrEmpty(title) || title.Length <= maxChars)
            {
                return title ?? string.Empty;
            }
            return title.Substring(0, Math.Max(4, maxChars - 1)) + "…";
        }
    }
}
