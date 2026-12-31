using System.Text;
using HvrGlass.Core;
using HvrGlass.Input;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 华为 VR Glass 悬浮实时诊断与快捷控制面板（代码自构建，零预制体依赖）：
    /// - 实时监控 FPS / 90Hz 帧耗时预算 (11.1ms) / 渲染超采样倍率 / 当前 3DoF 或 6DoF 追踪状态；
    /// - 支持在头显内直接用射线点击【视角重居中】、【切换 1.0x/1.25x 清晰度】、【模拟切换 3DoF/6DoF】；
    /// - 按键盘【F12】或手柄【菜单键】可随时显隐。
    /// </summary>
    public sealed class HvrDiagnosticsHud : MonoBehaviour
    {
        [SerializeField]
        private bool _visibleOnStart = true;

        public bool IsHudVisible => _panelRoot != null && _panelRoot.activeInHierarchy;

        private GameObject _panelRoot;
        private Text _telemetryText;
        private HvrSweetSpotCanvasFollow _sweetSpotFollow;

        private HvrDisplayGovernor _displayGovernor;
        private HvrTrackingModeDetector _trackingDetector;
        private IHvrInputService _inputService;
        private HvrDeviceProfile _profile;

        private readonly StringBuilder _sb = new StringBuilder(512);
        private readonly float[] _frameTimeRing = new float[90];
        private int _frameTimeWriteIdx;
        private int _frameTimeCount;
        private float _smoothedDeltaTime = 0.0111f;
        private float _uiRefreshTimer;
        private Camera _cachedMainCamera;

        private void Start()
        {
            HvrServiceRegistry.TryResolve(out _displayGovernor);
            HvrServiceRegistry.TryResolve(out _trackingDetector);
            HvrServiceRegistry.TryResolve(out _inputService);
            HvrServiceRegistry.TryResolve(out _profile);

            BuildFloatingHudHierarchy();
            SetHudVisible(_visibleOnStart);
        }

        private void OnDestroy()
        {
            if (_panelRoot != null)
            {
                Destroy(_panelRoot);
                _panelRoot = null;
            }
        }

        private void Update()
        {
            if (_inputService == null || (_inputService is UnityEngine.Object uo && uo == null))
            {
                HvrServiceRegistry.TryResolve(out _inputService);
            }
            float rawDt = Time.unscaledDeltaTime;
            _smoothedDeltaTime += (rawDt - _smoothedDeltaTime) * 0.08f;
            _frameTimeRing[_frameTimeWriteIdx] = rawDt * 1000f;
            _frameTimeWriteIdx = (_frameTimeWriteIdx + 1) % _frameTimeRing.Length;
            if (_frameTimeCount < _frameTimeRing.Length) _frameTimeCount++;

            bool toggleRequested = false;
#if ENABLE_LEGACY_INPUT_MANAGER
            if (UnityEngine.Input.GetKeyDown(KeyCode.F12))
            {
                toggleRequested = true;
            }
#endif
            if (_inputService != null && _inputService.PrimaryPointer.MenuDown)
            {
                toggleRequested = true;
            }

            if (toggleRequested && _panelRoot != null)
            {
                SetHudVisible(!_panelRoot.activeSelf);
            }

            if (_panelRoot == null || !_panelRoot.activeSelf)
            {
                return;
            }

            _uiRefreshTimer += Time.unscaledDeltaTime;
            if (_uiRefreshTimer >= 0.15f)
            {
                _uiRefreshTimer = 0f;
                RefreshTelemetryContent();
            }
        }

        public void SetHudVisible(bool visible)
        {
            if (_panelRoot == null)
            {
                return;
            }

            _panelRoot.SetActive(visible);
            if (visible && _sweetSpotFollow != null)
            {
                _sweetSpotFollow.SnapToViewImmediate();
            }
        }

        private void RefreshTelemetryContent()
        {
            if (_telemetryText == null)
            {
                return;
            }

            float fps = 1f / Mathf.Max(0.0001f, _smoothedDeltaTime);
            float frameMs = _smoothedDeltaTime * 1000f;
            float maxMs = frameMs;
            float secondMaxMs = frameMs;
            for (int i = 0; i < _frameTimeCount; i++)
            {
                float v = _frameTimeRing[i];
                if (v > maxMs) { secondMaxMs = maxMs; maxMs = v; }
                else if (v > secondMaxMs) { secondMaxMs = v; }
            }
            float p99Ms = _frameTimeCount >= 10 ? secondMaxMs : maxMs;

            float targetHz = _displayGovernor != null ? _displayGovernor.ActiveRefreshRateHz : 90f;
            bool xrRunning = _displayGovernor != null && _displayGovernor.IsXrDisplayRunning;
            float scale = _displayGovernor != null
                ? _displayGovernor.ActiveRenderScale
                : (_profile != null ? _profile.EyeRenderResolutionScale : 1.80f);
            int eyePx = Mathf.RoundToInt(1600f * scale);
            int msaa = QualitySettings.antiAliasing;
            if (_cachedMainCamera == null) _cachedMainCamera = Camera.main;
            bool hdrOn = _cachedMainCamera != null && _cachedMainCamera.allowHDR;

            HvrTrackingMode mode = _trackingDetector != null
                ? _trackingDetector.CurrentMode
                : HvrTrackingMode.DesktopSimulator;

            HvrPointerState ptr = _inputService != null ? _inputService.PrimaryPointer : default;
            HvrPointerState sec = _inputService != null ? _inputService.SecondaryPointer : default;

            _sb.Clear();
            _sb.AppendLine("<b>HUAWEI VR Glass - Performance & Hardware HUD</b>");
            _sb.AppendFormat("帧率性能: <b>{0:F0} FPS</b> (均 {1:F1}ms / p99 {2:F1}ms / 目标 {3:F0}Hz) | 超采: <b>{4:F2}x ({5}px)</b> | MSAA:{6}x HDR:{7}\n",
                fps, frameMs, p99Ms, targetHz, scale, eyePx, msaa, hdrOn ? "开" : "关");
            _sb.AppendFormat("OpenXR 头显状态: {0} | 追踪模式: <color=#5CE1E6><b>{1}</b></color>\n",
                xrRunning ? "<color=#52FF8E>已连接激活</color>" : "<color=#FFD166>未连接 (桌面键鼠模拟中)</color>",
                FormatTrackingModeLabel(mode));
            _sb.AppendFormat("主射线: {0} ({1}) | 副手: {2} | 扳机: {3:F2} | 摇杆: ({4:F1}, {5:F1})\n",
                ptr.Role,
                ptr.IsSixDofPositional ? "6DoF空间定位" : "3DoF运动学/模拟",
                sec.IsConnected ? sec.Role.ToString() : "未激活",
                ptr.SelectValue,
                ptr.PrimaryAxis2D.x,
                ptr.PrimaryAxis2D.y);
            _sb.Append("<size=17><color=#A5B8D0>提示: 桌面下按住[鼠标右键]环视, [WASD/QE]移动, [左键]射线点击, [R]重置视角, [F1~F4]切模式, [F12/菜单键]开关此面板</color></size>");

            _telemetryText.text = _sb.ToString();
        }

        private static string FormatTrackingModeLabel(HvrTrackingMode mode)
        {
            switch (mode)
            {
                case HvrTrackingMode.SixDofControllers:
                    return "6DoF 双手柄空间套件";
                case HvrTrackingMode.ThreeDofController:
                    return "3DoF 标配手柄 (颈肘模型)";
                case HvrTrackingMode.ThreeDofGaze:
                    return "3DoF 头部视线准星";
                case HvrTrackingMode.DesktopSimulator:
                    return "PC 桌面键鼠模拟器";
                default:
                    return mode.ToString();
            }
        }

        private void BuildFloatingHudHierarchy()
        {
            Font font = HvrFontUtils.GetBuiltinDefaultFont();

            _panelRoot = new GameObject("HvrDiagnosticsCanvas");
            _panelRoot.transform.SetParent(transform, false);

            Canvas canvas = _panelRoot.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;

            CanvasScaler scaler = _panelRoot.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 2f;

            _panelRoot.AddComponent<GraphicRaycaster>();
            _panelRoot.AddComponent<HvrWorldCanvasPointerBridge>();
            _sweetSpotFollow = _panelRoot.AddComponent<HvrSweetSpotCanvasFollow>();

            RectTransform canvasRt = _panelRoot.GetComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(820f, 300f);
            // 1.8m 距离下 0.0014 缩放约为宽 1.15m，完美落入华为 VR Glass 中心 ±25° 光学甜区
            canvasRt.localScale = Vector3.one * 0.0014f;

            // 背景卡片
            GameObject bgGo = new GameObject("CardBackground");
            bgGo.transform.SetParent(_panelRoot.transform, false);
            RectTransform bgRt = bgGo.AddComponent<RectTransform>();
            bgRt.anchorMin = Vector2.zero;
            bgRt.anchorMax = Vector2.one;
            bgRt.offsetMin = Vector2.zero;
            bgRt.offsetMax = Vector2.zero;

            Image bgImg = bgGo.AddComponent<Image>();
            bgImg.color = new Color(0.06f, 0.09f, 0.14f, 0.88f);

            // 遥测文本区
            GameObject textGo = new GameObject("TelemetryText");
            textGo.transform.SetParent(bgGo.transform, false);
            RectTransform textRt = textGo.AddComponent<RectTransform>();
            textRt.anchorMin = new Vector2(0f, 0.30f);
            textRt.anchorMax = new Vector2(1f, 1f);
            textRt.offsetMin = new Vector2(26f, 8f);
            textRt.offsetMax = new Vector2(-26f, -18f);

            _telemetryText = textGo.AddComponent<Text>();
            _telemetryText.font = font;
            _telemetryText.fontSize = 22;
            _telemetryText.lineSpacing = 1.25f;
            _telemetryText.supportRichText = true;
            _telemetryText.alignment = TextAnchor.UpperLeft;
            _telemetryText.color = new Color(0.92f, 0.96f, 1.0f, 1f);

            // 底部快捷操作按钮栏
            CreateHudActionButton(bgGo.transform, font, "视角重居中 (R)", new Vector2(-270f, -102f), () =>
            {
                _displayGovernor?.Recenter();
            });

            CreateHudActionButton(bgGo.transform, font, "超采 1.0/1.4/1.8/2.0x", new Vector2(-90f, -102f), () =>
            {
                if (_displayGovernor != null)
                {
                    float cur = _displayGovernor.ActiveRenderScale;
                    float next = cur < 1.20f ? 1.40f : (cur < 1.60f ? 1.80f : (cur < 1.95f ? 2.00f : 1.00f));
                    _displayGovernor.SetRenderScale(next);
                }
            });

            CreateHudActionButton(bgGo.transform, font, "切换 3DoF / 6DoF / 自动", new Vector2(115f, -102f), () =>
            {
                if (_trackingDetector == null) return;
                switch (_trackingDetector.ActiveOverride)
                {
                    case HvrTrackingModeOverride.AutoDetect:
                        _trackingDetector.ActiveOverride = HvrTrackingModeOverride.ForceThreeDofController;
                        break;
                    case HvrTrackingModeOverride.ForceThreeDofController:
                        _trackingDetector.ActiveOverride = HvrTrackingModeOverride.ForceSixDofControllers;
                        break;
                    default:
                        _trackingDetector.ActiveOverride = HvrTrackingModeOverride.AutoDetect;
                        break;
                }
            });

            CreateHudActionButton(bgGo.transform, font, "隐藏面板 (F12)", new Vector2(295f, -102f), () =>
            {
                SetHudVisible(false);
            });
        }

        private static void CreateHudActionButton(
            Transform parent,
            Font font,
            string label,
            Vector2 anchoredPos,
            UnityEngine.Events.UnityAction onClick)
        {
            GameObject btnGo = new GameObject($"Btn_{label}");
            btnGo.transform.SetParent(parent, false);

            RectTransform rt = btnGo.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(168f, 48f);
            rt.anchoredPosition = anchoredPos;

            Image img = btnGo.AddComponent<Image>();
            img.raycastTarget = true;

            HvrSpatialButton spatialBtn = btnGo.AddComponent<HvrSpatialButton>();
            spatialBtn.OnClicked.AddListener(onClick);

            GameObject lblGo = new GameObject("Label");
            lblGo.transform.SetParent(btnGo.transform, false);
            RectTransform lblRt = lblGo.AddComponent<RectTransform>();
            lblRt.anchorMin = Vector2.zero;
            lblRt.anchorMax = Vector2.one;
            lblRt.offsetMin = new Vector2(6f, 2f);
            lblRt.offsetMax = new Vector2(-6f, -2f);

            Text txt = lblGo.AddComponent<Text>();
            txt.font = font;
            txt.text = label;
            txt.fontSize = 16;
            txt.alignment = TextAnchor.MiddleCenter;
            txt.color = Color.white;
            txt.raycastTarget = false;
        }
    }
}
