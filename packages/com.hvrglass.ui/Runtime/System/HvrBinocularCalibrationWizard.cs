using System;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using UnityEngine.XR;

namespace HvrGlass.UI
{
    /// <summary>
    /// HVR Spatial OS 4步「双目黄金标定向导」（vr-home 与 vr-player 100% 共享）：
    /// 采用临床验光与专业 VR 光学标定的 Nonius 游标十字分眼靶，彻底绕过大脑强行融像代偿，
    /// 60 秒内把 CV10 双眼调校至「零眼压合像、横竖笔直无泳动、左右等大清晰」的黄金状态：
    ///   第 1 步：单眼旋钮清焦 + 左右近视度数配平；
    ///   第 2 步：游标十字零眼压合像（青蓝左眼 vs 琥珀右眼 -> 水平光心 X + 垂直眼高差 Y）；
    ///   第 3 步：全视野方格反畸变 k1 + 真实比例 FOV（消除转头果冻/泳动感）；
    ///   第 4 步：双眼等大配平（[ vs ] 高度对齐）+ 立体瞳距 IPD + 一键保存全局生效。
    /// </summary>
    public sealed class HvrBinocularCalibrationWizard : MonoBehaviour
    {
        private static readonly int PropMode = Shader.PropertyToID("_Mode");
        private static readonly int PropAlpha = Shader.PropertyToID("_Alpha");
        private static readonly int PropStereoPreviewBoth = Shader.PropertyToID("_StereoPreviewBoth");

        private const int StepCount = 4;
        private const float ChartDistanceMeters = 2.32f;
        private const float ChartSizeMeters = 1.72f;
        private const float ControlDistanceMeters = 1.54f;

        private IHvrInputService _inputService;

        private GameObject _rigRoot;
        private GameObject _chartQuadGo;
        private Material _chartMat;
        private GameObject _depthSpheresRoot;

        private GameObject _panelCanvasGo;
        private HvrCanvasFader _panelFader;

        private Text _stepBadgeText;
        private Text _stepTitleText;
        private Text _stepGuideText;
        private Text _row1Label;
        private Text _row1Value;
        private Text _row2Label;
        private Text _row2Value;
        private HvrGlassTheme.GlassButtonRefs _row1MinusBtn;
        private HvrGlassTheme.GlassButtonRefs _row1PlusBtn;
        private HvrGlassTheme.GlassButtonRefs _row2MinusBtn;
        private HvrGlassTheme.GlassButtonRefs _row2PlusBtn;
        private HvrGlassTheme.GlassButtonRefs _btnExtraAction;
        private HvrGlassTheme.GlassButtonRefs _btnPrevStep;
        private HvrGlassTheme.GlassButtonRefs _btnNextStep;

        private int _stepIndex;
        private bool _isOpen;
        private HvrLiveOpticsSnapshot _live;

        public bool IsOpen => _isOpen;
        public int CurrentStepIndex => _stepIndex;

        public event Action OnClosed;
        public event Action OnOpticsChanged;

        public static HvrBinocularCalibrationWizard Create(Transform parent)
        {
            var go = new GameObject("HvrBinocularCalibrationWizard");
            go.transform.SetParent(parent, false);
            var wiz = go.AddComponent<HvrBinocularCalibrationWizard>();
            wiz.BuildRig();
            wiz.Close(immediate: true);
            return wiz;
        }

        public void Open(int startStep = 0)
        {
            _live = HvrPassthroughRuntimeBridge.ReadLiveOpticsSnapshot();
            _isOpen = true;
            if (_rigRoot != null) _rigRoot.SetActive(true);
            SnapRigInFrontOfHead();
            SetStep(Mathf.Clamp(startStep, 0, StepCount - 1));
            _panelFader?.SetVisible(true, immediate: false);
            UpdateChartStereoPreviewFlag();
        }

        public void Close(bool immediate = false)
        {
            bool wasOpen = _isOpen;
            _isOpen = false;
            _panelFader?.SetVisible(false, immediate: true);
            if (_rigRoot != null) _rigRoot.SetActive(false);
            if (wasOpen) OnClosed?.Invoke();
        }

        public void SetStep(int step)
        {
            _stepIndex = Mathf.Clamp(step, 0, StepCount - 1);
            if (_chartMat != null) _chartMat.SetFloat(PropMode, _stepIndex);
            if (_depthSpheresRoot != null) _depthSpheresRoot.SetActive(_stepIndex == 3);
            RefreshStepUi();
        }

