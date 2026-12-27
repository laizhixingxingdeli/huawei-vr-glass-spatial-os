using UnityEngine;

namespace HvrGlass.UI
{
    /// <summary>
    /// 极克制的空间 UI 微音效合成器（零外部音频资产依赖）：
    /// - HoverTick：轻柔磨砂微点（18ms）
    /// - ClickConfirm：温润玻璃轻敲（42ms）
    /// - SilentVoiceAck：沉浸静默风控机完成轻“哒”音（55ms，不压低电影声音）
    /// - RecenterPing：重居中完成柔和双音微鸣（95ms）
    /// </summary>
    public sealed class HvrUiAudioFeedback : MonoBehaviour
    {
        private static HvrUiAudioFeedback s_Instance;
        private AudioSource _source;

        private AudioClip _hoverClip;
        private AudioClip _clickClip;
        private AudioClip _silentAckClip;
        private AudioClip _recenterClip;
        private float _lastHoverTime = -1f;

        private static HvrUiAudioFeedback EnsureInstance()
        {
            if (s_Instance != null) return s_Instance;
            if (!Application.isPlaying) return null;

            var go = new GameObject("HvrUiAudioFeedback");
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<HvrUiAudioFeedback>();
            return s_Instance;
        }

        private void Awake()
        {
            _source = gameObject.AddComponent<AudioSource>();
            _source.playOnAwake = false;
            _source.spatialBlend = 0f;
            _source.ignoreListenerPause = true;

            _hoverClip = BuildToneClip("HvrHoverTick", 0.018f, 1520f, 1280f, 0.14f);
            _clickClip = BuildToneClip("HvrClickConfirm", 0.042f, 920f, 640f, 0.24f);
            _silentAckClip = BuildToneClip("HvrSilentAck", 0.060f, 1046f, 1318f, 0.22f);
            _recenterClip = BuildDualPingClip("HvrRecenterPing", 0.11f, 659.25f, 987.77f, 0.24f);
        }

        private void OnDestroy()
        {
            if (s_Instance == this) s_Instance = null;
            if (_hoverClip != null) Destroy(_hoverClip);
            if (_clickClip != null) Destroy(_clickClip);
            if (_silentAckClip != null) Destroy(_silentAckClip);
            if (_recenterClip != null) Destroy(_recenterClip);
        }

        public static void PlayHover()
        {
            if (!HvrUiPreferences.UiAudioEnabled) return;
            var inst = EnsureInstance();
            if (inst == null || inst._source == null || inst._hoverClip == null) return;
            if (Time.unscaledTime - inst._lastHoverTime < 0.055f) return;
            inst._lastHoverTime = Time.unscaledTime;
            inst._source.PlayOneShot(inst._hoverClip, 0.28f);
        }

        public static void PlayClick()
        {
            if (!HvrUiPreferences.UiAudioEnabled) return;
            var inst = EnsureInstance();
            if (inst == null || inst._source == null || inst._clickClip == null) return;
            inst._source.PlayOneShot(inst._clickClip, 0.42f);
        }

        public static void PlaySilentVoiceAck()
        {
            if (!HvrUiPreferences.UiAudioEnabled) return;
            var inst = EnsureInstance();
            if (inst == null || inst._source == null || inst._silentAckClip == null) return;
            inst._source.PlayOneShot(inst._silentAckClip, 0.48f);
        }

        public static void PlayRecenter()
        {
            if (!HvrUiPreferences.UiAudioEnabled) return;
            var inst = EnsureInstance();
            if (inst == null || inst._source == null || inst._recenterClip == null) return;
            inst._source.PlayOneShot(inst._recenterClip, 0.45f);
        }

        private static AudioClip BuildToneClip(string name, float durationSec, float startHz, float endHz, float gain)
        {
            const int sr = 24000;
            int n = Mathf.Max(64, Mathf.RoundToInt(sr * durationSec));
            float[] samples = new float[n];
            double phase = 0.0;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                float hz = Mathf.Lerp(startHz, endHz, t);
                phase += (2.0 * System.Math.PI * hz) / sr;
                float env = Mathf.Sin(Mathf.Min(1f, t * 8f) * Mathf.PI * 0.5f) * Mathf.Pow(1f - t, 2.2f);
                samples[i] = Mathf.Sin((float)phase) * env * gain;
            }

            var clip = AudioClip.Create(name, n, 1, sr, false);
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip BuildDualPingClip(string name, float durationSec, float hzA, float hzB, float gain)
        {
            const int sr = 24000;
            int n = Mathf.Max(128, Mathf.RoundToInt(sr * durationSec));
            float[] samples = new float[n];
            int mid = n / 2;
            for (int i = 0; i < n; i++)
            {
                bool second = i >= mid;
                float localT = second ? (i - mid) / (float)(n - mid) : i / (float)mid;
                float hz = second ? hzB : hzA;
                float env = Mathf.Sin(Mathf.Min(1f, localT * 6f) * Mathf.PI * 0.5f) * Mathf.Pow(1f - localT, 1.8f);
                samples[i] = Mathf.Sin(2f * Mathf.PI * hz * (i / (float)sr)) * env * gain;
            }

            var clip = AudioClip.Create(name, n, 1, sr, false);
            clip.SetData(samples, 0);
            return clip;
        }
    }
}
