using HvrGlass.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace HvrGlass.Input
{
    /// <summary>
    /// 升级版双层高对比空间光标与双光束可视化渲染器：
    /// - 主光标采用纯白内核 + 深色细描边环（白底 B站网页与纯黑影院均一眼清晰）；
    /// - 按住中键/菜单键触发重居中时，光标外圈顺时针扫过冰蓝色圆弧进度环（0..1）；
    /// - 移出屏幕指向空白处时平滑维持舒适焦距，杜绝短焦镜片深度跳变引起的双目疲劳；
    /// - 支持纯观影模式 1.5s 静止自动淡出，以及 6DoF 双手柄副手 20% 淡化辅助光束。
    /// </summary>
    [DefaultExecutionOrder(-200)]
    public sealed class HvrLaserPointerView : MonoBehaviour
    {
        private static readonly int PropCoreColor = Shader.PropertyToID("_CoreColor");
        private static readonly int PropOutlineColor = Shader.PropertyToID("_OutlineColor");
        private static readonly int PropProgressColor = Shader.PropertyToID("_ProgressColor");
        private static readonly int PropProgress01 = Shader.PropertyToID("_Progress01");
        private static readonly int PropHoverScale = Shader.PropertyToID("_HoverScale");
        private static readonly int PropOpacity = Shader.PropertyToID("_Opacity");

        [SerializeField]
        private float _defaultVisualLength = 2.35f;

        [SerializeField]
        private Color _idleColor = new Color(0.95f, 0.97f, 1.0f, 0.96f);

        [SerializeField]
        private Color _hoverColor = new Color(0.353f, 0.784f, 0.98f, 0.98f);

        [SerializeField]
        private Color _pressColor = new Color(0.204f, 0.827f, 0.60f, 1.0f);

        private IHvrInputService _inputService;
        private HvrPointerRaycaster _raycaster;

        private LineRenderer _lineRenderer;
        private Transform _reticleTransform;
        private MeshRenderer _reticleRenderer;
        private Material _beamMaterial;
        private Material _reticleMaterial;
        private bool _usingSdfReticleShader;

        // Secondary 6DoF beam (soft 20% opacity, brightens when aiming at virtual keyboard)
        private LineRenderer _secondaryLineRenderer;
        private Transform _secondaryReticleTransform;
        private MeshRenderer _secondaryReticleRenderer;
        private Material _secondaryBeamMaterial;
        private Material _secondaryReticleMaterial;

        private float _smoothedDistance = 2.35f;
        private float _lastValidSurfaceDistance = 2.35f;
        private float _hoverBlend;
        private float _idleCursorSeconds;
        private float _cursorFadeAlpha = 1f;

        /// <summary>观影等沉浸模式下可完全隐藏激光射线与准星，唤出 UI 时自动恢复</summary>
        public bool SuppressVisuals { get; set; }

        /// <summary>纯观影下开启：静止 1.5s 自动淡出光标，挪动鼠标/按住中键瞬间柔和浮现</summary>
        public bool PureCinemaAutoFadeCursor { get; set; }

        /// <summary>副手射线当前是否命中 UI（例如 6DoF 双光束打字虚拟软键盘）</summary>
        public bool SecondaryUiHovered { get; set; }

        /// <summary>副手射线命中 UI 距离</summary>
        public float SecondaryUiHitDistance { get; set; } = -1f;

        private void Awake()
        {
            BuildVisualComponents();
            HvrServiceRegistry.Register(this);
        }

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _inputService);
            HvrServiceRegistry.TryResolve(out _raycaster);
        }

        private void LateUpdate()
        {
            if (SuppressVisuals)
            {
                SetPrimaryVisible(false);
                SetSecondaryVisible(false);
                return;
            }

            if (_inputService == null && !HvrServiceRegistry.TryResolve(out _inputService))
            {
                return;
            }

            if (_raycaster == null)
            {
                HvrServiceRegistry.TryResolve(out _raycaster);
            }

            float dt = Time.unscaledDeltaTime;
            HvrPointerState pointer = _inputService.PrimaryPointer;
            if (!pointer.IsConnected)
            {
                SetPrimaryVisible(false);
                SetSecondaryVisible(false);
                return;
            }

            // Pure-cinema auto-fade logic (1.5s still -> fade out; move or hold recenter -> instant fade in)
            bool activeGesture = pointer.HasPointerMovedThisFrame || pointer.SelectHeld ||
                                 pointer.SecondaryHeld || pointer.RecenterHoldProgress01 > 0.01f;
            if (PureCinemaAutoFadeCursor)
            {
                if (activeGesture) _idleCursorSeconds = 0f;
                else _idleCursorSeconds += dt;

                float targetOpacity = _idleCursorSeconds >= 1.5f ? 0f : 1f;
                _cursorFadeAlpha = Mathf.MoveTowards(_cursorFadeAlpha, targetOpacity, dt * (targetOpacity > 0.5f ? 8f : 2.5f));
            }
            else
            {
                _idleCursorSeconds = 0f;
                _cursorFadeAlpha = Mathf.MoveTowards(_cursorFadeAlpha, 1f, dt * 10f);
            }

            if (_cursorFadeAlpha <= 0.01f)
            {
                SetPrimaryVisible(false);
                SetSecondaryVisible(false);
                return;
            }

            Ray ray = pointer.WorldRay;
            bool hitSurface = false;
            float targetDistance = _lastValidSurfaceDistance;
            bool isInteractive = false;

            if (_raycaster != null)
            {
                if (_raycaster.IsExternalUiHovered && _raycaster.ExternalUiOverrideDistance > 0f)
                {
                    targetDistance = _raycaster.ExternalUiOverrideDistance;
                    isInteractive = true;
                    hitSurface = true;
                }
                else if (_raycaster.HasHit)
                {
                    targetDistance = _raycaster.LatestHit.distance;
                    isInteractive = _raycaster.IsHittingInteractable;
                    hitSurface = true;
                }
            }

            if (hitSurface)
            {
                _lastValidSurfaceDistance = Mathf.Clamp(targetDistance, 0.65f, 6.0f);
                _smoothedDistance = Mathf.Lerp(_smoothedDistance, _lastValidSurfaceDistance, 1f - Mathf.Exp(-28f * dt));
            }
            else
            {
                // Anti-depth-jump: stay comfortably near last screen depth instead of snapping to 4m void
                float restDist = Mathf.Clamp(_lastValidSurfaceDistance, 1.45f, _defaultVisualLength);
                _smoothedDistance = Mathf.Lerp(_smoothedDistance, restDist, 1f - Mathf.Exp(-6f * dt));
            }

            _hoverBlend = Mathf.Lerp(_hoverBlend, isInteractive ? 1f : 0f, 1f - Mathf.Exp(-16f * dt));
            float recenterProg = Mathf.Clamp01(pointer.RecenterHoldProgress01);

            Color activeColor = pointer.SelectHeld
                ? _pressColor
                : Color.Lerp(_idleColor, _hoverColor, _hoverBlend);
            activeColor.a *= _cursorFadeAlpha;

            Vector3 endPoint = ray.GetPoint(_smoothedDistance);

            // Spatial Mouse / Head Gaze: clean reticle only, no distracting face-level laser beam
            bool drawBeam = pointer.Role != HvrHandRole.HeadGaze && !pointer.IsSpatialMouse;
            _lineRenderer.enabled = drawBeam;
            if (drawBeam)
            {
                _lineRenderer.SetPosition(0, pointer.WorldPosition);
                _lineRenderer.SetPosition(1, endPoint);
                Color beamCol = activeColor;
                beamCol.a *= 0.65f;
                _beamMaterial.color = beamCol;
            }

            _reticleRenderer.enabled = true;
            _reticleTransform.position = endPoint - ray.direction * 0.008f;

            Vector3 headPos = _inputService.HeadWorldPosition;
            Vector3 toHead = headPos - _reticleTransform.position;
            if (toHead.sqrMagnitude > 0.0001f)
            {
                _reticleTransform.rotation = Quaternion.LookRotation(-toHead.normalized, Vector3.up);
            }

            float baseFactor = pointer.IsSpatialMouse ? 0.024f : 0.022f;
            float ringExpand = recenterProg > 0.01f ? 1.55f : Mathf.Lerp(1.0f, 1.18f, _hoverBlend);
            if (pointer.SelectHeld && recenterProg <= 0.01f) ringExpand *= 0.88f;
            float angularScale = Mathf.Clamp(_smoothedDistance * baseFactor, 0.022f, 0.14f) * ringExpand;
            _reticleTransform.localScale = Vector3.one * angularScale;

            if (_usingSdfReticleShader)
            {
                _reticleMaterial.SetColor(PropCoreColor, pointer.SelectHeld ? _pressColor : Color.white);
                _reticleMaterial.SetColor(PropOutlineColor, new Color(0.04f, 0.06f, 0.10f, 0.88f));
                _reticleMaterial.SetColor(PropProgressColor, _hoverColor);
                _reticleMaterial.SetFloat(PropProgress01, recenterProg);
                _reticleMaterial.SetFloat(PropHoverScale, _hoverBlend);
                _reticleMaterial.SetFloat(PropOpacity, _cursorFadeAlpha);
            }
            else
            {
                _reticleMaterial.color = activeColor;
            }

            UpdateSecondarySixDofBeam(headPos);
        }

        private void UpdateSecondarySixDofBeam(Vector3 headPos)
        {
            HvrPointerState sec = _inputService.SecondaryPointer;
            bool showSec = sec.IsConnected && sec.Role != HvrHandRole.HeadGaze && !sec.IsSpatialMouse;
            if (!showSec)
            {
                SetSecondaryVisible(false);
                return;
            }

            float dist = (SecondaryUiHovered && SecondaryUiHitDistance > 0.05f) ? SecondaryUiHitDistance : 2.1f;
            Vector3 endPt = sec.WorldRay.GetPoint(dist);
            float alpha = SecondaryUiHovered ? 0.72f : 0.20f;

            _secondaryLineRenderer.enabled = true;
            _secondaryLineRenderer.SetPosition(0, sec.WorldPosition);
            _secondaryLineRenderer.SetPosition(1, endPt);
            _secondaryBeamMaterial.color = new Color(0.75f, 0.88f, 1.0f, alpha * 0.55f);

            _secondaryReticleRenderer.enabled = true;
            _secondaryReticleTransform.position = endPt - sec.WorldRay.direction * 0.008f;
            Vector3 toHead = headPos - _secondaryReticleTransform.position;
            if (toHead.sqrMagnitude > 0.0001f)
            {
                _secondaryReticleTransform.rotation = Quaternion.LookRotation(-toHead.normalized, Vector3.up);
            }
            float sc = Mathf.Clamp(dist * 0.020f, 0.018f, 0.10f) * (sec.SelectHeld ? 0.86f : 1.0f);
            _secondaryReticleTransform.localScale = Vector3.one * sc;

            if (_usingSdfReticleShader)
            {
                _secondaryReticleMaterial.SetColor(PropCoreColor, sec.SelectHeld ? _pressColor : Color.white);
                _secondaryReticleMaterial.SetFloat(PropProgress01, 0f);
                _secondaryReticleMaterial.SetFloat(PropHoverScale, SecondaryUiHovered ? 0.7f : 0f);
                _secondaryReticleMaterial.SetFloat(PropOpacity, alpha);
            }
            else
            {
                _secondaryReticleMaterial.color = new Color(0.9f, 0.95f, 1f, alpha);
            }
        }

        private void SetPrimaryVisible(bool visible)
        {
            if (_lineRenderer != null) _lineRenderer.enabled = visible;
            if (_reticleRenderer != null) _reticleRenderer.enabled = visible;
        }

        private void SetSecondaryVisible(bool visible)
        {
            if (_secondaryLineRenderer != null) _secondaryLineRenderer.enabled = visible;
            if (_secondaryReticleRenderer != null) _secondaryReticleRenderer.enabled = visible;
        }

        private void BuildVisualComponents()
        {
            _lineRenderer = gameObject.AddComponent<LineRenderer>();
            _lineRenderer.positionCount = 2;
            _lineRenderer.startWidth = 0.0032f;
            _lineRenderer.endWidth = 0.0014f;
            _lineRenderer.useWorldSpace = true;
            _lineRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _lineRenderer.receiveShadows = false;
            _beamMaterial = HvrShaderUtils.CreateUnlitTransparentMaterial("HvrLaserBeamMat", _idleColor);
            _lineRenderer.sharedMaterial = _beamMaterial;

            Shader reticleShader = Resources.Load<Shader>("Shaders/HvrSpatialReticle");
            if (reticleShader == null) reticleShader = Shader.Find("HvrGlass/SpatialReticle");
            _usingSdfReticleShader = reticleShader != null;

            GameObject reticleGo = GameObject.CreatePrimitive(_usingSdfReticleShader ? PrimitiveType.Quad : PrimitiveType.Sphere);
            reticleGo.name = "HvrPointerReticle";
            reticleGo.transform.SetParent(transform, false);
            var col = reticleGo.GetComponent<Collider>();
            if (col != null) Destroy(col);

            _reticleTransform = reticleGo.transform;
            _reticleRenderer = reticleGo.GetComponent<MeshRenderer>();
            _reticleMaterial = _usingSdfReticleShader
                ? new Material(reticleShader) { name = "HvrSpatialReticleMat" }
                : HvrShaderUtils.CreateUnlitTransparentMaterial("HvrLaserReticleMat", _idleColor);
            _reticleRenderer.sharedMaterial = _reticleMaterial;
            _reticleRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _reticleRenderer.receiveShadows = false;

            // Secondary subtle 6DoF beam + reticle
            var secGo = new GameObject("HvrSecondaryPointer");
            secGo.transform.SetParent(transform, false);
            _secondaryLineRenderer = secGo.AddComponent<LineRenderer>();
            _secondaryLineRenderer.positionCount = 2;
            _secondaryLineRenderer.startWidth = 0.0024f;
            _secondaryLineRenderer.endWidth = 0.0010f;
            _secondaryLineRenderer.useWorldSpace = true;
            _secondaryLineRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _secondaryLineRenderer.receiveShadows = false;
            _secondaryBeamMaterial = HvrShaderUtils.CreateUnlitTransparentMaterial("HvrSecBeamMat", new Color(0.8f, 0.9f, 1f, 0.2f));
            _secondaryLineRenderer.sharedMaterial = _secondaryBeamMaterial;

            GameObject secRetGo = GameObject.CreatePrimitive(_usingSdfReticleShader ? PrimitiveType.Quad : PrimitiveType.Sphere);
            secRetGo.name = "HvrSecondaryReticle";
            secRetGo.transform.SetParent(secGo.transform, false);
            var secCol = secRetGo.GetComponent<Collider>();
            if (secCol != null) Destroy(secCol);

            _secondaryReticleTransform = secRetGo.transform;
            _secondaryReticleRenderer = secRetGo.GetComponent<MeshRenderer>();
            _secondaryReticleMaterial = _usingSdfReticleShader
                ? new Material(reticleShader) { name = "HvrSecReticleMat" }
                : HvrShaderUtils.CreateUnlitTransparentMaterial("HvrSecReticleMat", new Color(0.9f, 0.95f, 1f, 0.25f));
            _secondaryReticleRenderer.sharedMaterial = _secondaryReticleMaterial;
            _secondaryReticleRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _secondaryReticleRenderer.receiveShadows = false;
            SetSecondaryVisible(false);
        }

        private void OnDestroy()
        {
            HvrServiceRegistry.Unregister(this);
            if (_beamMaterial != null) Destroy(_beamMaterial);
            if (_reticleMaterial != null) Destroy(_reticleMaterial);
            if (_secondaryBeamMaterial != null) Destroy(_secondaryBeamMaterial);
            if (_secondaryReticleMaterial != null) Destroy(_secondaryReticleMaterial);
        }
    }
}