        private void Update()
        {
            if (!_isOpen) return;
            UpdateChartStereoPreviewFlag();
        }

        private void OnDestroy()
        {
            if (_chartMat != null)
            {
                if (Application.isPlaying) Destroy(_chartMat);
                else DestroyImmediate(_chartMat);
                _chartMat = null;
            }
        }

        private void UpdateChartStereoPreviewFlag()
        {
            if (_chartMat != null)
            {
                _chartMat.SetFloat(PropStereoPreviewBoth, XRSettings.enabled ? 0f : 1f);
            }
        }

        private void SnapRigInFrontOfHead()
        {
            if (_rigRoot == null) return;
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);

            Vector3 headPos = _inputService != null
                ? _inputService.HeadWorldPosition
                : (Camera.main != null ? Camera.main.transform.position : new Vector3(0f, 1.25f, 0f));
            Quaternion headRot = _inputService != null
                ? _inputService.HeadWorldRotation
                : (Camera.main != null ? Camera.main.transform.rotation : Quaternion.identity);

            Vector3 fwd = headRot * Vector3.forward;
            if (!HvrPassthroughRuntimeBridge.IsReclinedMode)
            {
                Vector3 flat = new Vector3(fwd.x, 0f, fwd.z);
                if (flat.sqrMagnitude > 0.001f) fwd = flat.normalized;
                else fwd = Vector3.forward;
            }
            else if (fwd.sqrMagnitude < 0.001f)
            {
                fwd = Vector3.forward;
            }
            else
            {
                fwd.Normalize();
            }

            Vector3 up = HvrPassthroughRuntimeBridge.IsReclinedMode
                ? HvrSweetSpotCanvasFollow.ComputeGimbalFreeUpVector(fwd, headRot)
                : Vector3.up;

            _rigRoot.transform.position = headPos;
            _rigRoot.transform.rotation = Quaternion.LookRotation(fwd, up);
        }

