using System;
using System.Runtime.InteropServices;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrHome.Desktop
{
    /// <summary>
    /// 90Hz 曲面 IMAX 电脑屏（暗色磨砂玻璃 + visionOS Window Bar + 原生右键支持）：
    /// - 极简顶胶囊（仅放控鼠开关、剪贴板进 3D 影院、回主页）+ visionOS Window Bar 抓手；
    /// - 中键短按统一显隐全部 OS 栏，中键长按重居中/吸天花板，激光控鼠开启时原生支持左右键与滚轮；
    /// - 实时采色驱动柔和影院环境光。
    /// </summary>
    public sealed class VrCurvedDesktopScreen : MonoBehaviour
    {
        private const int CurveSegments = 48;

        private AppController _controller;
        private IHvrInputService _inputService;
        private HvrPointerRaycaster _raycaster;

        private IntPtr _capHandle = IntPtr.Zero;
        private int _capSessionId;
        private IntPtr _renderEventFunc = IntPtr.Zero;
        private IntPtr _stagingBuffer = IntPtr.Zero;
        private uint _stagingCapacity;
        private RenderTexture _desktopZeroCopyRt;
        private Texture2D _desktopTexture;
        private Texture _activeDesktopTex;
        private bool _usingZeroCopy;
        private bool _zeroCopyDisabledForSession;
        private uint _texWidth;
        private uint _texHeight;
        private ulong _lastSeq;

        private GameObject _cinemaRoot;
        private GameObject _screenGo;
        private MeshFilter _screenMeshFilter;
        private MeshCollider _screenCollider;
        private Material _screenMaterial;

        private GameObject _topPillGo;
        private HvrCanvasFader _topPillFader;
        private HvrWindowGrabBar _windowGrabBar;
        private HvrGlassTheme.GlassButtonRefs _btnLaserMouse;

        private float _distanceMeters = 2.30f;
        private float _widthMeters = 3.10f;
        private float _curvatureDeg = 28f;
        private float _sharpness = 0.55f;
        private bool _lightsOut;
        private bool _laserMouseEnabled;
        private bool _isActive;
        private bool _hudVisible = true;
        private HvrSurfaceClickStabilizer _clickStabilizer;
        private bool _wasLaserLeftDown;
        private bool _wasLaserRightDown;
        private int _sizePresetIdx = 1;
        private Vector3 _anchorHeadPos = new Vector3(0f, 1.25f, 0f);
        private Vector3 _anchorForward = Vector3.forward;
        private Vector3 _anchorUp = Vector3.up;

        private static readonly float[] SizePresets = { 2.45f, 3.10f, 3.95f };

        public bool IsActive => _isActive;
        public bool IsLightsOut => _lightsOut;
        public float ScreenDistanceMeters => _distanceMeters;
        public float ScreenCurvatureDeg => _curvatureDeg;
        public bool IsZeroCopyActive => _usingZeroCopy && _capHandle != IntPtr.Zero && HvrDesktopCaptureNative.hvr_cap_is_zero_copy_active(_capHandle) != 0;

        public string CaptureDesktopFrameJpegBase64(int maxWidth = 1152)
        {
            if (_activeDesktopTex == null) return string.Empty;
            return HvrVisualFrameCapture.CaptureTextureToJpegBase64(_activeDesktopTex, maxWidth, flipVertical: true, jpegQuality: 80);
        }

        public void Initialize(AppController controller)
        {
            _controller = controller;
            HvrServiceRegistry.TryResolve(out _inputService);
            HvrServiceRegistry.TryResolve(out _raycaster);

            BuildScreenAndChromeHierarchy();
            SetCinemaActive(false);
        }

        private void OnDestroy()
        {
            StopCapture();
            if (_screenMeshFilter != null && _screenMeshFilter.sharedMesh != null)
            {
                Destroy(_screenMeshFilter.sharedMesh);
                _screenMeshFilter.sharedMesh = null;
            }
            ReleaseDesktopTextures();
            if (_screenMaterial != null) { Destroy(_screenMaterial); _screenMaterial = null; }
        }

        private void ReleaseDesktopTextures()
        {
            if (_desktopZeroCopyRt != null)
            {
                if (RenderTexture.active == _desktopZeroCopyRt) RenderTexture.active = null;
                _desktopZeroCopyRt.Release();
                Destroy(_desktopZeroCopyRt);
                _desktopZeroCopyRt = null;
            }
            if (_desktopTexture != null)
            {
                Destroy(_desktopTexture);
                _desktopTexture = null;
            }
            _activeDesktopTex = null;
            _usingZeroCopy = false;
            _texWidth = 0;
            _texHeight = 0;
        }

        public void SetCinemaActive(bool active)
        {
            _isActive = active;
            if (_cinemaRoot != null) _cinemaRoot.SetActive(active);

            if (active)
            {
                MinimizeMirrorWindowForCleanCapture(true);
                StartCaptureIfNeeded();
                RecenterScreenToGaze();
                bool hasControllers = _inputService != null &&
                    (_inputService.ActiveTrackingMode == HvrTrackingMode.SixDofControllers ||
                     _inputService.ActiveTrackingMode == HvrTrackingMode.ThreeDofController);
                SetLaserMouseEnabled(hasControllers);
                SetHudVisible(true, immediate: true);
            }
            else
            {
                StopCapture();
                MinimizeMirrorWindowForCleanCapture(false);
            }
        }

        public void SetHudVisible(bool visible, bool immediate = false)
        {
            _hudVisible = visible;
            _topPillFader?.SetVisible(visible, immediate);
            _windowGrabBar?.GetFader()?.SetVisible(visible, immediate);
            _controller?.SetSystemDockVisible(visible, immediate);
            if (!visible) _controller?.CloseControlCenter(immediate);
        }

        public void SetScreenDistance(float meters)
        {
            _distanceMeters = Mathf.Clamp(meters, 1.45f, 4.80f);
            ApplyPoseImmediate();
        }

        public void SetCurvature(float deg)
        {
            _curvatureDeg = Mathf.Clamp(deg, 0f, 55f);
            RebuildCurvedScreenMesh();
        }

        public void CycleSizePreset()
        {
            _sizePresetIdx = (_sizePresetIdx + 1) % SizePresets.Length;
            _widthMeters = SizePresets[_sizePresetIdx];
            RebuildCurvedScreenMesh();
        }

        public void SetLaserMouseEnabled(bool enabled)
        {
            if (!enabled)
            {
                ReleaseInjectedButtons();
            }
            _laserMouseEnabled = enabled;
            _btnLaserMouse?.SetSelected(enabled);
            _btnLaserMouse?.SetLabel(enabled ? "射线控鼠:开" : "射线控鼠:关");
        }

        public void ToggleLightsOut() => SetLightsOut(!_lightsOut);

        public void SetLightsOut(bool dimmed)
        {
            _lightsOut = dimmed;
            _controller?.SetHallLightsDimmed(dimmed);
            _windowGrabBar?.SetLightsOutActive(dimmed);
        }

        public void RecenterScreenToGaze()
        {
            if (_cinemaRoot == null) return;
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);

            _anchorHeadPos = _inputService != null ? _inputService.HeadWorldPosition : new Vector3(0f, 1.25f, 0f);
            Quaternion headRot = _inputService != null ? _inputService.HeadWorldRotation : Quaternion.identity;

            Vector3 rawFwd = headRot * Vector3.forward;
            if (rawFwd.sqrMagnitude < 0.001f) rawFwd = Vector3.forward;
            rawFwd.Normalize();

            // 长按中键重居中同时对齐「水平方向 + 上下高低」：平视 ±3.5° 内自动吸附至严格水平，抬头/低头/躺看直接定格在视线中心
            float pitchUpDeg = Mathf.Asin(Mathf.Clamp(rawFwd.y, -0.999f, 0.999f)) * Mathf.Rad2Deg;
            if (HvrPassthroughRuntimeBridge.IsReclinedMode || Mathf.Abs(pitchUpDeg) >= 3.5f)
            {
                _anchorForward = rawFwd;
                _anchorUp = HvrSweetSpotCanvasFollow.ComputeGimbalFreeUpVector(rawFwd, headRot);
            }
            else
            {
                Vector3 fwd = new Vector3(rawFwd.x, 0f, rawFwd.z);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
                _anchorForward = fwd.normalized;
                _anchorUp = Vector3.up;
            }
            ApplyPoseImmediate();
        }

        private void ApplyDragDirection(Vector3 desiredDir)
        {
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            _anchorHeadPos = _inputService != null ? _inputService.HeadWorldPosition : _anchorHeadPos;
            Quaternion headRot = _inputService != null ? _inputService.HeadWorldRotation : Quaternion.identity;
            _anchorForward = Vector3.Slerp(_anchorForward, desiredDir.normalized, 0.35f).normalized;
            _anchorUp = _anchorForward.y > 0.42f || HvrPassthroughRuntimeBridge.IsReclinedMode
                ? HvrSweetSpotCanvasFollow.ComputeGimbalFreeUpVector(_anchorForward, headRot)
                : Vector3.up;
            ApplyPoseImmediate();
        }

        private void ApplyPoseImmediate()
        {
            if (_cinemaRoot == null) return;
            Vector3 up = _anchorUp.sqrMagnitude > 0.001f ? _anchorUp : Vector3.up;
            _cinemaRoot.transform.position = _anchorHeadPos + _anchorForward * _distanceMeters + up * 0.05f;
            _cinemaRoot.transform.rotation = Quaternion.LookRotation(_anchorForward, up);
        }

        private static void MinimizeMirrorWindowForCleanCapture(bool sendToBack)
        {
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
            try
            {
                // Never SW_MINIMIZE an active Unity D3D11 OpenXR window (can stall blits or cause blank desktop frames);
                // instead drop it unobtrusively to HWND_BOTTOM behind desktop apps!
                IntPtr hwnd = HvrDesktopCaptureNative.FindWindowW("UnityWndClass", "VR空间桌面");
                if (hwnd == IntPtr.Zero) hwnd = HvrDesktopCaptureNative.FindWindowW(null, "VR空间桌面");
                if (hwnd != IntPtr.Zero && sendToBack)
                {
                    HvrDesktopCaptureNative.SetWindowPos(hwnd, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                }
            }
            catch { }
#endif
        }

        private void Update()
        {
            if (!_isActive) return;
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            if (_raycaster == null) HvrServiceRegistry.TryResolve(out _raycaster);

            if (_inputService != null && _inputService.PrimaryPointer.IsConnected)
            {
                HvrPointerState ptr = _inputService.PrimaryPointer;
                if (ptr.RecenterTriggered)
                {
                    HvrUiAudioFeedback.PlayRecenter();
                    _controller?.TriggerFullRecenter();
                    RecenterScreenToGaze();
                    return;
                }
                if (ptr.ToggleHudTriggered)
                {
                    HvrUiAudioFeedback.PlayClick();
                    SetHudVisible(!_hudVisible);
                    return;
                }
            }

            PollDesktopFrame();
            UpdateLaserToWindowsMouse();

            if (_activeDesktopTex != null && _controller != null)
            {
                _controller.FeedAmbientScreenGlow(_activeDesktopTex, _anchorForward);
            }
        }

        private void StartCaptureIfNeeded()
        {
            if (_capHandle != IntPtr.Zero) return;
            try
            {
                _capHandle = HvrDesktopCaptureNative.hvr_cap_create(-1);
                if (_capHandle != IntPtr.Zero)
                {
                    _capSessionId = HvrDesktopCaptureNative.hvr_cap_get_session_id(_capHandle);
                    _renderEventFunc = HvrDesktopCaptureNative.hvr_cap_get_render_event_func();
                }
                _lastSeq = 0;
                _zeroCopyDisabledForSession = false;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[VrCurvedDesktopScreen] 启动 hvr_desktop_capture.dll 失败：{ex.Message}");
            }
        }

        private void StopCapture()
        {
            ReleaseInjectedButtons();
            if (_capHandle != IntPtr.Zero)
            {
                try
                {
                    HvrDesktopCaptureNative.hvr_cap_set_unity_target_texture(_capHandle, IntPtr.Zero);
                    HvrDesktopCaptureNative.hvr_cap_destroy(_capHandle);
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("cap_destroy", $"[VrCurvedDesktopScreen] 释放桌面捕获句柄异常：{ex.Message}");
                }
                _capHandle = IntPtr.Zero;
                _capSessionId = 0;
            }
            if (_stagingBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_stagingBuffer);
                _stagingBuffer = IntPtr.Zero;
                _stagingCapacity = 0;
            }
            _lastSeq = 0;
        }

        private void ReleaseInjectedButtons()
        {
            _clickStabilizer.Reset();
            if (_wasLaserLeftDown)
            {
                _wasLaserLeftDown = false;
                try { HvrDesktopCaptureNative.hvr_cap_inject_mouse_button(0, 0); }
                catch (Exception ex) { HvrRuntimeConfigStore.LogWarningRateLimited("cap_mouse_up", $"[VrCurvedDesktopScreen] 释放左键注入异常：{ex.Message}"); }
            }
            if (_wasLaserRightDown)
            {
                _wasLaserRightDown = false;
                try { HvrDesktopCaptureNative.hvr_cap_inject_mouse_button(1, 0); }
                catch (Exception ex) { HvrRuntimeConfigStore.LogWarningRateLimited("cap_mouse_up", $"[VrCurvedDesktopScreen] 释放右键注入异常：{ex.Message}"); }
            }
        }

        private void PollDesktopFrame()
        {
            if (_capHandle == IntPtr.Zero) return;
            if (HvrDesktopCaptureNative.hvr_cap_get_info(_capHandle, out HvrDesktopFrameInfo info) == 0 ||
                info.width == 0 || info.height == 0) return;

            if (_usingZeroCopy && HvrDesktopCaptureNative.hvr_cap_is_zero_copy_active(_capHandle) == 0)
            {
                Debug.LogWarning("[VrCurvedDesktopScreen] D3D11 共享纹理零拷贝降级，自动切换至 CPU 兼容路径。");
                _zeroCopyDisabledForSession = true;
                HvrDesktopCaptureNative.hvr_cap_set_unity_target_texture(_capHandle, IntPtr.Zero);
                ReleaseDesktopTextures();
                _lastSeq = 0;
            }

            if (info.frame_sequence == _lastSeq && _lastSeq != 0 && _activeDesktopTex != null) return;

            if (_activeDesktopTex == null || _texWidth != info.width || _texHeight != info.height)
            {
                HvrDesktopCaptureNative.hvr_cap_set_unity_target_texture(_capHandle, IntPtr.Zero);
                ReleaseDesktopTextures();

                bool canZeroCopy =
                    !_zeroCopyDisabledForSession &&
                    SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Direct3D11 &&
                    SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.BGRA32) &&
                    _renderEventFunc != IntPtr.Zero &&
                    _capSessionId > 0;

                if (canZeroCopy)
                {
                    var desc = new RenderTextureDescriptor((int)info.width, (int)info.height, RenderTextureFormat.BGRA32, 0)
                    {
                        sRGB = true,
                        useMipMap = false,
                        autoGenerateMips = false,
                        msaaSamples = 1
                    };
                    _desktopZeroCopyRt = new RenderTexture(desc)
                    {
                        name = $"VrDesktopZeroCopyRT_{info.width}x{info.height}",
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    _desktopZeroCopyRt.Create();
                    HvrDesktopCaptureNative.hvr_cap_set_unity_target_texture(_capHandle, _desktopZeroCopyRt.GetNativeTexturePtr());
                    _activeDesktopTex = _desktopZeroCopyRt;
                    _usingZeroCopy = true;
                }
                else
                {
                    _desktopTexture = new Texture2D((int)info.width, (int)info.height, TextureFormat.BGRA32, false, false)
                    {
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    _activeDesktopTex = _desktopTexture;
                    _usingZeroCopy = false;
                }

                _texWidth = info.width;
                _texHeight = info.height;

                if (_screenMaterial != null) _screenMaterial.mainTexture = _activeDesktopTex;
                RebuildCurvedScreenMesh();
            }

            if (_usingZeroCopy)
            {
                // Pure VRAM-to-VRAM KeyedMutex CopyResource on Unity Render Thread (0 CPU memcpy, 0 PCIe readback!)
                _lastSeq = info.frame_sequence;
                GL.IssuePluginEvent(_renderEventFunc, _capSessionId);
                return;
            }

            uint neededBytes = info.width * info.height * 4u;
            if (_stagingCapacity < neededBytes || _stagingBuffer == IntPtr.Zero)
            {
                if (_stagingBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_stagingBuffer);
                _stagingBuffer = Marshal.AllocHGlobal((int)neededBytes);
                _stagingCapacity = neededBytes;
            }

            int res = HvrDesktopCaptureNative.hvr_cap_copy_latest_bgra(
                _capHandle, _stagingBuffer, _stagingCapacity, _lastSeq, out HvrDesktopFrameInfo copiedInfo);

            if (res == 1 && copiedInfo.width == _texWidth && copiedInfo.height == _texHeight)
            {
                uint expectedBytes = copiedInfo.width * copiedInfo.height * 4u;
                if (expectedBytes > 0 && expectedBytes <= _stagingCapacity)
                {
                    _lastSeq = copiedInfo.frame_sequence;
                    _desktopTexture.LoadRawTextureData(_stagingBuffer, (int)expectedBytes);
                    _desktopTexture.Apply(false, false);
                }
            }
        }

        private void UpdateLaserToWindowsMouse()
        {
            if (!_laserMouseEnabled || _capHandle == IntPtr.Zero || _inputService == null || _screenCollider == null) return;
            if (_raycaster != null && _raycaster.IsExternalUiHovered) return;

            HvrPointerState ptr = _inputService.PrimaryPointer;
            if (!ptr.IsConnected) return;

            if (_screenCollider.Raycast(ptr.WorldRay, out RaycastHit hit, 12f))
            {
                Vector2 uv = hit.textureCoord;
                float u = Mathf.Clamp01(uv.x);
                float v = Mathf.Clamp01(1.0f - uv.y);
                float surfW = _texWidth > 0 ? _texWidth : 1920f;
                float surfH = _texHeight > 0 ? _texHeight : 1080f;

                HvrSurfaceClickStabilizer.Actions act = _clickStabilizer.UpdateOnSurface(
                    u, v,
                    ptr.SelectDown, ptr.SelectHeld, ptr.SelectUp,
                    ptr.IsSpatialMouse,
                    surfW, surfH,
                    Time.unscaledTime);

                if (act.SendHoverMove)
                {
                    HvrDesktopCaptureNative.hvr_cap_inject_mouse_move(_capHandle, act.HoverU, act.HoverV);
                }
                if (act.SendLeftDown && !_wasLaserLeftDown)
                {
                    _wasLaserLeftDown = true;
                    HvrDesktopCaptureNative.hvr_cap_inject_mouse_button(0, 1);
                }
                if (act.SendDragMove)
                {
                    HvrDesktopCaptureNative.hvr_cap_inject_mouse_move(_capHandle, act.DragU, act.DragV);
                }
                if (act.SendLeftUp && _wasLaserLeftDown)
                {
                    _wasLaserLeftDown = false;
                    HvrDesktopCaptureNative.hvr_cap_inject_mouse_move(_capHandle, act.UpU, act.UpV);
                    HvrDesktopCaptureNative.hvr_cap_inject_mouse_button(0, 0);
                }

                // Native Right-Click injection to Windows desktop
                if (ptr.IsRightClickNative)
                {
                    if (ptr.SecondaryDown && !_wasLaserRightDown)
                    {
                        _wasLaserRightDown = true;
                        HvrDesktopCaptureNative.hvr_cap_inject_mouse_button(1, 1);
                    }
                    else if (ptr.SecondaryUp && _wasLaserRightDown)
                    {
                        _wasLaserRightDown = false;
                        HvrDesktopCaptureNative.hvr_cap_inject_mouse_button(1, 0);
                    }
                }

                float wheel = Mathf.Abs(ptr.ScrollDelta) > 0.01f ? ptr.ScrollDelta * 120f : ptr.PrimaryAxis2D.y * 28f;
                if (Mathf.Abs(wheel) > 1f)
                {
                    HvrDesktopCaptureNative.hvr_cap_inject_mouse_wheel(Mathf.RoundToInt(wheel));
                }
            }
            else
            {
                ReleaseInjectedButtons();
            }
        }

        private void BuildScreenAndChromeHierarchy()
        {
            _cinemaRoot = new GameObject("VrCurvedDesktopCinemaRoot");
            _cinemaRoot.transform.SetParent(transform, false);

            _screenGo = new GameObject("CurvedMonitorMesh");
            _screenGo.transform.SetParent(_cinemaRoot.transform, false);
            _screenGo.transform.localPosition = new Vector3(0f, 0.10f, 0f);

            _screenMeshFilter = _screenGo.AddComponent<MeshFilter>();
            var mr = _screenGo.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;

            Shader casShader = Shader.Find("HvrGlass/DesktopScreenCas");
            if (casShader == null) casShader = Shader.Find("Unlit/Texture");
            _screenMaterial = new Material(casShader) { name = "HvrDesktopScreenCasMat" };
            if (_screenMaterial.HasProperty("_Sharpness")) _screenMaterial.SetFloat("_Sharpness", _sharpness);
            if (_screenMaterial.HasProperty("_Brightness")) _screenMaterial.SetFloat("_Brightness", 1.0f);
            if (_screenMaterial.HasProperty("_Contrast")) _screenMaterial.SetFloat("_Contrast", 1.02f);
            if (_screenMaterial.HasProperty("_FlipY")) _screenMaterial.SetFloat("_FlipY", 1.0f);
            mr.sharedMaterial = _screenMaterial;

            _screenCollider = _screenGo.AddComponent<MeshCollider>();
            RebuildCurvedScreenMesh();

            // Slim Top Pill for Desktop Mirror
            _topPillGo = new GameObject("DesktopMirrorTopPillCanvas");
            _topPillGo.transform.SetParent(_cinemaRoot.transform, false);
            _topPillGo.transform.localPosition = new Vector3(0f, 0.96f, -0.14f);
            _topPillGo.transform.localRotation = Quaternion.Euler(5f, 0f, 0f);

            var canvas = _topPillGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 28;
            _topPillGo.AddComponent<CanvasScaler>().dynamicPixelsPerUnit = 4.0f;
            _topPillGo.AddComponent<GraphicRaycaster>();
            _topPillGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = _topPillGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(632f, 56f);
            rt.localScale = Vector3.one * 0.00128f;
            _topPillFader = _topPillGo.AddComponent<HvrCanvasFader>();
            _topPillFader.EnsureInit(rt, disableWhenHidden: true);

            RectTransform pill = HvrGlassTheme.CreateGlassPanel(rt, "DeskTopGlassPill", Vector2.zero, new Vector2(632f, 56f), 28f);
            HvrGlassTheme.CreateLabel(pill, "DeskLabel", "电脑曲面屏 · 90Hz", new Vector2(-222f, 0f), new Vector2(158f, 32f), 16, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);
            _btnLaserMouse = HvrGlassTheme.CreateButton(pill, "BtnLaserMouse", "射线控鼠:关", HvrIconKind.None, new Vector2(-68f, 0f), new Vector2(124f, 40f), 15, () => SetLaserMouseEnabled(!_laserMouseEnabled), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(pill, "BtnClip3D", "剪贴板进 3D", HvrIconKind.Play, new Vector2(72f, 0f), new Vector2(138f, 40f), 15, () => _controller?.LaunchPlayerFromClipboardUrl(), HvrButtonStyle.AccentPill);
            HvrGlassTheme.CreateButton(pill, "BtnDeskSettings", "设置", HvrIconKind.Sliders, new Vector2(194f, 0f), new Vector2(88f, 40f), 15, () => _controller?.ToggleControlCenter(), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(pill, "BtnDeskHome", string.Empty, HvrIconKind.Home, new Vector2(276f, 0f), new Vector2(40f, 40f), 15, () => _controller?.ShowMainDesktop(), HvrButtonStyle.Borderless);

            // visionOS Window Grab Bar below screen
            _windowGrabBar = HvrWindowGrabBar.Create(_cinemaRoot.transform, new Vector3(0f, -0.82f, -0.16f), new Vector3(-8f, 0f, 0f));
            _windowGrabBar.OnWindowDraggedDirection += ApplyDragDirection;
            _windowGrabBar.OnWindowDistanceScrolled += d => SetScreenDistance(_distanceMeters + d);
            _windowGrabBar.OnRecenterClicked += () => { HvrUiAudioFeedback.PlayRecenter(); _controller?.TriggerFullRecenter(); RecenterScreenToGaze(); };
            _windowGrabBar.OnLightsToggleClicked += ToggleLightsOut;
        }

        private void RebuildCurvedScreenMesh()
        {
            if (_screenMeshFilter == null) return;

            float aspect = (_texWidth > 0 && _texHeight > 0) ? ((float)_texWidth / _texHeight) : (16f / 9f);
            float height = _widthMeters / Mathf.Max(0.5f, aspect);
            float halfH = height * 0.5f;

            var verts = new Vector3[(CurveSegments + 1) * 2];
            var uvs = new Vector2[(CurveSegments + 1) * 2];
            var tris = new int[CurveSegments * 6];

            bool curved = _curvatureDeg >= 2f;
            float arcRad = _curvatureDeg * Mathf.Deg2Rad;
            float radius = curved ? (_widthMeters / arcRad) : 0f;

            for (int i = 0; i <= CurveSegments; i++)
            {
                float t = i / (float)CurveSegments;
                float x, z;
                if (curved)
                {
                    float theta = (t - 0.5f) * arcRad;
                    x = Mathf.Sin(theta) * radius;
                    z = -(radius - Mathf.Cos(theta) * radius);
                }
                else
                {
                    x = (t - 0.5f) * _widthMeters;
                    z = 0f;
                }

                verts[i * 2] = new Vector3(x, -halfH, z);
                verts[i * 2 + 1] = new Vector3(x, halfH, z);
                uvs[i * 2] = new Vector2(t, 0f);
                uvs[i * 2 + 1] = new Vector2(t, 1f);

                if (i < CurveSegments)
                {
                    int b = i * 2;
                    int ti = i * 6;
                    tris[ti] = b;
                    tris[ti + 1] = b + 1;
                    tris[ti + 2] = b + 2;
                    tris[ti + 3] = b + 2;
                    tris[ti + 4] = b + 1;
                    tris[ti + 5] = b + 3;
                }
            }

            var mesh = new Mesh { name = "VrCurvedDesktopMesh" };
            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            if (_screenMeshFilter.sharedMesh != null)
            {
                if (Application.isPlaying) Destroy(_screenMeshFilter.sharedMesh);
                else DestroyImmediate(_screenMeshFilter.sharedMesh);
            }
            _screenMeshFilter.sharedMesh = mesh;

            if (_screenCollider != null)
            {
                _screenCollider.sharedMesh = null;
                _screenCollider.sharedMesh = mesh;
            }
        }
    }
}
