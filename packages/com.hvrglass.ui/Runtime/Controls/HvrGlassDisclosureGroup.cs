using System;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 二级设置内可折叠「高级微调 ▾」分组控件：
    /// 默认折叠保持界面呼吸感，点一下平滑展开完整专业参数（0 删减、0 堆砌）。
    /// </summary>
    public sealed class HvrGlassDisclosureGroup : MonoBehaviour
    {
        private GameObject _contentRoot;
        private Image _chevronImg;
        private bool _isExpanded;

        public GameObject ContentRoot => _contentRoot;
        public bool IsExpanded => _isExpanded;

        public event Action<bool> OnExpandedChanged;

        public static HvrGlassDisclosureGroup Create(
            Transform parent,
            string name,
            string headerLabel,
            Vector2 headerAnchoredPos,
            float width,
            float contentHeight,
            bool startExpanded = false)
        {
            var rootGo = new GameObject(name);
            rootGo.transform.SetParent(parent, false);
            var rootRt = rootGo.AddComponent<RectTransform>();
            rootRt.anchorMin = new Vector2(0.5f, 0.5f);
            rootRt.anchorMax = new Vector2(0.5f, 0.5f);
            rootRt.anchoredPosition = headerAnchoredPos;
            rootRt.sizeDelta = new Vector2(width, 38f);

            var group = rootGo.AddComponent<HvrGlassDisclosureGroup>();

            HvrGlassTheme.CreateDivider(rootRt, "TopDivider", new Vector2(0f, 18f), new Vector2(width, 1f));

            var hdrBtn = HvrGlassTheme.CreateButton(
                rootRt,
                "DisclosureHeader",
                headerLabel,
                HvrIconKind.None,
                new Vector2(0f, -2f),
                new Vector2(width, 34f),
                16,
                () => group.SetExpanded(!group._isExpanded),
                HvrButtonStyle.Borderless,
                false,
                TextAnchor.MiddleLeft);
            if (hdrBtn.Label != null) hdrBtn.Label.color = HvrGlassTheme.TextSecondary;

            group._chevronImg = HvrGlassTheme.CreateIcon(
                hdrBtn.Root.transform,
                "Chevron",
                HvrIconKind.ChevronDown,
                new Vector2(width * 0.5f - 18f, 0f),
                16f,
                HvrGlassTheme.TextSecondary);

            var contentGo = new GameObject("DisclosureContent");
            contentGo.transform.SetParent(rootRt, false);
            var contentRt = contentGo.AddComponent<RectTransform>();
            contentRt.anchorMin = new Vector2(0.5f, 0.5f);
            contentRt.anchorMax = new Vector2(0.5f, 0.5f);
            contentRt.anchoredPosition = new Vector2(0f, -22f - contentHeight * 0.5f);
            contentRt.sizeDelta = new Vector2(width, contentHeight);
            group._contentRoot = contentGo;

            group.SetExpanded(startExpanded, notify: false);
            return group;
        }

        public void SetExpanded(bool expanded, bool notify = true)
        {
            _isExpanded = expanded;
            if (_contentRoot != null) _contentRoot.SetActive(expanded);
            if (_chevronImg != null)
            {
                _chevronImg.sprite = HvrGlassIconAtlas.GetIcon(expanded ? HvrIconKind.ChevronDown : HvrIconKind.ChevronRight);
            }
            if (notify) OnExpandedChanged?.Invoke(expanded);
        }
    }
}