        private void BuildRig()
        {
            _rigRoot = new GameObject("BinocularCalibrationRig");
            _rigRoot.transform.SetParent(transform, false);

            // 1. Optical Calibration Chart Quad at 2.32m straight ahead (large, clear, zero nausea)
            _chartQuadGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
            _chartQuadGo.name = "OpticalCalibrationChart";
            _chartQuadGo.transform.SetParent(_rigRoot.transform, false);
            _chartQuadGo.transform.localPosition = new Vector3(0f, 0.14f, ChartDistanceMeters);
            _chartQuadGo.transform.localRotation = Quaternion.identity;
            _chartQuadGo.transform.localScale = new Vector3(ChartSizeMeters, ChartSizeMeters, 1f);
            var col = _chartQuadGo.GetComponent<Collider>();
            if (col != null) Destroy(col);

            Shader sh = Resources.Load<Shader>("Shaders/HvrBinocularCalibrationChart");
            if (sh == null) sh = Shader.Find("HvrGlass/BinocularCalibrationChart");
            if (sh != null)
            {
                _chartMat = new Material(sh) { name = "HvrBinocularChart_Inst" };
                _chartMat.SetFloat(PropMode, 1f);
                _chartMat.SetFloat(PropAlpha, 0.97f);
            }
            else
            {
                _chartMat = HvrShaderUtils.CreateUnlitTransparentMaterial("HvrBinocularChartFallback", new Color(0.05f, 0.07f, 0.10f, 0.96f));
            }
            var mr = _chartQuadGo.GetComponent<MeshRenderer>();
            mr.sharedMaterial = _chartMat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;

            // 2. Step 4 Stereo 3D Depth Reference Spheres (near 1.48m + far 2.10m, zero colliders)
            _depthSpheresRoot = new GameObject("StereoDepthSpheres");
            _depthSpheresRoot.transform.SetParent(_rigRoot.transform, false);
            CreateDepthOrb(_depthSpheresRoot.transform, "NearDepthOrb", new Vector3(-0.36f, 0.16f, 1.56f), 0.055f, HvrGlassTheme.AccentPrimary);
            CreateDepthOrb(_depthSpheresRoot.transform, "MidDepthOrb", new Vector3(0.36f, 0.16f, 2.02f), 0.072f, HvrGlassTheme.StatusEmerald);
            _depthSpheresRoot.SetActive(false);

            // 3. Compact Frosted-Glass Wizard Control Panel docked comfortably below the chart center
            _panelCanvasGo = new GameObject("BinocularWizardPanelCanvas");
            _panelCanvasGo.transform.SetParent(_rigRoot.transform, false);
            _panelCanvasGo.transform.localPosition = new Vector3(0f, -0.44f, ControlDistanceMeters);
            _panelCanvasGo.transform.localRotation = Quaternion.Euler(-9f, 0f, 0f);

            var canvas = _panelCanvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 48;
            _panelCanvasGo.AddComponent<CanvasScaler>().dynamicPixelsPerUnit = 4.0f;
            _panelCanvasGo.AddComponent<GraphicRaycaster>();
            _panelCanvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = _panelCanvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(860f, 308f);
            rt.localScale = Vector3.one * 0.00120f;
            _panelFader = _panelCanvasGo.AddComponent<HvrCanvasFader>();
            _panelFader.EnsureInit(rt, disableWhenHidden: true);

            RectTransform card = HvrGlassTheme.CreateGlassPanel(rt, "WizardGlassCard", Vector2.zero, new Vector2(860f, 308f), 26f);

            // Header row (Y = +122)
            _stepBadgeText = HvrGlassTheme.CreateLabel(card, "StepBadge", "第 1 / 4 步", new Vector2(-344f, 122f), new Vector2(124f, 28f), 15, TextAnchor.MiddleLeft, HvrGlassTheme.AccentPrimary, FontStyle.Bold);
            _stepTitleText = HvrGlassTheme.CreateLabel(card, "StepTitle", "双目黄金标定向导", new Vector2(-28f, 122f), new Vector2(490f, 30f), 20, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            HvrGlassTheme.CreateButton(card, "BtnWizRecenter", "对齐视线", HvrIconKind.Recenter, new Vector2(286f, 122f), new Vector2(114f, 34f), 14, SnapRigInFrontOfHead, HvrButtonStyle.Borderless);
            HvrGlassTheme.CreateButton(card, "BtnWizClose", string.Empty, HvrIconKind.Close, new Vector2(394f, 122f), new Vector2(36f, 36f), 16, () => Close(), HvrButtonStyle.Borderless);

            // Clear instruction text (Y = +74)
            _stepGuideText = HvrGlassTheme.CreateLabel(card, "StepGuide", string.Empty, new Vector2(0f, 70f), new Vector2(800f, 52f), 15, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            HvrGlassTheme.CreateDivider(card, "WizDiv1", new Vector2(0f, 36f), new Vector2(806f, 1f));

            // Tuning Row 1 (Y = +4)
            _row1Label = HvrGlassTheme.CreateLabel(card, "Row1Lbl", "参数 1", new Vector2(-268f, 4f), new Vector2(266f, 34f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            _row1MinusBtn = HvrGlassTheme.CreateButton(card, "Row1Minus", "− 减小", HvrIconKind.None, new Vector2(-42f, 4f), new Vector2(142f, 38f), 15, () => HandleRowAction(0, -1), HvrButtonStyle.FilledPill);
            _row1Value = HvrGlassTheme.CreateLabel(card, "Row1Val", "0.000", new Vector2(118f, 4f), new Vector2(150f, 34f), 16, TextAnchor.MiddleCenter, HvrGlassTheme.AccentSoftText, FontStyle.Bold);
            _row1PlusBtn = HvrGlassTheme.CreateButton(card, "Row1Plus", "+ 增大", HvrIconKind.None, new Vector2(286f, 4f), new Vector2(142f, 38f), 15, () => HandleRowAction(0, +1), HvrButtonStyle.FilledPill);

            // Tuning Row 2 (Y = -48)
            _row2Label = HvrGlassTheme.CreateLabel(card, "Row2Lbl", "参数 2", new Vector2(-268f, -48f), new Vector2(266f, 34f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextPrimary, FontStyle.Bold);
            _row2MinusBtn = HvrGlassTheme.CreateButton(card, "Row2Minus", "− 减小", HvrIconKind.None, new Vector2(-42f, -48f), new Vector2(142f, 38f), 15, () => HandleRowAction(1, -1), HvrButtonStyle.FilledPill);
            _row2Value = HvrGlassTheme.CreateLabel(card, "Row2Val", "0.000", new Vector2(118f, -48f), new Vector2(150f, 34f), 16, TextAnchor.MiddleCenter, HvrGlassTheme.AccentSoftText, FontStyle.Bold);
            _row2PlusBtn = HvrGlassTheme.CreateButton(card, "Row2Plus", "+ 增大", HvrIconKind.None, new Vector2(286f, -48f), new Vector2(142f, 38f), 15, () => HandleRowAction(1, +1), HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateDivider(card, "WizDiv2", new Vector2(0f, -82f), new Vector2(806f, 1f));

            // Footer Navigation Row (Y = -118)
            HvrGlassTheme.CreateButton(card, "BtnWizReset", "恢复出厂推荐值", HvrIconKind.Undo, new Vector2(-318f, -118f), new Vector2(168f, 40f), 14, HandleResetDefaults, HvrButtonStyle.Borderless);
            _btnExtraAction = HvrGlassTheme.CreateButton(card, "BtnWizExtra", "归零本页", HvrIconKind.Reload, new Vector2(-132f, -118f), new Vector2(156f, 40f), 14, HandleExtraAction, HvrButtonStyle.FilledPill);
            _btnPrevStep = HvrGlassTheme.CreateButton(card, "BtnWizPrev", "上一步", HvrIconKind.Back, new Vector2(128f, -118f), new Vector2(124f, 40f), 15, () => SetStep(_stepIndex - 1), HvrButtonStyle.FilledPill);
            _btnNextStep = HvrGlassTheme.CreateButton(card, "BtnWizNext", "下一步 ›", HvrIconKind.ChevronRight, new Vector2(304f, -118f), new Vector2(174f, 42f), 16, HandleNextOrFinish, HvrButtonStyle.AccentPill);
        }

        private static void CreateDepthOrb(Transform parent, string name, Vector3 localPos, float diameter, Color color)
        {
            var orb = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            orb.name = name;
            orb.transform.SetParent(parent, false);
            orb.transform.localPosition = localPos;
            orb.transform.localScale = Vector3.one * diameter;
            var col = orb.GetComponent<Collider>();
            if (col != null) Destroy(col);
            var mr = orb.GetComponent<MeshRenderer>();
            Shader unlitSh = Shader.Find("Unlit/Color");
            mr.sharedMaterial = unlitSh != null
                ? new Material(unlitSh) { name = name + "Mat", color = color }
                : HvrShaderUtils.CreateUnlitTransparentMaterial(name + "Mat", color);
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        private void HandleRowAction(int row, int dir)
        {
            switch (_stepIndex)
            {
                case 0: // Step 1: Left & Right myopia degrees (step 25 deg)
                    if (row == 0) _live.LeftDiopterDeg = Mathf.Clamp(_live.LeftDiopterDeg + dir * 25f, 0f, 700f);
                    else _live.RightDiopterDeg = Mathf.Clamp(_live.RightDiopterDeg + dir * 25f, 0f, 700f);
                    HvrPassthroughRuntimeBridge.SetDiopterPrescription(_live.LeftDiopterDeg, _live.RightDiopterDeg, true, true);
                    break;

                case 1: // Step 2: Nonius Binocular Alignment (Horizontal lens_center_x + Vertical lens_center_y_diff)
                    if (row == 0)
                    {
                        _live.LensCenterX = Mathf.Clamp(Mathf.Round((_live.LensCenterX + dir * 0.005f) * 1000f) / 1000f, -0.12f, 0.12f);
                        HvrPassthroughRuntimeBridge.SetLensCenterOffset(_live.LensCenterX, null);
                    }
                    else
                    {
                        _live.LensCenterYDiff = Mathf.Clamp(Mathf.Round((_live.LensCenterYDiff + dir * 0.002f) * 1000f) / 1000f, -0.06f, 0.06f);
                        HvrPassthroughRuntimeBridge.SetLensCenterVerticalDiff(_live.LensCenterYDiff);
                    }
                    break;

                case 2: // Step 3: Distortion k1 + Real-Scale FOV
                    if (row == 0)
                    {
                        _live.DistortionK1 = Mathf.Clamp(Mathf.Round((_live.DistortionK1 + dir * 0.004f) * 1000f) / 1000f, 0.0f, 0.12f);
                        _live.DistortionEnabled = _live.DistortionK1 > 0.0005f;
                        HvrPassthroughRuntimeBridge.SetDistortion(_live.DistortionEnabled, _live.DistortionK1);
                    }
                    else
                    {
                        _live.FovDeg = Mathf.Clamp(Mathf.Round((_live.FovDeg + dir * 1.0f) * 2f) / 2f, 33.0f, 45.0f);
                        HvrPassthroughRuntimeBridge.SetFovDegrees(_live.FovDeg);
                    }
                    break;

                case 3: // Step 4: Aniseikonia L/R size trim + Stereo IPD
                    if (row == 0)
                    {
                        // Positive dir shrinks Left slightly / enlarges Right slightly so user balances [ vs ] effortlessly
                        float delta = dir * 0.005f;
                        _live.LeftEyeScaleTrim = Mathf.Clamp(Mathf.Round((_live.LeftEyeScaleTrim + delta) * 1000f) / 1000f, -0.05f, 0.05f);
                        _live.RightEyeScaleTrim = Mathf.Clamp(Mathf.Round((_live.RightEyeScaleTrim - delta) * 1000f) / 1000f, -0.05f, 0.05f);
                        HvrPassthroughRuntimeBridge.SetEyeScaleTrim(_live.LeftEyeScaleTrim, _live.RightEyeScaleTrim);
                    }
                    else
                    {
                        _live.IpdMm = Mathf.Clamp(Mathf.Round((_live.IpdMm + dir * 1.0f) * 2f) / 2f, 54.0f, 74.0f);
                        HvrPassthroughRuntimeBridge.SetIpdMillimeters(_live.IpdMm);
                    }
                    break;
            }

            OnOpticsChanged?.Invoke();
            RefreshStepUi();
        }

        private void HandleExtraAction()
        {
            switch (_stepIndex)
            {
                case 0:
                    _live.LeftDiopterDeg = 0f;
                    _live.RightDiopterDeg = 0f;
                    HvrPassthroughRuntimeBridge.SetDiopterPrescription(0f, 0f, true, true);
                    break;
                case 1:
                    _live.LensCenterX = 0f;
                    _live.LensCenterYDiff = 0f;
                    HvrPassthroughRuntimeBridge.SetLensCenterOffset(0f, null);
                    HvrPassthroughRuntimeBridge.SetLensCenterVerticalDiff(0f);
                    break;
                case 2:
                    // Toggle instant A/B compare between Distortion ON (k1=0.021) and Straight-Through Direct (k1=0)
                    bool nextDist = !_live.DistortionEnabled;
                    _live.DistortionEnabled = nextDist;
                    if (nextDist && _live.DistortionK1 < 0.002f) _live.DistortionK1 = 0.021f;
                    HvrPassthroughRuntimeBridge.SetDistortion(_live.DistortionEnabled, _live.DistortionK1);
                    break;
                case 3:
                    _live.LeftEyeScaleTrim = 0f;
                    _live.RightEyeScaleTrim = 0f;
                    HvrPassthroughRuntimeBridge.SetEyeScaleTrim(0f, 0f);
                    break;
            }
            OnOpticsChanged?.Invoke();
            RefreshStepUi();
        }

        private void HandleResetDefaults()
        {
            HvrPassthroughRuntimeBridge.ResetOpticsToCv10Defaults();
            _live = HvrPassthroughRuntimeBridge.ReadLiveOpticsSnapshot();
            OnOpticsChanged?.Invoke();
            RefreshStepUi();
        }

        private void HandleNextOrFinish()
        {
            if (_stepIndex < StepCount - 1)
            {
                SetStep(_stepIndex + 1);
            }
            else
            {
                Close();
            }
        }

        private void RefreshStepUi()
        {
            if (_stepBadgeText == null) return;
            _stepBadgeText.text = $"第 {_stepIndex + 1} / {StepCount} 步";
            if (_btnPrevStep != null && _btnPrevStep.Root != null)
            {
                _btnPrevStep.Root.SetActive(_stepIndex > 0);
            }
            _btnNextStep?.SetLabel(_stepIndex == StepCount - 1 ? "完成并保存 ✓" : "下一步 ›");

            switch (_stepIndex)
            {
                case 0:
                    _stepTitleText.text = "单眼物理旋钮清焦 + 近视度数配平";
                    _stepGuideText.text = "① 先闭右眼，旋转眼镜左前方近视旋钮直到中心放射条纹最锐利；② 再闭左眼调右旋钮；③ 若左右眼度数不同，在下方填入度数，系统将自动抵消左右放大率差。";
                    _row1Label.text = "左眼近视度数 (0~700°)";
                    _row1MinusBtn.SetLabel("− 25°");
                    _row1PlusBtn.SetLabel("+ 25°");
                    _row1Value.text = $"{_live.LeftDiopterDeg:F0}°";

                    _row2Label.text = "右眼近视度数 (0~700°)";
                    _row2MinusBtn.SetLabel("− 25°");
                    _row2PlusBtn.SetLabel("+ 25°");
                    _row2Value.text = $"{_live.RightDiopterDeg:F0}°";
                    _btnExtraAction.SetLabel("度数归零 (平光)");
                    break;

                case 1:
                    _stepTitleText.text = "游标十字「零眼压」双目合像（最核心）";
                    _stepGuideText.text = "自然注视上方白圈！左眼只看到<color=#38BDF8>青蓝上竖/左横线</color>，右眼只看到<color=#FB923C>琥珀下竖/右横线</color>。\n调节下方按钮，直到<color=#38BDF8>上</color><color=#FB923C>下</color>竖线对齐成一条直线，且<color=#38BDF8>左</color><color=#FB923C>右</color>横线完全齐平！";
                    _row1Label.text = "水平合像对齐 (软件瞳距)";
                    _row1MinusBtn.SetLabel("◀ 往外扩");
                    _row1PlusBtn.SetLabel("往里合 ▶");
                    _row1Value.text = $"{_live.LensCenterX:+0.000;-0.000;0.000}";

                    _row2Label.text = "双目垂直眼高对齐";
                    _row2MinusBtn.SetLabel("左升右降");
                    _row2PlusBtn.SetLabel("左降右升");
                    _row2Value.text = $"{_live.LensCenterYDiff:+0.000;-0.000;0.000}";
                    _btnExtraAction.SetLabel("光心归零");
                    break;

                case 2:
                    _stepTitleText.text = "消除畸变弯曲 (k1) + 转头真实比例 (FOV)";
                    _stepGuideText.text = "① 看四周青色方框边线：往里凹就点「+ 增加反畸变」，往外鼓就点「− 减弱」直到横竖笔直；\n② 左右缓慢转头：若网格像果冻般跟着缩放变形，微调「视野比例 FOV」直到像真实墙壁般稳固。";
                    _row1Label.text = "短焦反畸变强度 k1";
                    _row1MinusBtn.SetLabel("− 减弱畸变");
                    _row1PlusBtn.SetLabel("+ 增强反畸变");
                    _row1Value.text = _live.DistortionEnabled ? $"{_live.DistortionK1:F3}" : "直通(0)";

                    _row2Label.text = "光学视野比例 (单侧半角)";
                    _row2MinusBtn.SetLabel("− 缩窄清晰");
                    _row2PlusBtn.SetLabel("+ 放宽视野");
                    _row2Value.text = $"±{_live.FovDeg:F1}° ({_live.FovDeg * 2f:F0}°)";
                    _btnExtraAction.SetLabel(_live.DistortionEnabled ? "对比:关反畸变" : "对比:开反畸变");
                    break;

                default:
                    _stepTitleText.text = "双眼等大配平 + 立体瞳距 IPD";
                    _stepGuideText.text = "① 对比<color=#38BDF8>左眼青蓝 [ </color>与<color=#FB923C> 右眼琥珀 ] </color>上下高度是否完全一致，有大小眼就微调大小配平；\n② 观察两侧悬浮 3D 球体，调至自己实际瞳距 (IPD) 使立体空间大小最自然，然后点完成保存！";
                    _row1Label.text = "左右眼画面大小微调";
                    _row1MinusBtn.SetLabel("左大右小");
                    _row1PlusBtn.SetLabel("左小右大");
                    _row1Value.text = $"L{_live.LeftEyeScaleTrim * 100f:+0.0;-0.0;0.0}%";

                    _row2Label.text = "3D 空间立体瞳距 IPD";
                    _row2MinusBtn.SetLabel("− 1 mm");
                    _row2PlusBtn.SetLabel("+ 1 mm");
                    _row2Value.text = $"{_live.IpdMm:F1} mm";
                    _btnExtraAction.SetLabel("大小微调归零");
                    break;
            }
        }
    }
}
