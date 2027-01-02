using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 驱动 HvrGlass/SpatialGlassUI.shader 的轻量组件：
    /// 自动同步 RectTransform 真实像素尺寸、SDF 真圆角半径、1px 镜面高光边、内衬环境光与实时指针追光高光（Specular Hover）。
    /// </summary>
    [RequireComponent(typeof(Image))]
    public sealed class HvrGlassGraphic : MonoBehaviour
    {
        private static readonly int PropRectSize = Shader.PropertyToID("_RectSize");
        private static readonly int PropCornerRadius = Shader.PropertyToID("_CornerRadius");
        private static readonly int PropRimColor = Shader.PropertyToID("_RimColor");
        private static readonly int PropRimWidth = Shader.PropertyToID("_RimWidth");
        private static readonly int PropHoverUV = Shader.PropertyToID("_HoverUV");
        private static readonly int PropHoverIntensity = Shader.PropertyToID("_HoverIntensity");
        private static readonly int PropHoverColor = Shader.PropertyToID("_HoverColor");
        private static readonly int PropRippleUV = Shader.PropertyToID("_RippleUV");
        private static readonly int PropRippleProgress = Shader.PropertyToID("_RippleProgress");
        private static readonly int PropRippleColor = Shader.PropertyToID("_RippleColor");
        private static readonly int PropFlowBorderStrength = Shader.PropertyToID("_FlowBorderStrength");
        private static readonly int PropFlowBorderSpeed = Shader.PropertyToID("_FlowBorderSpeed");
        private static readonly int PropFlowColorA = Shader.PropertyToID("_FlowColorA");
        private static readonly int PropFlowColorB = Shader.PropertyToID("_FlowColorB");
        private static readonly int PropAccentGlowColor = Shader.PropertyToID("_AccentGlowColor");
        private static readonly int PropAccentGlowStrength = Shader.PropertyToID("_AccentGlowStrength");

        private static Shader s_GlassShader;
        private static Sprite s_UnitWhiteSprite;
        private static Texture2D s_UnitWhiteTex;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            s_GlassShader = null;
            s_UnitWhiteSprite = null;
            s_UnitWhiteTex = null;
        }

        public static Sprite GetUnitWhiteSprite()
        {
            if (s_UnitWhiteSprite != null) return s_UnitWhiteSprite;
            if (s_UnitWhiteTex == null)
            {
                s_UnitWhiteTex = new Texture2D(4, 4, TextureFormat.RGBA32, false, false)
                {
                    name = "HvrGlassUnitWhiteTex",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Point
                };
                var pixels = new Color32[16];
                for (int i = 0; i < 16; i++) pixels[i] = new Color32(255, 255, 255, 255);
                s_UnitWhiteTex.SetPixels32(pixels);
                s_UnitWhiteTex.Apply(false, true);
            }
            // FullRect guarantees DataUtility.GetOuterUV == (0, 0, 1, 1) so Image.GenerateSimpleSprite NEVER outputs zero UVs!
            s_UnitWhiteSprite = Sprite.Create(
                s_UnitWhiteTex,
                new Rect(0f, 0f, 4f, 4f),
                new Vector2(0.5f, 0.5f),
                100f,
                0u,
                SpriteMeshType.FullRect);
            s_UnitWhiteSprite.name = "HvrGlassUnitWhiteSprite";
            return s_UnitWhiteSprite;
        }

        private Image _image;
        private RectTransform _rect;
        private Material _materialInstance;

        private float _cornerRadius = 18f;
        private Color _rimColor = HvrGlassTheme.GlassRimHighlight;
        private float _rimWidth = 1.25f;
        private Color _accentGlowColor = HvrGlassTheme.AccentPrimary;
        private float _accentGlowStrength;

        private Vector2 _targetHoverUv = new Vector2(0.5f, 0.5f);
        private Vector2 _currentHoverUv = new Vector2(0.5f, 0.5f);
        private float _targetHoverIntensity;
        private float _currentHoverIntensity;
        private bool _hoverActive;

        private bool _rippleActive;
        private float _rippleProgress;
        private float _rippleDuration = 0.28f;

        private float _flowBorderStrength;
        private float _flowBorderSpeed = 2.0f;
        private Color _flowColorA = HvrGlassTheme.StatusEmerald;
        private Color _flowColorB = HvrGlassTheme.AccentPrimary;

        private int _nextSizeCheckFrame;
        private Vector2 _lastAppliedSize;

        public Material MaterialInstance => _materialInstance;

        public void Configure(
            Color baseColor,
            float cornerRadius,
            Color? rimColor = null,
            float rimWidth = 1.25f,
            Color? accentGlowColor = null,
            float accentGlowStrength = 0f)
        {
            EnsureInitialized();
            if (_image != null)
            {
                _image.color = baseColor;
            }

            _cornerRadius = cornerRadius;
            _rimColor = rimColor ?? HvrGlassTheme.GlassRimHighlight;
            _rimWidth = rimWidth;
            _accentGlowColor = accentGlowColor ?? new Color(0.353f, 0.784f, 0.98f, 0.22f);
            _accentGlowStrength = Mathf.Clamp01(accentGlowStrength);

            ApplyStaticProperties();
        }

        public void SetBaseColor(Color color)
        {
            EnsureInitialized();
            if (_image != null)
            {
                _image.color = color;
            }
        }

        public void SetRimColor(Color rimColor)
        {
            EnsureInitialized();
            _rimColor = rimColor;
            if (_materialInstance != null)
            {
                _materialInstance.SetColor(PropRimColor, _rimColor);
            }
        }

        public void SetAccentGlow(Color color, float strength)
        {
            EnsureInitialized();
            _accentGlowColor = color;
            _accentGlowStrength = Mathf.Clamp01(strength);
            if (_materialInstance != null)
            {
                _materialInstance.SetColor(PropAccentGlowColor, _accentGlowColor);
                _materialInstance.SetFloat(PropAccentGlowStrength, _accentGlowStrength);
            }
        }

        public void SetHoverPointerWorldPoint(Vector3 worldPoint, float intensity)
        {
            EnsureInitialized();
            if (_rect != null)
            {
                Vector3 localPt = _rect.InverseTransformPoint(worldPoint);
                Rect r = _rect.rect;
                float u = r.width > 0.001f ? Mathf.Clamp01((localPt.x - r.xMin) / r.width) : 0.5f;
                float v = r.height > 0.001f ? Mathf.Clamp01((localPt.y - r.yMin) / r.height) : 0.5f;
                _targetHoverUv = new Vector2(u, v);
            }
            _targetHoverIntensity = Mathf.Clamp01(intensity);
            _hoverActive = true;
        }

        public void ClearHoverPointer()
        {
            _targetHoverIntensity = 0f;
            if (_currentHoverIntensity > 0.001f) _hoverActive = true;
        }

        /// <summary>
        /// 触发 UI Atlas #76 点击波纹（纯 Shader 从命中点扩散，零额外对象分配）。
        /// </summary>
        public void TriggerRippleAtWorldPoint(Vector3 worldPoint, Color? rippleColor = null, float durationSec = 0.28f)
        {
            EnsureInitialized();
            Vector2 uv = _currentHoverUv;
            if (_rect != null && worldPoint != Vector3.zero)
            {
                Vector3 localPt = _rect.InverseTransformPoint(worldPoint);
                Rect r = _rect.rect;
                float u = r.width > 0.001f ? Mathf.Clamp01((localPt.x - r.xMin) / r.width) : 0.5f;
                float v = r.height > 0.001f ? Mathf.Clamp01((localPt.y - r.yMin) / r.height) : 0.5f;
                uv = new Vector2(u, v);
            }
            TriggerRippleAtUv(uv, rippleColor, durationSec);
        }

        public void TriggerRippleAtUv(Vector2 uv, Color? rippleColor = null, float durationSec = 0.28f)
        {
            EnsureInitialized();
            _rippleDuration = Mathf.Max(0.12f, durationSec);
            _rippleProgress = 0.002f;
            _rippleActive = true;
            if (_materialInstance != null)
            {
                _materialInstance.SetVector(PropRippleUV, new Vector4(uv.x, uv.y, 0f, 0f));
                _materialInstance.SetFloat(PropRippleProgress, _rippleProgress);
                if (rippleColor.HasValue)
                {
                    _materialInstance.SetColor(PropRippleColor, rippleColor.Value);
                }
            }
        }

        /// <summary>
        /// 启用/关闭 UI Atlas #245 流转彩边（仅作用于 1.5px 玻璃细边，适合语音聆听/AI 思考态）。
        /// </summary>
        public void SetFlowBorder(float strength, float speed = 2.0f, Color? colorA = null, Color? colorB = null)
        {
            EnsureInitialized();
            _flowBorderStrength = Mathf.Clamp01(strength);
            _flowBorderSpeed = speed;
            if (colorA.HasValue) _flowColorA = colorA.Value;
            if (colorB.HasValue) _flowColorB = colorB.Value;

            if (_materialInstance != null)
            {
                _materialInstance.SetFloat(PropFlowBorderStrength, _flowBorderStrength);
                _materialInstance.SetFloat(PropFlowBorderSpeed, _flowBorderSpeed);
                _materialInstance.SetColor(PropFlowColorA, _flowColorA);
                _materialInstance.SetColor(PropFlowColorB, _flowColorB);
            }
        }

        private void Awake()
        {
            EnsureInitialized();
        }

        private void Update()
        {
            if (_materialInstance == null || _rect == null) return;

            int frame = Time.frameCount;
            if (frame >= _nextSizeCheckFrame)
            {
                _nextSizeCheckFrame = frame + 20 + (Mathf.Abs(GetInstanceID()) & 15);
                Vector2 sz = _rect.rect.size;
                if ((sz - _lastAppliedSize).sqrMagnitude > 0.04f && sz.x > 1f && sz.y > 1f)
                {
                    _lastAppliedSize = sz;
                    _materialInstance.SetVector(PropRectSize, new Vector4(sz.x, sz.y, 0f, 0f));
                }
            }

            if (_rippleActive)
            {
                _rippleProgress += Time.unscaledDeltaTime / _rippleDuration;
                if (_rippleProgress >= 1f)
                {
                    _rippleProgress = 0f;
                    _rippleActive = false;
                }
                _materialInstance.SetFloat(PropRippleProgress, _rippleProgress);
            }

            if (!_hoverActive) return;

            if (Mathf.Abs(_currentHoverIntensity - _targetHoverIntensity) > 0.002f || _currentHoverIntensity > 0.002f)
            {
                float k = 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime);
                _currentHoverIntensity = Mathf.Lerp(_currentHoverIntensity, _targetHoverIntensity, k);
                _currentHoverUv = Vector2.Lerp(_currentHoverUv, _targetHoverUv, k);
                if (_targetHoverIntensity <= 0.001f && _currentHoverIntensity <= 0.003f)
                {
                    _currentHoverIntensity = 0f;
                    _hoverActive = false;
                }
                _materialInstance.SetFloat(PropHoverIntensity, _currentHoverIntensity);
                _materialInstance.SetVector(PropHoverUV, new Vector4(_currentHoverUv.x, _currentHoverUv.y, 0f, 0f));
            }
            else
            {
                _hoverActive = false;
            }
        }

        private void OnDestroy()
        {
            if (_materialInstance != null)
            {
                if (Application.isPlaying) Destroy(_materialInstance);
                else DestroyImmediate(_materialInstance);
                _materialInstance = null;
            }
        }

        private void EnsureInitialized()
        {
            if (_image == null) _image = GetComponent<Image>();
            if (_rect == null) _rect = GetComponent<RectTransform>();

            if (_image != null && _image.sprite == null)
            {
                _image.sprite = GetUnitWhiteSprite();
                _image.type = Image.Type.Simple;
            }

            if (_materialInstance == null && _image != null)
            {
                if (s_GlassShader == null)
                {
                    s_GlassShader = Resources.Load<Shader>("Shaders/HvrSpatialGlassUI");
                    if (s_GlassShader == null) s_GlassShader = Shader.Find("HvrGlass/SpatialGlassUI");
                }

                if (s_GlassShader != null)
                {
                    _materialInstance = new Material(s_GlassShader) { name = "HvrSpatialGlassUI_Inst" };
                    _materialInstance.SetColor("_Color", Color.white);
                    _materialInstance.SetColor(PropHoverColor, new Color(0.88f, 0.96f, 1.0f, 0.24f));
                    _image.material = _materialInstance;
                }
            }
        }

        private void ApplyStaticProperties()
        {
            if (_materialInstance == null || _rect == null) return;
            Vector2 sz = _rect.rect.size;
            if (sz.x < 1f || sz.y < 1f) sz = _rect.sizeDelta;
            _lastAppliedSize = sz;
            _nextSizeCheckFrame = Time.frameCount + 20 + (Mathf.Abs(GetInstanceID()) & 15);
            _materialInstance.SetVector(PropRectSize, new Vector4(Mathf.Max(4f, sz.x), Mathf.Max(4f, sz.y), 0f, 0f));
            _materialInstance.SetFloat(PropCornerRadius, _cornerRadius);
            _materialInstance.SetColor(PropRimColor, _rimColor);
            _materialInstance.SetFloat(PropRimWidth, _rimWidth);
            _materialInstance.SetColor(PropAccentGlowColor, _accentGlowColor);
            _materialInstance.SetFloat(PropAccentGlowStrength, _accentGlowStrength);
            _materialInstance.SetFloat(PropFlowBorderStrength, _flowBorderStrength);
            _materialInstance.SetFloat(PropFlowBorderSpeed, _flowBorderSpeed);
            _materialInstance.SetColor(PropFlowColorA, _flowColorA);
            _materialInstance.SetColor(PropFlowColorB, _flowColorB);
        }
    }
}
