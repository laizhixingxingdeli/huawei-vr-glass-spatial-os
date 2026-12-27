using System;
using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace HvrGlass.Core
{
    /// <summary>
    /// VR 场景路由器：提供带防眩晕渐隐渐显过渡的异步场景切换能力。
    /// </summary>
    public sealed class HvrSceneRouter : MonoBehaviour
    {
        private HvrComfortFader _fader;
        private HvrDeviceProfile _profile;
        private bool _isTransitioning;

        public bool IsTransitioning => _isTransitioning;
        public event Action<string> OnSceneTransitionStarted;
        public event Action<string> OnSceneTransitionCompleted;

        public void Initialize(HvrDeviceProfile profile, HvrComfortFader fader)
        {
            _profile = profile;
            _fader = fader;
        }

        public void LoadSceneComfortably(string sceneName)
        {
            if (_isTransitioning || string.IsNullOrWhiteSpace(sceneName))
            {
                return;
            }

            StartCoroutine(TransitionRoutine(sceneName));
        }

        private IEnumerator TransitionRoutine(string sceneName)
        {
            _isTransitioning = true;
            OnSceneTransitionStarted?.Invoke(sceneName);

            float fadeSeconds = _profile != null ? _profile.SceneTransitionFadeSeconds : 0.35f;
            if (_fader != null)
            {
                if (Camera.main != null)
                {
                    _fader.AttachToCamera(Camera.main);
                }
                yield return _fader.FadeOut(fadeSeconds);
            }

            AsyncOperation loadOp = SceneManager.LoadSceneAsync(sceneName, LoadSceneMode.Single);
            if (loadOp != null)
            {
                while (!loadOp.isDone)
                {
                    yield return null;
                }
            }

            if (_fader != null)
            {
                if (Camera.main != null)
                {
                    _fader.AttachToCamera(Camera.main);
                }
                yield return _fader.FadeIn(fadeSeconds);
            }

            _isTransitioning = false;
            OnSceneTransitionCompleted?.Invoke(sceneName);
        }
    }
}
