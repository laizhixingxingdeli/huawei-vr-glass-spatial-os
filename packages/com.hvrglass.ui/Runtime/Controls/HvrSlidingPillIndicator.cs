using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// UI Atlas #84 滑动标签指示器（Sliding Tab Indicator）：
    /// 在 Dock 应用槽位或设置分类栏背后呈现一颗共享冰蓝磨砂胶囊，切换选中项时以阻尼弹簧平滑滑行，
    /// 移动过程中附带轻微速度拉伸，停稳后自动进入零开销休眠态。
    /// </summary>
    public sealed class HvrSlidingPillIndicator : MonoBehaviour
    {
        private RectTransform _rect;
        private HvrGlassGraphic _glass;

        private Vector2 _targetPos;
        private Vector2 _targetSize;
        private Vector2 _currentPos;
        private Vector2 _currentSize;
        private Vector2 _velocity;
        private bool _initialized;
        private bool _settled = true;

        public static HvrSlidingPillIndicator Create(
            Transform parent,
            string name,
            float cornerRadius = 24f,
            Color? fillColor = null,
            Color? rimColor = null,
            int siblingIndex = 0)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            if (siblingIndex >= 0)
            {
                go.transform.SetSiblingIndex(siblingIndex);
            }

            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(88f, 46f);

            var img = go.AddComponent<Image>();
            img.raycastTarget = false;

            var glass = go.AddComponent<HvrGlassGraphic>();
            glass.Configure(
                fillColor ?? new Color(0.20f, 0.50f, 0.74f, 0.42f),
                cornerRadius,
                rimColor ?? new Color(0.45f, 0.84f, 1.0f, 0.46f),
                1.25f,
                HvrGlassTheme.AccentPrimary,
                0.35f);

            var indicator = go.AddComponent<HvrSlidingPillIndicator>();
            indicator._rect = rt;
            indicator._glass = glass;
            return indicator;
        }

        public void MoveTo(RectTransform target, bool immediate = false, float widthPad = 0f, float heightPad = 0f)
        {
            if (target == null || _rect == null) return;

            _targetPos = target.anchoredPosition;
            _targetSize = new Vector2(
                Mathf.Max(20f, target.sizeDelta.x + widthPad),
                Mathf.Max(20f, target.sizeDelta.y + heightPad));

            if (immediate || !_initialized || !Application.isPlaying)
            {
                _initialized = true;
                _currentPos = _targetPos;
                _currentSize = _targetSize;
                _velocity = Vector2.zero;
                _settled = true;
                ApplyGeometry(Vector2.zero);
                return;
            }

            _settled = false;
        }

        private void Update()
        {
            if (_settled || _rect == null) return;

            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            // Smooth critically-damped spring feel (~180ms glide)
            Vector2 prevPos = _currentPos;
            float k = 1f - Mathf.Exp(-19f * dt);
            _currentPos = Vector2.Lerp(_currentPos, _targetPos, k);
            _currentSize = Vector2.Lerp(_currentSize, _targetSize, k);

            if (dt > 0.0001f)
            {
                Vector2 instVel = (_currentPos - prevPos) / dt;
                _velocity = Vector2.Lerp(_velocity, instVel, 1f - Mathf.Exp(-24f * dt));
            }

            if ((_currentPos - _targetPos).sqrMagnitude < 0.04f && (_currentSize - _targetSize).sqrMagnitude < 0.04f)
            {
                _currentPos = _targetPos;
                _currentSize = _targetSize;
                _velocity = Vector2.zero;
                _settled = true;
            }

            ApplyGeometry(_velocity);
        }

        private void ApplyGeometry(Vector2 vel)
        {
            if (_rect == null) return;
            // Subtle elastic stretch along travel axis (max +10px so it feels alive without overshooting neighbors)
            float stretchX = Mathf.Clamp(Mathf.Abs(vel.x) * 0.010f, 0f, 10f);
            float stretchY = Mathf.Clamp(Mathf.Abs(vel.y) * 0.010f, 0f, 8f);

            _rect.anchoredPosition = _currentPos;
            _rect.sizeDelta = new Vector2(_currentSize.x + stretchX, _currentSize.y + stretchY);
        }
    }
}
