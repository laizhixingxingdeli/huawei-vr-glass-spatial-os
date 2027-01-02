using System.Collections.Generic;
using UnityEngine;

namespace HvrGlass.UI
{
    /// <summary>
    /// UI Atlas #58 交错入场（Staggered Reveal）：
    /// 为空间主页卡片群与控制浮岛 2×2 磁贴提供 38ms 错峰浮现编排（透明淡入 + 轻微 Z 轴前浮 + 缩放回正），
    /// 优先通过 HvrSpatialButton.SetRevealOffset 协同驱动，绝不与悬停/按压基线 Pose 冲突。
    /// </summary>
    public sealed class HvrStaggeredRevealGroup : MonoBehaviour
    {
        private sealed class ItemEntry
        {
            public Transform Target;
            public CanvasGroup Group;
            public HvrSpatialButton SpatialButton;
            public float DelaySec;
        }

        private readonly List<ItemEntry> _items = new List<ItemEntry>(12);
        private float _elapsed;
        private float _durationSec = 0.24f;
        private bool _playing;

        public void ClearItems()
        {
            _items.Clear();
            _playing = false;
        }

        public void RegisterItem(Transform target, float staggerStepSec = 0.042f)
        {
            if (target == null) return;
            var group = target.GetComponent<CanvasGroup>();
            if (group == null) group = target.gameObject.AddComponent<CanvasGroup>();

            var btn = target.GetComponent<HvrSpatialButton>();
            _items.Add(new ItemEntry
            {
                Target = target,
                Group = group,
                SpatialButton = btn,
                DelaySec = _items.Count * staggerStepSec
            });
        }

        public void PlayReveal(float durationSec = 0.24f)
        {
            if (_items.Count == 0 || !Application.isPlaying)
            {
                RevealImmediate();
                return;
            }

            _durationSec = Mathf.Max(0.10f, durationSec);
            _elapsed = 0f;
            _playing = true;
            ApplyFrame();
        }

        public void RevealImmediate()
        {
            _playing = false;
            for (int i = 0; i < _items.Count; i++)
            {
                ItemEntry it = _items[i];
                if (it.Target == null) continue;
                if (it.Group != null) it.Group.alpha = 1f;
                if (it.SpatialButton != null) it.SpatialButton.SetRevealOffset(0f, 1f);
            }
        }

        private void Update()
        {
            if (!_playing) return;
            _elapsed += Time.unscaledDeltaTime;
            ApplyFrame();
        }

        private void ApplyFrame()
        {
            bool anyRemaining = false;
            for (int i = 0; i < _items.Count; i++)
            {
                ItemEntry it = _items[i];
                if (it.Target == null) continue;

                float raw = (_elapsed - it.DelaySec) / _durationSec;
                float t = Mathf.Clamp01(raw);
                if (t < 1f) anyRemaining = true;

                // Cubic ease-out
                float inv = 1f - t;
                float ease = 1f - inv * inv * inv;

                if (it.Group != null)
                {
                    it.Group.alpha = ease;
                }
                if (it.SpatialButton != null)
                {
                    it.SpatialButton.SetRevealOffset(Mathf.Lerp(22f, 0f, ease), Mathf.Lerp(0.955f, 1f, ease));
                }
            }

            if (!anyRemaining)
            {
                _playing = false;
            }
        }
    }
}
