using HvrApps.VrPlayer.Playback;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.Rendering;

namespace HvrApps.VrPlayer.Projection
{
    /// <summary>
    /// VR 视频投影与巨幕空间管理核心组件：
    /// - 统一调度 2D 平面/曲面巨幕（世界空间锚定，保留 6DoF 真实视差）与 180°/360°/双鱼眼穹顶（随头部平移防畸变）；
    /// - 驱动 HvrVrVideoProjection.shader 的投影、立体、互换眼别与亮度/对比度/饱和度/Gamma 参数；
    /// - 响应 HvrDisplayGovernor.OnRecentered 自动重居中巨幕与全景朝向；
    /// - 自动管理 2D 影院暗室环境与全景纯黑沉浸空间的切换。
    /// </summary>
    public sealed class VrVideoProjectionRig : MonoBehaviour
    {
        private const string ShaderResourcePath = "Shaders/HvrVrVideoProjection";
        private const string ShaderFallbackName = "HvrApps/VrPlayer/VrVideoProjection";
        private const float DomeRadiusMeters = 28f;

        private static readonly int PropMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int PropProjectionMode = Shader.PropertyToID("_ProjectionMode");
        private static readonly int PropStereoMode = Shader.PropertyToID("_StereoMode");
        private static readonly int PropSwapEyes = Shader.PropertyToID("_SwapEyes");
        private static readonly int PropStereoEyeOverride = Shader.PropertyToID("_StereoEyeOverride");
        private static readonly int PropFisheyeFovRad = Shader.PropertyToID("_FisheyeFovRad");
        private static readonly int PropStereoConvergenceRad = Shader.PropertyToID("_StereoConvergenceRad");
        private static readonly int PropStereoVerticalRad = Shader.PropertyToID("_StereoVerticalRad");
        private static readonly int PropDomeZoom = Shader.PropertyToID("_DomeZoom");
        private static readonly int PropBrightness = Shader.PropertyToID("_Brightness");
        private static readonly int PropContrast = Shader.PropertyToID("_Contrast");
        private static readonly int PropSaturation = Shader.PropertyToID("_Saturation");
        private static readonly int PropGamma = Shader.PropertyToID("_Gamma");
        private static readonly int PropSharpness = Shader.PropertyToID("_Sharpness");
        private static readonly int PropCullMode = Shader.PropertyToID("_CullMode");
        private static readonly int PropZWriteMode = Shader.PropertyToID("_ZWriteMode");

        private IHvrInputService _inputService;
        private HvrDisplayGovernor _displayGovernor;

        private GameObject _flatScreenGo;
        private MeshFilter _flatScreenFilter;
        private MeshRenderer _flatScreenRenderer;
        private Mesh _flatScreenMesh;
        private Material _flatScreenMaterial;

        private GameObject _domeGo;
        private MeshFilter _domeFilter;
        private MeshRenderer _domeRenderer;
        private Mesh _domeMesh;
        private Material _domeMaterial;

        private GameObject _cinemaEnvRoot;
        private HvrAmbientCinemaEnvironment _ambientEnv;

        private Texture _activeTexture;
        private float _rawVideoAspect = 16f / 9f;

        private VrProjectionMode _projectionMode = VrProjectionMode.Flat2D;
        private VrStereoMode _stereoMode = VrStereoMode.Mono;
        private bool _swapEyes;
        private VrStereoEyeOverride _stereoEyeOverride = VrStereoEyeOverride.AutoXrStereo;
        private VrImageSettings _imageSettings = VrImageSettings.Default;
        private VrScreenSettings _screenSettings = VrScreenSettings.Default;
        private bool _cinemaEnvironmentEnabled = true;

        private float _recenterBaseYawDeg;
        private Vector3 _flatScreenAnchorOrigin = new Vector3(0f, 1.25f, 0f);
        private float _flatScreenAnchorYawDeg;
        private bool _hasInitialAnchor;
        private int _pendingRecenterFrames;
        private bool _pendingRecenterIncludePitch;
        private float _autoConvergenceOffsetDeg;
        private float _autoVerticalOffsetDeg;

