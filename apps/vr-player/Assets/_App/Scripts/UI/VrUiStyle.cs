using System;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace HvrApps.VrPlayer.UI
{
    /// <summary>
    /// 面向华为 VR Glass (3200x1600 短焦折叠光路) 调优的暗色影院空间 UI 构建工厂与配色系统。
    /// 统一复用 com.hvrglass.ui 的 HvrSpatialButton 与 HvrFontUtils，避免大片高白界面在短焦镜片内产生炫光。
    /// </summary>
    public static class VrUiStyle
    {
        public static readonly Color PanelBackground = new Color(0.05f, 0.075f, 0.12f, 0.91f);
        public static readonly Color SubPanelBackground = new Color(0.065f, 0.095f, 0.15f, 0.93f);
        public static readonly Color BorderAccent = new Color(0.22f, 0.62f, 0.92f, 0.45f);
        public static readonly Color TextPrimary = new Color(0.94f, 0.97f, 1.0f, 1.0f);
        public static readonly Color TextSecondary = new Color(0.68f, 0.77f, 0.88f, 1.0f);
        public static readonly Color TextAccent = new Color(0.36f, 0.88f, 0.96f, 1.0f);
        public static readonly Color TextSuccess = new Color(0.35f, 0.95f, 0.62f, 1.0f);
        public static readonly Color TextWarning = new Color(1.0f, 0.76f, 0.35f, 1.0f);
        public static readonly Color TextError = new Color(1.0f, 0.44f, 0.44f, 1.0f);
        public static readonly Color ActiveIndicatorColor = new Color(0.24f, 0.86f, 1.0f, 1.0f);

        public sealed class SpatialButtonRefs
        {
            public GameObject Root;
            public RectTransform Rect;
            public HvrSpatialButton Button;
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

            // 顶部 2px 精致微光边线，增强暗室中面板边界辨识度
            var topLine = new GameObject("TopAccentLine");
            topLine.transform.SetParent(go.transform, false);
            var lineRt = topLine.AddComponent<RectTransform>();
            lineRt.anchorMin = new Vector2(0f, 1f);
            lineRt.anchorMax = new Vector2(1f, 1f);
            lineRt.pivot = new Vector2(0.5f, 1f);
            lineRt.anchoredPosition = Vector2.zero;
            lineRt.sizeDelta = new Vector2(0f, 2f);

            var lineImg = topLine.AddComponent<Image>();
            lineImg.color = BorderAccent;
            lineImg.raycastTarget = false;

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
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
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
            lblRt.offsetMin = new Vector2(4f, 2f);
            lblRt.offsetMax = new Vector2(-4f, -2f);

            var txt = lblGo.AddComponent<Text>();
            txt.font = HvrFontUtils.GetBuiltinDefaultFont();
            txt.text = label;
            txt.fontSize = fontSize;
            txt.fontStyle = FontStyle.Bold;
            txt.alignment = labelAlignment;
            txt.color = TextPrimary;
            txt.supportRichText = true;
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Truncate;
            txt.raycastTarget = false;

            Image indicatorImg = null;
            if (withSelectionBar)
            {
                var indGo = new GameObject("ActiveIndicator");
                indGo.transform.SetParent(btnGo.transform, false);
                var indRt = indGo.AddComponent<RectTransform>();
                indRt.anchorMin = new Vector2(0.12f, 0f);
                indRt.anchorMax = new Vector2(0.88f, 0f);
                indRt.pivot = new Vector2(0.5f, 0f);
                indRt.anchoredPosition = new Vector2(0f, 2f);
                indRt.sizeDelta = new Vector2(0f, 3.5f);

                indicatorImg = indGo.AddComponent<Image>();
                indicatorImg.color = ActiveIndicatorColor;
                indicatorImg.raycastTarget = false;
                indicatorImg.enabled = false;
            }

            return new SpatialButtonRefs
            {
                Root = btnGo,
                Rect = rt,
                Button = spatialBtn,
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
    }
}
