using System.Collections.Generic;
using HvrGlass.Core;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace HvrGlass.UI
{
    /// <summary>
    /// 共享消费级「柔和影院光晕空间环境」（vr-home 与 vr-player 共用）：
    /// - 3 套一键切换主题：暗夜影院光晕（默认）/ 静谧星空虚空 / 纯黑熄灯沉浸；
    /// - 支持实时低频采色「Ambient Screen Glow」，让暗夜影院随着屏幕画面主色调温柔呼吸；
    /// - 彻底隐藏日常干扰网格与方块，仅在用户进入「设置 → 硬件与标定」时优雅浮现 6DoF 参考晶格。
    /// </summary>
    public sealed class HvrAmbientCinemaEnvironment : MonoBehaviour
    {
        private static readonly int PropZenith = Shader.PropertyToID("_ZenithColor");
        private static readonly int PropHorizon = Shader.PropertyToID("_HorizonColor");
        private static readonly int PropNadir = Shader.PropertyToID("_NadirColor");
        private static readonly int PropGlowColor = Shader.PropertyToID("_GlowColor");
        private static readonly int PropGlowDir = Shader.PropertyToID("_GlowDirection");
        private static readonly int PropGlowIntensity = Shader.PropertyToID("_GlowIntensity");
        private static readonly int PropAuroraIntensity = Shader.PropertyToID("_AuroraIntensity");
        private static readonly int PropDimFactor = Shader.PropertyToID("_DimFactor");

        private readonly List<Material> _ownedMaterials = new List<Material>(12);

        private Material _domeMat;
        private Material _floorMat;
        private Material _floorGlowMat;
        private Material _starMat;
        private GameObject _floorRoot;
        private GameObject _starsRoot;
        private GameObject _calibrationBeaconRoot;
        private Transform _sixDofLiveOrb;
        private Material _sixDofOrbMat;

        private HvrEnvironmentTheme _theme = HvrEnvironmentTheme.DarkCinemaGlow;
        private bool _lightsOutOverride;
        private bool _calibrationBeaconVisible;
        private bool _built;

        private Color _targetGlowColor = new Color(0.14f, 0.30f, 0.52f, 1f);
        private Color _currentGlowColor = new Color(0.14f, 0.30f, 0.52f, 1f);
        private Vector3 _glowDirection = new Vector3(0f, 0.04f, 1f);
        private float _currentDimFactor = 1f;
        private float _currentGlowIntensity = 0.09f;
        private float _currentAuroraIntensity = 1.0f;

        private Vector3 _liveHeadDelta;
        private bool _isSixDofLocked;

        // Zero-stall AsyncGPUReadback 4x4 screen edge color sampler (0ms main-thread GPU wait!)
        private RenderTexture _sampleRt;
        private bool _asyncReadbackPending;
        private float _sampleTimer;
        private Transform _domeTransform;
        private Camera _cachedMainCamera;

        public HvrEnvironmentTheme ActiveTheme => _theme;
        public bool IsLightsOut => _lightsOutOverride || _theme == HvrEnvironmentTheme.PureBlack;

        private void Awake()
        {
            _theme = HvrUiPreferences.EnvironmentTheme;
            EnsureBuilt();
            HvrUiPreferences.OnPreferencesChanged += HandlePrefsChanged;
        }

        private void OnDestroy()
        {
            HvrUiPreferences.OnPreferencesChanged -= HandlePrefsChanged;
            if (_sampleRt != null)
            {
                _sampleRt.Release();
                if (Application.isPlaying) Destroy(_sampleRt); else DestroyImmediate(_sampleRt);
                _sampleRt = null;
            }
            _asyncReadbackPending = false;
            for (int i = 0; i < _ownedMaterials.Count; i++)
            {
                if (_ownedMaterials[i] != null)
                {
                    if (Application.isPlaying) Destroy(_ownedMaterials[i]);
                    else DestroyImmediate(_ownedMaterials[i]);
                }
            }
            _ownedMaterials.Clear();
        }

        private void HandlePrefsChanged()
        {
            SetTheme(HvrUiPreferences.EnvironmentTheme);
        }

        public void EnsureBuilt()
        {
            if (_built) return;
            _built = true;
            BuildEnvironment();
            ApplyThemeImmediate();
        }

        public void SetTheme(HvrEnvironmentTheme theme)
        {
            _theme = theme;
            if (theme != HvrEnvironmentTheme.PureBlack)
            {
                _lightsOutOverride = false;
            }
            RefreshVisibility();
        }

        public void SetLightsDimmed(bool dimmed)
        {
            _lightsOutOverride = dimmed;
            RefreshVisibility();
        }

        public void SetCalibrationBeaconVisible(bool visible)
        {
            _calibrationBeaconVisible = visible;
            if (_calibrationBeaconRoot != null)
            {
                _calibrationBeaconRoot.SetActive(visible);
            }
        }

        public void UpdateSixDofBeacon(Vector3 headDeltaMeters, bool isSixDofActive)
        {
            _liveHeadDelta = headDeltaMeters;
            _isSixDofLocked = isSixDofActive;
        }

        public void SetGlowDirection(Vector3 worldDirection)
        {
            if (worldDirection.sqrMagnitude > 0.001f)
            {
                _glowDirection = worldDirection.normalized;
            }
        }

        public void SetAmbientGlowColor(Color color)
        {
            // Keep glow deeply moody & low-luminance in Linear space so bright white pages never wash out the dark dome!
            Color.RGBToHSV(color, out float h, out float s, out float v);
            if (s < 0.08f)
            {
                // Achromatic/white screen -> gentle cool midnight cinema blue instead of white fog
                h = 0.59f;
                s = 0.45f;
                v = Mathf.Clamp(v * 0.42f, 0.14f, 0.34f);
            }
            else
            {
                s = Mathf.Clamp(s * 0.65f, 0.18f, 0.55f);
                v = Mathf.Clamp(v * 0.52f, 0.14f, 0.40f);
            }
            _targetGlowColor = Color.HSVToRGB(h, s, v);
        }

        /// <summary>
        /// 零阻塞异步 GPU 采色（AsyncGPUReadback，每 0.90s 采一次 4×4，彻底消除 ReadPixels 管线停顿，稳锁 90Hz）。
        /// </summary>
        public void SampleAmbientFromScreenTexture(Texture screenTex)
        {
            if (screenTex == null || IsLightsOut || !Application.isPlaying || _asyncReadbackPending) return;
            _sampleTimer += Time.unscaledDeltaTime;
            if (_sampleTimer < 0.90f) return;
            _sampleTimer = 0f;

            try
            {
                if (_sampleRt == null)
                {
                    _sampleRt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    _sampleRt.Create();
                }

                RenderTexture prevActive = RenderTexture.active;
                Graphics.Blit(screenTex, _sampleRt);
                RenderTexture.active = prevActive;
                _asyncReadbackPending = true;
                AsyncGPUReadback.Request(_sampleRt, 0, TextureFormat.RGBA32, req =>
                {
                    _asyncReadbackPending = false;
                    if (this == null || req.hasError) return;
                    NativeArray<Color32> px = req.GetData<Color32>();
                    if (!px.IsCreated || px.Length == 0) return;

                    float r = 0f, g = 0f, b = 0f;
                    for (int i = 0; i < px.Length; i++)
                    {
                        r += px[i].r / 255f;
                        g += px[i].g / 255f;
                        b += px[i].b / 255f;
                    }
                    float inv = 1f / px.Length;
                    SetAmbientGlowColor(new Color(r * inv, g * inv, b * inv, 1f));
                });
            }
            catch
            {
                _asyncReadbackPending = false;
            }
        }

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;
            float smooth = 1f - Mathf.Exp(-3.2f * dt);

            _currentGlowColor = Color.Lerp(_currentGlowColor, _targetGlowColor, smooth);

            float wantDim = IsLightsOut ? 0.0f : 1.0f;
            float wantGlow = IsLightsOut
                ? 0.0f
                : (_theme == HvrEnvironmentTheme.StarryVoid ? 0.05f : 0.10f);
            float wantAurora = (!IsLightsOut && _theme == HvrEnvironmentTheme.DarkCinemaGlow) ? 1.0f : 0.0f;

            _currentDimFactor = Mathf.Lerp(_currentDimFactor, wantDim, 1f - Mathf.Exp(-6.0f * dt));
            _currentGlowIntensity = Mathf.Lerp(_currentGlowIntensity, wantGlow, 1f - Mathf.Exp(-5.0f * dt));
            _currentAuroraIntensity = Mathf.Lerp(_currentAuroraIntensity, wantAurora, 1f - Mathf.Exp(-3.5f * dt));

            if (_domeMat != null)
            {
                _domeMat.SetColor(PropGlowColor, _currentGlowColor);
                _domeMat.SetVector(PropGlowDir, new Vector4(_glowDirection.x, _glowDirection.y, _glowDirection.z, 0f));
                _domeMat.SetFloat(PropGlowIntensity, _currentGlowIntensity);
                _domeMat.SetFloat(PropAuroraIntensity, _currentAuroraIntensity);
                _domeMat.SetFloat(PropDimFactor, _currentDimFactor);
            }

            if (_floorGlowMat != null)
            {
                Color fg = _currentGlowColor;
                fg.a = (_theme == HvrEnvironmentTheme.DarkCinemaGlow && !IsLightsOut) ? (0.06f * _currentDimFactor) : 0f;
                _floorGlowMat.color = fg;
            }

            if (_domeTransform != null)
            {
                if (_cachedMainCamera == null) _cachedMainCamera = Camera.main;
                if (_cachedMainCamera != null)
                {
                    _domeTransform.position = _cachedMainCamera.transform.position;
                }
            }

            if (_calibrationBeaconVisible && _sixDofLiveOrb != null)
            {
                Vector3 clamped = new Vector3(
                    Mathf.Clamp(_liveHeadDelta.x, -0.45f, 0.45f),
                    Mathf.Clamp(_liveHeadDelta.y, -0.35f, 0.35f),
                    Mathf.Clamp(_liveHeadDelta.z, -0.45f, 0.45f));
                _sixDofLiveOrb.localPosition = Vector3.Lerp(
                    _sixDofLiveOrb.localPosition,
                    clamped * 0.32f,
                    1f - Mathf.Exp(-14f * dt));
                _sixDofLiveOrb.Rotate(0f, 34f * dt, 16f * dt, Space.Self);
                if (_sixDofOrbMat != null)
                {
                    Color target = _isSixDofLocked ? HvrGlassTheme.StatusEmerald : HvrGlassTheme.AccentPrimary;
                    _sixDofOrbMat.color = Color.Lerp(_sixDofOrbMat.color, target, 0.15f);
                }
            }
        }

        private void ApplyThemeImmediate()
        {
            RefreshVisibility();
            if (_domeMat == null) return;

            if (_theme == HvrEnvironmentTheme.StarryVoid)
            {
                _domeMat.SetColor(PropZenith, new Color(0.006f, 0.009f, 0.018f, 1f));
                _domeMat.SetColor(PropHorizon, new Color(0.015f, 0.022f, 0.038f, 1f));
                _domeMat.SetColor(PropNadir, new Color(0.006f, 0.008f, 0.014f, 1f));
            }
            else
            {
                _domeMat.SetColor(PropZenith, new Color(0.011f, 0.015f, 0.025f, 1f));
                _domeMat.SetColor(PropHorizon, new Color(0.026f, 0.036f, 0.058f, 1f));
                _domeMat.SetColor(PropNadir, new Color(0.012f, 0.016f, 0.025f, 1f));
            }
        }

        private void RefreshVisibility()
        {
            bool pureBlack = IsLightsOut;
            if (_floorRoot != null)
            {
                _floorRoot.SetActive(!pureBlack && _theme == HvrEnvironmentTheme.DarkCinemaGlow);
            }
            if (_starsRoot != null)
            {
                _starsRoot.SetActive(!pureBlack);
                if (_starMat != null)
                {
                    _starMat.color = _theme == HvrEnvironmentTheme.StarryVoid
                        ? new Color(0.76f, 0.88f, 1.0f, 0.56f)
                        : new Color(0.62f, 0.78f, 0.98f, 0.24f);
                }
            }
            if (_domeMat != null && !pureBlack)
            {
                if (_theme == HvrEnvironmentTheme.StarryVoid)
                {
                    _domeMat.SetColor(PropZenith, new Color(0.006f, 0.009f, 0.018f, 1f));
                    _domeMat.SetColor(PropHorizon, new Color(0.015f, 0.022f, 0.038f, 1f));
                    _domeMat.SetColor(PropNadir, new Color(0.006f, 0.008f, 0.014f, 1f));
                }
                else
                {
                    _domeMat.SetColor(PropZenith, new Color(0.011f, 0.015f, 0.025f, 1f));
                    _domeMat.SetColor(PropHorizon, new Color(0.026f, 0.036f, 0.058f, 1f));
                    _domeMat.SetColor(PropNadir, new Color(0.012f, 0.016f, 0.025f, 1f));
                }
            }
        }

        private void BuildEnvironment()
        {
            // 1. Seamless smooth-gradient cinema dome (zero wireframe / zero banding)
            Shader domeShader = Resources.Load<Shader>("Shaders/HvrAmbientCinemaDome");
            if (domeShader == null) domeShader = Shader.Find("HvrGlass/AmbientCinemaDome");
            if (domeShader != null)
            {
                GameObject domeGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                domeGo.name = "AmbientCinemaDome";
                domeGo.transform.SetParent(transform, false);
                domeGo.transform.localScale = Vector3.one * 72f;
                _domeTransform = domeGo.transform;
                _domeMat = new Material(domeShader) { name = "HvrAmbientDomeMat" };
                _ownedMaterials.Add(_domeMat);
                PrepareVisual(domeGo, _domeMat);
            }

            // 2. Soft matte dark lounge floor disc + subtle ambient reflection disc (no harsh neon rings!)
            _floorRoot = new GameObject("SpatialLoungeFloor");
            _floorRoot.transform.SetParent(transform, false);

            _floorMat = CreateMat("LoungeFloorMat", new Color(0.024f, 0.030f, 0.044f, 1f), 2000);
            GameObject floorDisc = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            floorDisc.name = "MatteFloorDisc";
            floorDisc.transform.SetParent(_floorRoot.transform, false);
            floorDisc.transform.localPosition = new Vector3(0f, -0.025f, 0f);
            floorDisc.transform.localScale = new Vector3(11.5f, 0.02f, 11.5f);
            PrepareVisual(floorDisc, _floorMat);

            // Soft radial ambient light pool texture on floor
            GameObject glowQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            glowQuad.name = "FloorAmbientPool";
            glowQuad.transform.SetParent(_floorRoot.transform, false);
            glowQuad.transform.localPosition = new Vector3(0f, 0.002f, 1.4f);
            glowQuad.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            glowQuad.transform.localScale = new Vector3(7.5f, 5.5f, 1f);
            _floorGlowMat = HvrShaderUtils.CreateUnlitTransparentMaterial("FloorAmbientPoolMat", new Color(0.28f, 0.56f, 0.88f, 0.14f));
            _floorGlowMat.mainTexture = CreateRadialSoftGlowTexture(128);
            _floorGlowMat.renderQueue = 2500;
            _ownedMaterials.Add(_floorGlowMat);
            PrepareVisual(glowQuad, _floorGlowMat);

            // 2b. Subtle architectural dark horizon sill (grounds the circular lounge cleanly)
            GameObject horizonSill = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            horizonSill.name = "LoungeHorizonSill";
            horizonSill.transform.SetParent(transform, false);
            horizonSill.transform.localPosition = new Vector3(0f, -0.04f, 0f);
            horizonSill.transform.localScale = new Vector3(13.2f, 0.015f, 13.2f);
            PrepareVisual(horizonSill, CreateMat("LoungeHorizonSillMat", new Color(0.016f, 0.020f, 0.032f, 1f), 1995));

            // 3. Delicate micro-starfield batched into 1 single Mesh (1 draw call instead of 96!)
            _starsRoot = new GameObject("MicroStarfield");
            _starsRoot.transform.SetParent(transform, false);
            _starMat = CreateMat("MicroStarMat", new Color(0.65f, 0.80f, 1.0f, 0.28f), 2400);
            BuildBatchedStarfieldMesh(_starsRoot, _starMat, 96);

            // 4. On-demand 6DoF Spatial Calibration Reference Beacon (hidden by default; shown ONLY in Calibration!)
            BuildCalibrationBeacon();
        }

        private void BuildCalibrationBeacon()
        {
            _calibrationBeaconRoot = new GameObject("CalibrationSixDofBeacon");
            _calibrationBeaconRoot.transform.SetParent(transform, false);
            _calibrationBeaconRoot.transform.localPosition = new Vector3(0f, 0.56f, 1.50f);

            Material xMat = CreateMat("CalAxisX", new Color(0.97f, 0.44f, 0.44f, 0.78f), 2650);
            Material yMat = CreateMat("CalAxisY", new Color(0.20f, 0.83f, 0.60f, 0.78f), 2650);
            Material zMat = CreateMat("CalAxisZ", new Color(0.35f, 0.78f, 0.98f, 0.78f), 2650);

            CreateAxisBar(_calibrationBeaconRoot.transform, "AxisX", new Vector3(0.06f, 0f, 0f), new Vector3(0.12f, 0.005f, 0.005f), xMat);
            CreateAxisBar(_calibrationBeaconRoot.transform, "AxisY", new Vector3(0f, 0.06f, 0f), new Vector3(0.005f, 0.12f, 0.005f), yMat);
            CreateAxisBar(_calibrationBeaconRoot.transform, "AxisZ", new Vector3(0f, 0f, 0.06f), new Vector3(0.005f, 0.005f, 0.12f), zMat);

            _sixDofOrbMat = CreateMat("CalOrbMat", HvrGlassTheme.StatusEmerald, 2660);
            GameObject orb = GameObject.CreatePrimitive(PrimitiveType.Cube);
            orb.name = "LiveHeadOffsetCrystal";
            orb.transform.SetParent(_calibrationBeaconRoot.transform, false);
            orb.transform.localScale = Vector3.one * 0.034f;
            PrepareVisual(orb, _sixDofOrbMat);
            _sixDofLiveOrb = orb.transform;

            _calibrationBeaconRoot.SetActive(false);
        }

        private static Texture2D CreateRadialSoftGlowTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var cols = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                float ny = ((y + 0.5f) / size) * 2f - 1f;
                for (int x = 0; x < size; x++)
                {
                    float nx = ((x + 0.5f) / size) * 2f - 1f;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    float a = Mathf.Pow(Mathf.Clamp01(1f - r), 2.4f);
                    cols[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(cols);
            tex.Apply(false, false);
            return tex;
        }

        private static void BuildBatchedStarfieldMesh(GameObject host, Material mat, int starCount)
        {
            var rng = new System.Random(20261227);
            var verts = new Vector3[starCount * 4];
            var uvs = new Vector2[starCount * 4];
            var tris = new int[starCount * 6];

            for (int i = 0; i < starCount; i++)
            {
                float az = (float)(rng.NextDouble() * Mathf.PI * 2.0);
                float el = (float)(0.08 + rng.NextDouble() * 1.35);
                float radius = 20f + (float)rng.NextDouble() * 10f;
                Vector3 center = new Vector3(
                    Mathf.Cos(el) * Mathf.Sin(az) * radius,
                    Mathf.Sin(el) * radius,
                    Mathf.Cos(el) * Mathf.Cos(az) * radius);

                Vector3 toOrigin = (-center).normalized;
                Vector3 right = Vector3.Cross(Vector3.up, toOrigin);
                if (right.sqrMagnitude < 0.001f) right = Vector3.right;
                right.Normalize();
                Vector3 up = Vector3.Cross(toOrigin, right).normalized;

                float half = (0.030f + (float)rng.NextDouble() * 0.032f) * 0.5f;
                int v = i * 4;
                verts[v + 0] = center - right * half - up * half;
                verts[v + 1] = center - right * half + up * half;
                verts[v + 2] = center + right * half + up * half;
                verts[v + 3] = center + right * half - up * half;

                uvs[v + 0] = new Vector2(0f, 0f);
                uvs[v + 1] = new Vector2(0f, 1f);
                uvs[v + 2] = new Vector2(1f, 1f);
                uvs[v + 3] = new Vector2(1f, 0f);

                int t = i * 6;
                tris[t + 0] = v + 0;
                tris[t + 1] = v + 1;
                tris[t + 2] = v + 2;
                tris[t + 3] = v + 0;
                tris[t + 4] = v + 2;
                tris[t + 5] = v + 3;
            }

            var mesh = new Mesh { name = "HvrBatchedStarfieldMesh" };
            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();

            var mf = host.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = host.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        private static void CreateAxisBar(Transform parent, string name, Vector3 pos, Vector3 scale, Material mat)
        {
            GameObject bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
            bar.name = name;
            bar.transform.SetParent(parent, false);
            bar.transform.localPosition = pos;
            bar.transform.localScale = scale;
            PrepareVisual(bar, mat);
        }

        private Material CreateMat(string matName, Color color, int queue)
        {
            Material mat;
            if (color.a >= 0.99f)
            {
                Shader s = Shader.Find("Unlit/Color");
                mat = s != null
                    ? new Material(s) { name = matName, color = color }
                    : HvrShaderUtils.CreateUnlitTransparentMaterial(matName, color);
            }
            else
            {
                mat = HvrShaderUtils.CreateUnlitTransparentMaterial(matName, color);
            }
            mat.renderQueue = queue;
            _ownedMaterials.Add(mat);
            return mat;
        }

        private static void PrepareVisual(GameObject go, Material mat)
        {
            var col = go.GetComponent<Collider>();
            if (col != null)
            {
                if (Application.isPlaying) Destroy(col);
                else DestroyImmediate(col);
            }
            var r = go.GetComponent<Renderer>();
            if (r != null)
            {
                r.sharedMaterial = mat;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
        }
    }
}