        public Texture ActiveTexture => _activeTexture;
        public float AutoConvergenceOffsetDeg => _autoConvergenceOffsetDeg;
        public float AutoVerticalOffsetDeg => _autoVerticalOffsetDeg;
        public VrProjectionMode ProjectionMode => _projectionMode;
        public VrStereoMode StereoMode => _stereoMode;
        public bool SwapEyes => _swapEyes;
        public VrStereoEyeOverride StereoEyeOverride => _stereoEyeOverride;
        public VrImageSettings ImageSettings => _imageSettings;
        public VrScreenSettings ScreenSettings => _screenSettings;
        public bool CinemaEnvironmentEnabled => _cinemaEnvironmentEnabled;

        private void Awake()
        {
            BuildProjectionGeometry();
            BuildSubtleCinemaEnvironment();
            ApplyAllMaterialProperties();
            UpdateActiveRendererVisibility();
        }

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _inputService);
            HvrServiceRegistry.TryResolve(out _displayGovernor);

            if (_displayGovernor != null)
            {
                _displayGovernor.OnRecentered += HandleSystemRecentered;
            }

            // 延迟到输入管理器完成首几帧真实头显高度与朝向采集后再锚定屏幕，避免锚定在 (0,0,0) 地板处
            _hasInitialAnchor = false;
            _pendingRecenterFrames = 4;
        }

        private void OnDestroy()
        {
            if (_displayGovernor != null)
            {
                _displayGovernor.OnRecentered -= HandleSystemRecentered;
            }

            if (_flatScreenMesh != null) Destroy(_flatScreenMesh);
            if (_domeMesh != null) Destroy(_domeMesh);
            if (_flatScreenMaterial != null) Destroy(_flatScreenMaterial);
            if (_domeMaterial != null) Destroy(_domeMaterial);
        }

        private void LateUpdate()
        {
            if (!TryGetHeadPose(out Vector3 headPos, out Quaternion headRot))
            {
                return;
            }

            if (!_hasInitialAnchor)
            {
                if (_pendingRecenterFrames > 0)
                {
                    _pendingRecenterFrames--;
                    if (_pendingRecenterFrames == 0)
                    {
                        RecenterDisplay();
                    }
                }
                else
                {
                    RecenterDisplay();
                }
            }
            else if (_pendingRecenterFrames > 0)
            {
                _pendingRecenterFrames--;
                if (_pendingRecenterFrames == 0)
                {
                    bool includePitch = _pendingRecenterIncludePitch;
                    _pendingRecenterIncludePitch = false;
                    RecenterDisplay(includePitch);
                }
            }

            // 180° / 360° / 双鱼眼穹顶始终以人眼为球心平移，消除 6DoF 微小位移带来的地平线透视畸变
            // DomePitchOffsetDeg > 0 时取负 X 旋转，把画面下半部分抬高至平视前方（无需低头看下半身/近景）
            if (_domeGo != null && _domeGo.activeSelf)
            {
                _domeGo.transform.position = headPos;
                float totalYaw = _recenterBaseYawDeg + _screenSettings.DomeYawOffsetDeg;
                _domeGo.transform.rotation = Quaternion.Euler(
                    -_screenSettings.DomePitchOffsetDeg,
                    totalYaw,
                    _screenSettings.DomeRollOffsetDeg);
            }
            else if (_ambientEnv != null && _cinemaEnvRoot != null && _cinemaEnvRoot.activeSelf && _activeTexture != null)
            {
                // 2D 影院巨幕模式下低频采样影片画面主色调，为柔和暗室穹顶注入实时影院光晕
                if (_flatScreenGo != null)
                {
                    _ambientEnv.SetGlowDirection(_flatScreenGo.transform.forward);
                }
                _ambientEnv.SampleAmbientFromScreenTexture(_activeTexture);
            }
        }

        public void SetVideoTexture(Texture texture, float rawAspectRatio)
        {
            _activeTexture = texture;
            if (rawAspectRatio > 0.1f && !float.IsNaN(rawAspectRatio) && !float.IsInfinity(rawAspectRatio))
            {
                _rawVideoAspect = Mathf.Clamp(rawAspectRatio, 0.4f, 4.5f);
            }

            if (_flatScreenMaterial != null)
            {
                _flatScreenMaterial.SetTexture(PropMainTex, _activeTexture != null ? _activeTexture : Texture2D.blackTexture);
            }

            if (_domeMaterial != null)
            {
                _domeMaterial.SetTexture(PropMainTex, _activeTexture != null ? _activeTexture : Texture2D.blackTexture);
            }

            RebuildFlatScreenGeometry();
        }

        public void SetProjectionMode(VrProjectionMode mode)
        {
            if (_projectionMode == mode)
            {
                return;
            }

            _projectionMode = mode;
            ApplyAllMaterialProperties();
            UpdateActiveRendererVisibility();
            RecenterDisplay();
        }

        public void SetStereoMode(VrStereoMode mode)
        {
            if (_stereoMode == mode)
            {
                return;
            }

            _stereoMode = mode;
            ApplyAllMaterialProperties();
            RebuildFlatScreenGeometry();
        }

        public void SetSwapEyes(bool swap)
        {
            _swapEyes = swap;
            ApplyAllMaterialProperties();
        }

        public void SetStereoEyeOverride(VrStereoEyeOverride eyeOverride)
        {
            _stereoEyeOverride = eyeOverride;
            ApplyAllMaterialProperties();
        }

        public void SetImageSettings(VrImageSettings settings)
        {
            settings.Brightness = Mathf.Clamp(settings.Brightness, -0.5f, 0.5f);
            settings.Contrast = Mathf.Clamp(settings.Contrast, 0.5f, 2.0f);
            settings.Saturation = Mathf.Clamp(settings.Saturation, 0.0f, 2.0f);
            settings.Gamma = Mathf.Clamp(settings.Gamma, 0.5f, 2.0f);
            settings.Sharpness = Mathf.Clamp01(settings.Sharpness);
            _imageSettings = settings;
            ApplyAllMaterialProperties();
        }

        public void SetAutoConvergenceOffsetDeg(float autoDeg)
        {
            SetAutoStereoAlignmentDeg(autoDeg, _autoVerticalOffsetDeg);
        }

        public void SetAutoStereoAlignmentDeg(float autoConvDeg, float autoVertDeg)
        {
            float clampedConv = Mathf.Clamp(autoConvDeg, -6f, 10f);
            float clampedVert = Mathf.Clamp(autoVertDeg, -2.5f, 2.5f);
            if (Mathf.Abs(clampedConv - _autoConvergenceOffsetDeg) > 0.005f ||
                Mathf.Abs(clampedVert - _autoVerticalOffsetDeg) > 0.003f)
            {
                _autoConvergenceOffsetDeg = clampedConv;
                _autoVerticalOffsetDeg = clampedVert;
                ApplyAllMaterialProperties();
            }
        }

        public Vector3 GetGazeDirectionInDomeLocalSpace()
        {
            if (!TryGetHeadPose(out _, out Quaternion headRot))
            {
                return Vector3.forward;
            }

            Vector3 worldFwd = headRot * Vector3.forward;
            if (_domeGo != null && _domeGo.activeSelf)
            {
                return _domeGo.transform.InverseTransformDirection(worldFwd).normalized;
            }

            if (_flatScreenGo != null)
            {
                return _flatScreenGo.transform.InverseTransformDirection(worldFwd).normalized;
            }

            return worldFwd.normalized;
        }

        public void ResetImageSettings()
        {
            SetImageSettings(VrImageSettings.Default);
        }

        public void SetScreenSettings(VrScreenSettings settings)
        {
            settings.ScreenDistanceMeters = Mathf.Clamp(settings.ScreenDistanceMeters, 1.5f, 8.0f);
            settings.ScreenWidthMeters = Mathf.Clamp(settings.ScreenWidthMeters, 1.6f, 8.0f);
            settings.ScreenCurvatureDeg = Mathf.Clamp(settings.ScreenCurvatureDeg, 0f, 110f);
            settings.DomeYawOffsetDeg = Mathf.Clamp(settings.DomeYawOffsetDeg, -180f, 180f);
            settings.DomePitchOffsetDeg = Mathf.Clamp(settings.DomePitchOffsetDeg, -75f, 89.5f);
            settings.DomeRollOffsetDeg = Mathf.Clamp(settings.DomeRollOffsetDeg, -15f, 15f);
            settings.FisheyeFovDeg = Mathf.Clamp(settings.FisheyeFovDeg, 140f, 230f);
            settings.StereoConvergenceDeg = Mathf.Clamp(settings.StereoConvergenceDeg, -12f, 12f);
            settings.StereoVerticalDeg = Mathf.Clamp(settings.StereoVerticalDeg, -4f, 4f);
            settings.DomeZoom = Mathf.Clamp(settings.DomeZoom <= 0.01f ? 1.0f : settings.DomeZoom, 0.70f, 1.40f);

            bool geomChanged =
                Mathf.Abs(_screenSettings.ScreenWidthMeters - settings.ScreenWidthMeters) > 0.0005f ||
                Mathf.Abs(_screenSettings.ScreenCurvatureDeg - settings.ScreenCurvatureDeg) > 0.05f;

            _screenSettings = settings;
            if (geomChanged)
            {
                RebuildFlatScreenGeometry();
            }
            UpdateFlatScreenTransform();
            ApplyAllMaterialProperties();
        }

        public void ResetScreenSettings()
        {
            SetScreenSettings(VrScreenSettings.Default);
            RecenterDisplay();
        }

        public void SetCinemaEnvironmentEnabled(bool enabled)
        {
            _cinemaEnvironmentEnabled = enabled;
            if (_ambientEnv != null)
            {
                _ambientEnv.SetLightsDimmed(!enabled);
            }
            UpdateActiveRendererVisibility();
        }

        public void SetEnvironmentTheme(HvrEnvironmentTheme theme)
        {
            HvrUiPreferences.EnvironmentTheme = theme;
            if (_ambientEnv != null)
            {
                _ambientEnv.SetTheme(theme);
            }
            _cinemaEnvironmentEnabled = theme != HvrEnvironmentTheme.PureBlack;
            UpdateActiveRendererVisibility();
        }

        public void SetCalibrationBeaconVisible(bool visible)
        {
            if (_ambientEnv != null)
            {
                _ambientEnv.SetCalibrationBeaconVisible(visible);
            }
        }

        /// <summary>
        /// 将当前画面正中心对齐用户当前朝向：
        /// - includePitch = false（默认 R）：水平对齐当前偏航角并保持地平线水平（重置高低倾角为 0°）；
        /// - includePitch = true（Shift+R）：同时将当前抬头/低头倾角设为画面新基准（适合躺看或锁定特定视角）。
        /// </summary>
        public void RecenterDisplay(bool includePitch = false)
        {
            if (!TryGetHeadPose(out Vector3 headPos, out Quaternion headRot))
            {
                headPos = new Vector3(0f, 1.25f, 0f);
                headRot = Quaternion.identity;
            }

            Vector3 rawForward = headRot * Vector3.forward;
            if (rawForward.sqrMagnitude < 0.0001f)
            {
                rawForward = Vector3.forward;
            }
            rawForward.Normalize();

            Vector3 flatForward = new Vector3(rawForward.x, 0f, rawForward.z);
            Vector3 headToFeet = -(headRot * Vector3.up);
            Vector3 flatFeet = new Vector3(headToFeet.x, 0f, headToFeet.z);

            float yaw;
            if (rawForward.y > 0.72f && flatFeet.sqrMagnitude > 0.01f)
            {
                // 平躺 75°~90° 垂直仰视天花板无奇点定向：巨幕底边自动朝向床尾（脚尖方向），杜绝 90° 天顶随机旋转
                flatFeet.Normalize();
                if (flatForward.sqrMagnitude > 0.002f)
                {
                    float blend = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.72f, 0.94f, rawForward.y));
                    Vector3 mixed = Vector3.Slerp(flatForward.normalized, flatFeet, blend);
                    yaw = mixed.sqrMagnitude > 0.001f
                        ? Mathf.Atan2(mixed.x, mixed.z) * Mathf.Rad2Deg
                        : Mathf.Atan2(flatFeet.x, flatFeet.z) * Mathf.Rad2Deg;
                }
                else
                {
                    yaw = Mathf.Atan2(flatFeet.x, flatFeet.z) * Mathf.Rad2Deg;
                }
            }
            else
            {
                if (flatForward.sqrMagnitude < 0.0001f)
                {
                    flatForward = Vector3.forward;
                }
                flatForward.Normalize();
                yaw = Mathf.Atan2(flatForward.x, flatForward.z) * Mathf.Rad2Deg;
            }

            _flatScreenAnchorOrigin = headPos;
            _flatScreenAnchorYawDeg = yaw;
            _recenterBaseYawDeg = yaw;
            _screenSettings.DomeYawOffsetDeg = 0f;
            _pendingRecenterFrames = 0;
            _pendingRecenterIncludePitch = false;
            if (includePitch || HvrPassthroughRuntimeBridge.IsReclinedMode)
            {
                float headPitchUpDeg = Mathf.Asin(Mathf.Clamp(rawForward.y, -0.999f, 0.999f)) * Mathf.Rad2Deg;
                if (HvrPassthroughRuntimeBridge.IsReclinedMode && Mathf.Abs(headPitchUpDeg) < 14f && !includePitch)
                {
                    headPitchUpDeg = 58f;
                }
                else if (Mathf.Abs(headPitchUpDeg) < 3.5f && !HvrPassthroughRuntimeBridge.IsReclinedMode)
                {
                    // 平视 ±3.5° 内自动吸附至严格水平 0°，避免轻微低/抬头带来微斜
                    headPitchUpDeg = 0f;
                }
                _screenSettings.DomePitchOffsetDeg = Mathf.Clamp(headPitchUpDeg, -65f, 89.5f);
                _screenSettings.DomeRollOffsetDeg = 0f;
            }
            else
            {
                _screenSettings.DomePitchOffsetDeg = 0f;
                _screenSettings.DomeRollOffsetDeg = 0f;
            }

            _hasInitialAnchor = true;

            UpdateFlatScreenTransform();
            UpdateActiveRendererVisibility();

            if (_domeGo != null)
            {
                _domeGo.transform.position = headPos;
                _domeGo.transform.rotation = Quaternion.Euler(
                    -_screenSettings.DomePitchOffsetDeg,
                    _recenterBaseYawDeg,
                    _screenSettings.DomeRollOffsetDeg);
            }
        }

        private void HandleSystemRecentered()
        {
            // R 键或桌面模拟触发系统重居中时，延迟 2 帧对齐（不覆盖刚刚由长按中键设定的高低倾角）
            _pendingRecenterIncludePitch = HvrPassthroughRuntimeBridge.IsReclinedMode;
            _pendingRecenterFrames = 2;
        }

        private void BuildProjectionGeometry()
        {
            Shader projShader = LoadProjectionShader();

            // 1. 2D 平面/曲面巨幕
            _flatScreenGo = new GameObject("VrFlatCurvedScreen");
            _flatScreenGo.transform.SetParent(transform, false);
            _flatScreenFilter = _flatScreenGo.AddComponent<MeshFilter>();
            _flatScreenRenderer = _flatScreenGo.AddComponent<MeshRenderer>();
            _flatScreenRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _flatScreenRenderer.receiveShadows = false;
            _flatScreenRenderer.lightProbeUsage = LightProbeUsage.Off;
            _flatScreenRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;

            _flatScreenMaterial = new Material(projShader)
            {
                name = "HvrFlatScreenVideoMat",
                renderQueue = (int)RenderQueue.Geometry
            };
            _flatScreenMaterial.SetFloat(PropCullMode, (float)CullMode.Back);
            _flatScreenMaterial.SetFloat(PropZWriteMode, 1f);
            _flatScreenRenderer.sharedMaterial = _flatScreenMaterial;

            _flatScreenMesh = new Mesh();
            _flatScreenFilter.sharedMesh = _flatScreenMesh;
            RebuildFlatScreenGeometry();

            // 2. 180° / 360° / 双鱼眼穹顶球体
            _domeGo = new GameObject("VrPanoramicDome");
            _domeGo.transform.SetParent(transform, false);
            _domeGo.transform.localScale = Vector3.one * DomeRadiusMeters;
            _domeFilter = _domeGo.AddComponent<MeshFilter>();
            _domeRenderer = _domeGo.AddComponent<MeshRenderer>();
            _domeRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _domeRenderer.receiveShadows = false;
            _domeRenderer.lightProbeUsage = LightProbeUsage.Off;
            _domeRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;

            _domeMaterial = new Material(projShader)
            {
                name = "HvrPanoramicDomeVideoMat",
                renderQueue = (int)RenderQueue.Background + 10
            };
            _domeMaterial.SetFloat(PropCullMode, (float)CullMode.Front);
            _domeMaterial.SetFloat(PropZWriteMode, 0f);
            _domeRenderer.sharedMaterial = _domeMaterial;

            _domeMesh = VrScreenMeshGenerator.BuildProjectionSphereMesh(null, 1f, 64, 32);
            _domeFilter.sharedMesh = _domeMesh;
        }

        private void BuildSubtleCinemaEnvironment()
        {
            _cinemaEnvRoot = new GameObject("HvrPlayerAmbientCinema");
            _cinemaEnvRoot.transform.SetParent(transform, false);
            _ambientEnv = _cinemaEnvRoot.AddComponent<HvrAmbientCinemaEnvironment>();
            _ambientEnv.EnsureBuilt();
            _ambientEnv.SetTheme(HvrUiPreferences.EnvironmentTheme);
            _ambientEnv.SetLightsDimmed(!_cinemaEnvironmentEnabled);
            _ambientEnv.SetCalibrationBeaconVisible(false);
        }

        private void RebuildFlatScreenGeometry()
        {
            if (_flatScreenMesh == null)
            {
                return;
            }

            float effectiveAspect = ComputeEffective2DAspectRatio();
            float width = _screenSettings.ScreenWidthMeters;
            float height = Mathf.Clamp(width / Mathf.Max(0.4f, effectiveAspect), 0.7f, 5.5f);

            VrScreenMeshGenerator.BuildCurvedScreenMesh(
                _flatScreenMesh,
                width,
                height,
                _screenSettings.ScreenCurvatureDeg,
                64,
                2);
        }

        private float ComputeEffective2DAspectRatio()
        {
            float aspect = _rawVideoAspect;
            // Full-SBS 3D 电影通常宽高比 > 2.6（如 3840x1080 = 3.55），单眼真实比例减半
            if (_stereoMode == VrStereoMode.SideBySide && aspect > 2.6f)
            {
                return aspect * 0.5f;
            }
            // Full-TB 3D 电影通常宽高比 < 1.15（如 1920x2160 = 0.89），单眼真实比例加倍
            if (_stereoMode == VrStereoMode.TopBottom && aspect < 1.15f)
            {
                return aspect * 2.0f;
            }
            return aspect;
        }

        private void UpdateFlatScreenTransform()
        {
            if (_flatScreenGo == null)
            {
                return;
            }

            float totalYaw = _flatScreenAnchorYawDeg + _screenSettings.DomeYawOffsetDeg;
            Quaternion aimRot = Quaternion.Euler(-_screenSettings.DomePitchOffsetDeg, totalYaw, _screenSettings.DomeRollOffsetDeg);
            Vector3 forward = aimRot * Vector3.forward;
            _flatScreenGo.transform.position = _flatScreenAnchorOrigin + forward * _screenSettings.ScreenDistanceMeters;
            // 巨幕默认正面为 -Z，对齐 aimRot 后始终垂直正对观察者视线
            _flatScreenGo.transform.rotation = aimRot;

            // 影院地面始终锚定在观察者眼睛下方 1.35m，绝不切穿或遮挡 2D 巨幕画面
            if (_cinemaEnvRoot != null)
            {
                _cinemaEnvRoot.transform.position = new Vector3(
                    _flatScreenAnchorOrigin.x,
                    _flatScreenAnchorOrigin.y - 1.35f,
                    _flatScreenAnchorOrigin.z);
            }
        }

        private void UpdateActiveRendererVisibility()
        {
            bool isFlat = _projectionMode == VrProjectionMode.Flat2D;
            bool ceilingReclined = HvrPassthroughRuntimeBridge.IsReclinedMode || _screenSettings.DomePitchOffsetDeg > 32f;

            if (_flatScreenGo != null)
            {
                _flatScreenGo.SetActive(isFlat);
            }

            if (_domeGo != null)
            {
                _domeGo.SetActive(!isFlat);
            }

            if (_cinemaEnvRoot != null)
            {
                _cinemaEnvRoot.SetActive(isFlat && _cinemaEnvironmentEnabled && !ceilingReclined);
            }

            Camera cam = Camera.main;
            if (cam != null)
            {
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = (isFlat && _cinemaEnvironmentEnabled && !ceilingReclined)
                    ? new Color(0.018f, 0.022f, 0.035f, 1f)
                    : Color.black;
            }
        }

        private void ApplyAllMaterialProperties()
        {
            ApplyMaterialUniforms(_flatScreenMaterial, VrProjectionMode.Flat2D);
            ApplyMaterialUniforms(_domeMaterial, _projectionMode);
        }

        private void ApplyMaterialUniforms(Material mat, VrProjectionMode mode)
        {
            if (mat == null)
            {
                return;
            }

            mat.SetFloat(PropProjectionMode, (float)mode);
            mat.SetFloat(PropStereoMode, (float)_stereoMode);
            mat.SetFloat(PropSwapEyes, _swapEyes ? 1f : 0f);
            mat.SetFloat(PropStereoEyeOverride, (float)_stereoEyeOverride);
            mat.SetFloat(PropFisheyeFovRad, _screenSettings.FisheyeFovDeg * Mathf.Deg2Rad);
            float totalConvDeg = Mathf.Clamp(_screenSettings.StereoConvergenceDeg + _autoConvergenceOffsetDeg, -14f, 14f);
            float totalVertDeg = Mathf.Clamp(_screenSettings.StereoVerticalDeg + _autoVerticalOffsetDeg, -4.5f, 4.5f);
            mat.SetFloat(PropStereoConvergenceRad, totalConvDeg * Mathf.Deg2Rad);
            mat.SetFloat(PropStereoVerticalRad, totalVertDeg * Mathf.Deg2Rad);
            mat.SetFloat(PropDomeZoom, _screenSettings.DomeZoom <= 0.01f ? 1.0f : _screenSettings.DomeZoom);

            mat.SetFloat(PropBrightness, _imageSettings.Brightness);
            mat.SetFloat(PropContrast, _imageSettings.Contrast);
            mat.SetFloat(PropSaturation, _imageSettings.Saturation);
            mat.SetFloat(PropGamma, _imageSettings.Gamma);
            mat.SetFloat(PropSharpness, _imageSettings.Sharpness);
        }

        private static Shader LoadProjectionShader()
        {
            Shader s = Resources.Load<Shader>(ShaderResourcePath);
            if (s == null)
            {
                s = Shader.Find(ShaderFallbackName);
            }

            if (s == null)
            {
                Debug.LogError($"[VrPlayer] 无法加载投影着色器 '{ShaderResourcePath}'，回退至 Unlit/Texture。");
                s = Shader.Find("Unlit/Texture");
            }

            return s;
        }

        private bool TryGetHeadPose(out Vector3 pos, out Quaternion rot)
        {
            if (_inputService == null)
            {
                HvrServiceRegistry.TryResolve(out _inputService);
            }

            if (_inputService != null)
            {
                Quaternion q = _inputService.HeadWorldRotation;
                float qLenSq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
                if (qLenSq > 0.0001f)
                {
                    pos = _inputService.HeadWorldPosition;
                    rot = q;
                    return true;
                }
            }

            if (Camera.main != null)
            {
                pos = Camera.main.transform.position;
                rot = Camera.main.transform.rotation;
                return true;
            }

            pos = Vector3.zero;
            rot = Quaternion.identity;
            return false;
        }
    }
}
