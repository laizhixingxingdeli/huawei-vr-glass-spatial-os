using System.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace HvrGlass.Core
{
    /// <summary>
    /// VR 防眩晕渐变遮罩（用于场景加载、瞬移、重居中时的柔和过渡）。
    /// 自动挂载于主相机前方近裁面外侧，兼容单通道立体渲染 (Single Pass Instanced)。
    /// </summary>
    public sealed class HvrComfortFader : MonoBehaviour
    {
        private MeshRenderer _quadRenderer;
        private Material _fadeMaterial;
        private Coroutine _activeCoroutine;
        private float _currentAlpha;

        public float CurrentAlpha => _currentAlpha;

        public void AttachToCamera(Camera targetCamera)
        {
            if (targetCamera == null)
            {
                return;
            }

            EnsureFadeQuadCreated();
            transform.SetParent(targetCamera.transform, false);
            float distance = Mathf.Max(targetCamera.nearClipPlane + 0.03f, 0.12f);
            transform.localPosition = new Vector3(0f, 0f, distance);
            transform.localRotation = Quaternion.identity;
            transform.localScale = new Vector3(2.5f, 2.5f, 1f);
        }

        public Coroutine FadeOut(float durationSeconds)
        {
            return StartFade(1f, durationSeconds);
        }

        public Coroutine FadeIn(float durationSeconds)
        {
            return StartFade(0f, durationSeconds);
        }

        public void SetAlphaImmediate(float alpha)
        {
            EnsureFadeQuadCreated();
            _currentAlpha = Mathf.Clamp01(alpha);
            Color c = _fadeMaterial.color;
            c.a = _currentAlpha;
            _fadeMaterial.color = c;
            _quadRenderer.enabled = _currentAlpha > 0.002f;
        }

        private Coroutine StartFade(float targetAlpha, float durationSeconds)
        {
            EnsureFadeQuadCreated();
            if (_activeCoroutine != null)
            {
                StopCoroutine(_activeCoroutine);
            }

            _activeCoroutine = StartCoroutine(FadeRoutine(Mathf.Clamp01(targetAlpha), Mathf.Max(0.01f, durationSeconds)));
            return _activeCoroutine;
        }

        private IEnumerator FadeRoutine(float targetAlpha, float duration)
        {
            float startAlpha = _currentAlpha;
            float elapsed = 0f;
            _quadRenderer.enabled = true;

            while (elapsed < duration)
            {
                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                float smooth = t * t * (3f - 2f * t);
                SetAlphaImmediate(Mathf.Lerp(startAlpha, targetAlpha, smooth));
                yield return null;
            }

            SetAlphaImmediate(targetAlpha);
            _activeCoroutine = null;
        }

        private void EnsureFadeQuadCreated()
        {
            if (_quadRenderer != null)
            {
                return;
            }

            var meshFilter = gameObject.GetComponent<MeshFilter>();
            if (meshFilter == null)
            {
                meshFilter = gameObject.AddComponent<MeshFilter>();
            }

            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            meshFilter.sharedMesh = quad.GetComponent<MeshFilter>().sharedMesh;
            Destroy(quad);

            _quadRenderer = gameObject.GetComponent<MeshRenderer>();
            if (_quadRenderer == null)
            {
                _quadRenderer = gameObject.AddComponent<MeshRenderer>();
            }

            _fadeMaterial = HvrShaderUtils.CreateUnlitTransparentMaterial("HvrComfortFadeMat", new Color(0.02f, 0.02f, 0.03f, 0f));
            _fadeMaterial.renderQueue = 5000;
            if (_fadeMaterial.HasProperty("_ZTest"))
            {
                _fadeMaterial.SetInt("_ZTest", (int)CompareFunction.Always);
            }

            _quadRenderer.sharedMaterial = _fadeMaterial;
            _quadRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _quadRenderer.receiveShadows = false;
            _quadRenderer.lightProbeUsage = LightProbeUsage.Off;
            _quadRenderer.enabled = false;
        }

        private void OnDestroy()
        {
            if (_fadeMaterial != null)
            {
                Destroy(_fadeMaterial);
            }
        }
    }
}
