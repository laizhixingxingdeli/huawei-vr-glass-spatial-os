using System;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 二级设置内可折叠「高级微调 ▾」手风琴分组控件（UI Atlas #85 Accordion）：
    /// 默认折叠保持界面呼吸感，点一下平滑旋转箭头并柔和展开高度与透明度（0 删减、0 闪跳）。
    /// </summary>
    public sealed class HvrGlassDisclosureGroup : MonoBehaviour
    {
        private GameObject _contentRoot;
        private RectTransform _clipMaskRt;
        private CanvasGroup _contentGroup;
        private Image _chevronImg;
        private float _fullContentHeight;
        private float _expandProgress;
        private bool _isExpanded;
        private bool _animSettled = true;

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
            group._fullContentHeight = Mathf.Max(20f, contentHeight);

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

            // Top-anchored RectMask2D clip container for smooth vertical accordion reveal
            var clipGo = new GameObject("DisclosureClip");
            clipGo.transform.SetParent(rootRt, false);
            var clipRt = clipGo.AddComponent<RectTransform>();
            clipRt.anchorMin = new Vector2(0.5f, 0.5f);
            clipRt.anchorMax = new Vector2(0.5f, 0.5f);
            clipRt.pivot = new Vector2(0.5f, 1f);
            clipRt.anchoredPosition = new Vector2(0f, -22f);
            clipRt.sizeDelta = new Vector2(width + 12f, startExpanded ? group._fullContentHeight : 0f);
            clipGo.AddComponent<RectMask2D>();
            group._clipMaskRt = clipRt;

            var contentGo = new GameObject("DisclosureContent");
            contentGo.transform.SetParent(clipRt, false);
            var contentRt = contentGo.AddComponent<RectTransform>();
            contentRt.anchorMin = new Vector2(0.5f, 1f);
            contentRt.anchorMax = new Vector2(0.5f, 1f);
            contentRt.pivot = new Vector2(0.5f, 0.5f);
            contentRt.anchoredPosition = new Vector2(0f, -group._fullContentHeight * 0.5f);
            contentRt.sizeDelta = new Vector2(width, group._fullContentHeight);
            group._contentGroup = contentGo.AddComponent<CanvasGroup>();
            group._contentRoot = contentGo;

            group.SetExpanded(startExpanded, notify: false, immediate: true);
            return group;
        }

        public void SetExpanded(bool expanded, bool notify = true, bool immediate = false)
        {
            _isExpanded = expanded;
            if (expanded && _contentRoot != null && !_contentRoot.activeSelf)
            {
                _contentRoot.SetActive(true);
            }

            if (immediate || !Application.isPlaying)
            {
                _expandProgress = expanded ? 1f : 0f;
                _animSettled = true;
                ApplyAccordionVisual();
            }
            else
            {
                _animSettled = false;
            }

            if (notify) OnExpandedChanged?.Invoke(expanded);
        }

        private void Update()
        {
            if (_animSettled) return;
            float target = _isExpanded ? 1f : 0f;
            float k = 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime);
            _expandProgress = Mathf.Lerp(_expandProgress, target, k);
            if (Mathf.Abs(_expandProgress - target) < 0.004f)
            {
                _expandProgress = target;
                _animSettled = true;
            }
            ApplyAccordionVisual();
        }

        private void ApplyAccordionVisual()
        {
            if (_clipMaskRt != null)
            {
                _clipMaskRt.sizeDelta = new Vector2(_clipMaskRt.sizeDelta.x, _fullContentHeight * _expandProgress);
            }
            if (_contentGroup != null)
            {
                _contentGroup.alpha = Mathf.Clamp01(_expandProgress * 1.15f);
                _contentGroup.blocksRaycasts = _isExpanded && _expandProgress > 0.35f;
                _contentGroup.interactable = _isExpanded && _expandProgress > 0.35f;
            }
            if (_chevronImg != null)
            {
                // Rotate smoothly between 90° (pointing right, collapsed) and 0° (pointing down, expanded)
                _chevronImg.rectTransform.localRotation = Quaternion.Euler(0f, 0f, Mathf.Lerp(90f, 0f, _expandProgress));
            }
            if (_contentRoot != null && !_isExpanded && _expandProgress <= 0.004f)
            {
                _contentRoot.SetActive(false);
            }
        }
    }
}
