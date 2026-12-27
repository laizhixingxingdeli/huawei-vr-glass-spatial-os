using UnityEngine;

namespace HvrGlass.UI
{
    /// <summary>
    /// 面板/浮岛平滑显隐与「拖动滑块幽灵透视模式（15% Alpha）」控制器：
    /// 告别 SetActive 瞬间闪现，提供 160ms 淡入 + 0.96->1.0 弹簧微缩放过渡。
    /// </summary>
    [RequireComponent(typeof(CanvasGroup))]
    public sealed class HvrCanvasFader : MonoBehaviour
    {
        private CanvasGroup _group;
        private Transform _animTarget;
        private Vector3 _baseLocalScale = Vector3.one;
        private bool _baseScaleCaptured;

        private bool _isShown = true;
        private bool _isGhostMode;
        private float _currentAlpha = 1f;
        private float _scaleFactor = 1f;
        private bool _disableOnHidden = true;
        private bool _isSettled;

        public bool IsShown => _isShown;

        private void Awake()
        {
            EnsureInit();
        }

        public void EnsureInit(Transform scaleTarget = null, bool disableWhenHidden = true)
        {
            if (_group == null)
            {
                _group = GetComponent<CanvasGroup>();
                if (_group == null) _group = gameObject.AddComponent<CanvasGroup>();
            }
            if (scaleTarget != null)
            {
                _animTarget = scaleTarget;
                Vector3 explicitScale = _animTarget.localScale;
                if (explicitScale.sqrMagnitude >= 0.0000001f)
                {
                    _baseLocalScale = explicitScale;
                    _baseScaleCaptured = true;
                }
            }
            else if (_animTarget == null)
            {
                _animTarget = transform;
            }
            if (!_baseScaleCaptured && _animTarget != null)
            {
                _baseLocalScale = _animTarget.localScale;
                if (_baseLocalScale.sqrMagnitude < 0.0000001f) _baseLocalScale = Vector3.one;
                _baseScaleCaptured = true;
            }
            _disableOnHidden = disableWhenHidden;
        }

        public void SetVisible(bool visible, bool immediate = false)
        {
            EnsureInit();
            _isShown = visible;

            if (visible && !gameObject.activeSelf)
            {
                gameObject.SetActive(true);
            }

            if (immediate || !Application.isPlaying)
            {
                _currentAlpha = visible ? (_isGhostMode ? 0.16f : 1f) : 0f;
                _scaleFactor = visible ? 1f : 0.96f;
                _isSettled = true;
                ApplyState();
                if (!visible && _disableOnHidden)
                {
                    gameObject.SetActive(false);
                }
            }
            else if (visible)
            {
                _isSettled = false;
                if (_currentAlpha < 0.05f) _scaleFactor = 0.96f;
                _group.blocksRaycasts = true;
                _group.interactable = true;
            }
            else
            {
                _isSettled = false;
                _group.blocksRaycasts = false;
                _group.interactable = false;
            }
        }

        /// <summary>
        /// 拖动滑块时将所属设置面板平滑淡化至 16% 透明，让用户直接透过面板观察画面变化。
        /// </summary>
        public void SetGhostTransparent(bool ghost)
        {
            EnsureInit();
            if (_isGhostMode == ghost) return;
            _isGhostMode = ghost;
            _isSettled = false;
        }

        private void Update()
        {
            if (_isSettled || _group == null) return;
            float dt = Time.unscaledDeltaTime;
            float targetAlpha = _isShown ? (_isGhostMode ? 0.16f : 1f) : 0f;
            float targetScale = _isShown ? 1f : 0.96f;

            float speed = _isGhostMode ? 18f : 15f;
            float k = 1f - Mathf.Exp(-speed * dt);

            _currentAlpha = Mathf.Lerp(_currentAlpha, targetAlpha, k);
            _scaleFactor = Mathf.Lerp(_scaleFactor, targetScale, k);

            if (Mathf.Abs(_currentAlpha - targetAlpha) < 0.004f && Mathf.Abs(_scaleFactor - targetScale) < 0.002f)
            {
                _currentAlpha = targetAlpha;
                _scaleFactor = targetScale;
                _isSettled = true;
                ApplyState();
                if (!_isShown && _disableOnHidden && gameObject.activeSelf)
                {
                    gameObject.SetActive(false);
                }
            }
            else
            {
                ApplyState();
            }
        }

        private void ApplyState()
        {
            if (_group != null)
            {
                _group.alpha = _currentAlpha;
                _group.blocksRaycasts = _isShown;
                _group.interactable = _isShown;
            }
            if (_animTarget != null && _baseScaleCaptured)
            {
                _animTarget.localScale = _baseLocalScale * _scaleFactor;
            }
        }
    }
}
