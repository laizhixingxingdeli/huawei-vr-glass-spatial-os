using System;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrHome.Cinema
{
    /// <summary>
    /// 同进程 120~180ms 空间微淡过渡幕布与跨进程离场短淡黑遮罩：
    /// 附着于主相机前方近裁安全距离（0.48m），全程不中断 OpenXR 渲染与 90Hz 合成。
    /// </summary>
    public sealed class VrSpatialTransitionFader : MonoBehaviour
    {
        private enum Phase
        {
            Idle = 0,
            FadingOut = 1,
            FadingIn = 2,
            HoldingBlack = 3
        }

        private GameObject _canvasGo;
        private Image _overlayImage;
        private Phase _phase = Phase.Idle;
        private float _elapsed;
        private float _fadeOutDuration = 0.075f;
        private float _fadeInDuration = 0.085f;
        private float _peakAlpha = 0.88f;
        private bool _holdBlackAfterOut;
        private Action _midAction;

        public bool IsTransitioning => _phase != Phase.Idle;

        public void Initialize()
        {
            if (_canvasGo != null) return;

            _canvasGo = new GameObject("VrSpatialTransitionCanvas");
            _canvasGo.transform.SetParent(transform, false);

            var canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 220;

            var rt = _canvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(2400f, 2400f);
            _canvasGo.transform.localScale = Vector3.one * 0.0012f;

            var imgGo = new GameObject("FadeQuad");
            imgGo.transform.SetParent(_canvasGo.transform, false);
            var imgRt = imgGo.AddComponent<RectTransform>();
            imgRt.anchorMin = Vector2.zero;
            imgRt.anchorMax = Vector2.one;
            imgRt.offsetMin = Vector2.zero;
            imgRt.offsetMax = Vector2.zero;

            _overlayImage = imgGo.AddComponent<Image>();
            _overlayImage.color = new Color(0.01f, 0.015f, 0.025f, 0f);
            _overlayImage.raycastTarget = false;

            _canvasGo.SetActive(false);
        }

        /// <summary>
        /// 同进程平滑空间淡入淡出（默认总时长 ~160ms）：先淡暗 -> 执行切换回调 -> 淡回清晰。
        /// </summary>
        public void RunCrossfade(Action onMidSwitch, float totalDurationSec = 0.16f, float peakAlpha = 0.86f)
        {
            Initialize();
            if (!Application.isPlaying || totalDurationSec <= 0.01f)
            {
                onMidSwitch?.Invoke();
                return;
            }

            // 如果正在淡出中又触发新切换，先同步落定旧切换避免丢状态
            if (_phase == Phase.FadingOut && _midAction != null)
            {
                Action prev = _midAction;
                _midAction = null;
                prev.Invoke();
            }

            float half = Mathf.Clamp(totalDurationSec * 0.5f, 0.045f, 0.12f);
            _fadeOutDuration = half;
            _fadeInDuration = half;
            _peakAlpha = Mathf.Clamp01(peakAlpha);
            _holdBlackAfterOut = false;
            _midAction = onMidSwitch;
            _elapsed = 0f;
            _phase = Phase.FadingOut;
            _canvasGo.SetActive(true);
            SyncTransformToCamera();
            SetAlpha(0f);
        }

        /// <summary>
        /// 切出独立 VR 游戏前的短淡黑（默认 ~60ms），完成后立即执行退出回调。
        /// </summary>
        public void FadeToBlackAndInvoke(float durationSec, Action onBlackReady)
        {
            Initialize();
            if (!Application.isPlaying || durationSec <= 0.005f)
            {
                onBlackReady?.Invoke();
                return;
            }

            _fadeOutDuration = Mathf.Clamp(durationSec, 0.03f, 0.12f);
            _peakAlpha = 1.0f;
            _holdBlackAfterOut = true;
            _midAction = onBlackReady;
            _elapsed = 0f;
            _phase = Phase.FadingOut;
            _canvasGo.SetActive(true);
            SyncTransformToCamera();
            SetAlpha(0f);
        }

        private void LateUpdate()
        {
            if (_phase == Phase.Idle || _canvasGo == null) return;
            SyncTransformToCamera();

            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            _elapsed += dt;

            if (_phase == Phase.FadingOut)
            {
                float t = Mathf.Clamp01(_elapsed / Mathf.Max(0.001f, _fadeOutDuration));
                SetAlpha(Mathf.SmoothStep(0f, _peakAlpha, t));
                if (t >= 1f)
                {
                    Action cb = _midAction;
                    _midAction = null;
                    cb?.Invoke();

                    if (_holdBlackAfterOut)
                    {
                        _phase = Phase.HoldingBlack;
                        SetAlpha(1f);
                    }
                    else
                    {
                        _elapsed = 0f;
                        _phase = Phase.FadingIn;
                    }
                }
            }
            else if (_phase == Phase.FadingIn)
            {
                float t = Mathf.Clamp01(_elapsed / Mathf.Max(0.001f, _fadeInDuration));
                SetAlpha(Mathf.SmoothStep(_peakAlpha, 0f, t));
                if (t >= 1f)
                {
                    SetAlpha(0f);
                    _phase = Phase.Idle;
                    _canvasGo.SetActive(false);
                }
            }
        }

        private void SyncTransformToCamera()
        {
            Camera cam = Camera.main;
            if (cam == null || _canvasGo == null) return;
            Transform ct = cam.transform;
            _canvasGo.transform.position = ct.position + ct.forward * 0.48f;
            _canvasGo.transform.rotation = ct.rotation;
        }

        private void SetAlpha(float a)
        {
            if (_overlayImage == null) return;
            Color c = _overlayImage.color;
            c.a = a;
            _overlayImage.color = c;
        }
    }
}
