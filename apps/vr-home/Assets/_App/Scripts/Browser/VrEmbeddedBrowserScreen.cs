using System;
using System.Runtime.InteropServices;
using HvrApps.VrHome.Driver;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrHome.Browser
{
    /// <summary>
    /// 【新一代原生内置 VR 巨幕影院浏览器】（暗色磨砂玻璃 + visionOS Window Bar + 磨砂软键盘）：
    /// - 彻底告别上下两根大粗栏的“三明治”布局：顶部仅留一根极简浏览胶囊（◀ ▶ ↻ | B站 YT VR180 | 标题 | ▶ 3D影院），
    ///   底部为 visionOS 风格 Window Bar 抓手（按住直接拖移巨幕位置、滚轮推拉远近）+ 全局共享系统 Dock；
    /// - 中键短按统一显隐全部 OS 栏，中键长按统一重居中/吸天花板，**原生鼠标右键 100% 释放给网页使用**；
    /// - 点击网页输入框时自动浮出「语音直填 + 磨砂虚拟软键盘」，躺看无实体键盘也能流畅搜片；
    /// - 实时低频采样巨幕主色驱动「影院环境光（Ambient Screen Glow）」。
    /// </summary>
    public sealed class VrEmbeddedBrowserScreen : MonoBehaviour
    {
        private const int CurveSegments = 48;
        // 2560x1440 (2.5K QHD) crisp WebView2 capture: fits strictly inside CV10 3200x1600 monitor
        // (invisible on PC desktop) while delivering dramatically sharper Bilibili/YouTube text & video!
        private const uint BrowserWidth = 2560;
        private const uint BrowserHeight = 1440;

        private AppController _controller;
        private HvrNativeDriverBridge _driverBridge;
        private IHvrInputService _inputService;
        private HvrPointerRaycaster _raycaster;

        private IntPtr _browserHandle = IntPtr.Zero;
        private int _browserSessionId;
        private IntPtr _renderEventFunc = IntPtr.Zero;
        private IntPtr _stagingBuffer = IntPtr.Zero;
        private uint _stagingCapacity;
        private RenderTexture _browserZeroCopyRt;
        private Texture2D _browserTexture;
        private Texture _activeScreenTex;
        private bool _usingZeroCopy;
        private bool _zeroCopyDisabledForSession;
        private uint _texWidth;
        private uint _texHeight;
        private ulong _lastSeq;

        private GameObject _root;
        private GameObject _screenGo;
        private MeshFilter _screenMeshFilter;
        private MeshCollider _screenCollider;
        private Material _screenMaterial;

        // Slim Top Nav Capsule + visionOS Window Bar + Virtual Keyboard
        private GameObject _topBarCanvasGo;
        private HvrCanvasFader _topBarFader;
        private HvrWindowGrabBar _windowGrabBar;
        private HvrSpatialVirtualKeyboard _virtualKeyboard;

        private Text _pageTitleText;
        private HvrGlassTheme.GlassButtonRefs _btnTabBili;
        private HvrGlassTheme.GlassButtonRefs _btnTabYt;
        private HvrGlassTheme.GlassButtonRefs _btnTabYtVr;

        // Comfortable 2.65m x 2.75m (~54° FOV)
        private float _distanceMeters = 2.65f;
        private float _widthMeters = 2.75f;
        private float _curvatureDeg = 22f;
        private int _sizePresetIdx = 1;
        private int _zoomPresetIdx = 4; // 175% on 2560x1440 -> crisp 1462x823 logical viewport
        private static readonly float[] SizePresets = { 2.20f, 2.75f, 3.45f };
        private static readonly double[] ZoomPresets = { 1.0, 1.25, 1.40, 1.55, 1.75, 2.0 };

        private Vector3 _anchorHeadPos = new Vector3(0f, 1.25f, 0f);
        private Vector3 _anchorForward = Vector3.forward;
        private Vector3 _anchorUp = Vector3.up;

        private bool _isActive;
        private bool _hudVisible = true;
        private bool _lightsOut;
        private bool _isMuted;
        private HvrSurfaceClickStabilizer _clickStabilizer;
        private bool _wasRightDownOnScreen;
        private bool _wasInputFocused;
        private bool _isSixDofGrabbingScreen;
        private Vector3 _sixDofGrabPrevDir;
        private float _metaPollTimer;
        private string _currentUrl = "https://www.bilibili.com";
        private string _currentTitle = "Bilibili";
        private int _currentWebZoomPct = 175;

        public bool IsActive => _isActive;
        public bool IsNativeBrowserAlive => _browserHandle != IntPtr.Zero;
        public bool IsMuted => _isMuted;
        public bool IsHudVisible => _hudVisible;
        public bool IsComfortDrawerVisible => _controller != null && _controller.IsControlCenterOpen;
        public bool IsVirtualKeyboardOpen => _virtualKeyboard != null && _virtualKeyboard.IsKeyboardOpen;
        public float ScreenDistanceMeters => _distanceMeters;
        public float ScreenWidthMeters => _widthMeters;
        public float ScreenCurvatureDeg => _curvatureDeg;
        public int CurrentWebZoomPercent => _currentWebZoomPct;
        public string CurrentUrl => _currentUrl;
        public string CurrentTitle => _currentTitle;
        public bool IsLightsOut => _lightsOut;
        public bool IsZeroCopyActive => _usingZeroCopy && _browserHandle != IntPtr.Zero && HvrVrBrowserNative.hvr_browser_is_zero_copy_active(_browserHandle) != 0;

        public void Initialize(AppController controller, HvrNativeDriverBridge driverBridge)
        {
            _controller = controller;
            _driverBridge = driverBridge;
            HvrServiceRegistry.TryResolve(out _inputService);
            HvrServiceRegistry.TryResolve(out _raycaster);

            BuildHierarchy();
            SetBrowserActive(false);
        }

        private void OnDestroy()
        {
            HvrUnifiedInputManager.SuppressKeyboardSelect = false;
            ShutdownNativeBrowser();
            ReleaseBrowserTextures();
            if (_screenMaterial != null) { Destroy(_screenMaterial); _screenMaterial = null; }
        }

        private void ReleaseBrowserTextures()
        {
            if (_browserZeroCopyRt != null)
            {
                if (RenderTexture.active == _browserZeroCopyRt) RenderTexture.active = null;
                _browserZeroCopyRt.Release();
                Destroy(_browserZeroCopyRt);
                _browserZeroCopyRt = null;
            }
            if (_browserTexture != null)
            {
                Destroy(_browserTexture);
                _browserTexture = null;
            }
            _activeScreenTex = null;
            _usingZeroCopy = false;
            _texWidth = 0;
            _texHeight = 0;
        }

        public void SetBrowserActive(bool active, string navigateUrl = null)
        {
            _isActive = active;
            if (_root != null) _root.SetActive(active);

            if (active)
            {
                EnsureNativeBrowserStarted(string.IsNullOrEmpty(navigateUrl) ? _currentUrl : navigateUrl);
                if (_browserHandle != IntPtr.Zero)
                {
                    HvrVrBrowserNative.hvr_browser_set_capture_paused(_browserHandle, 0);
                    if (!string.IsNullOrEmpty(navigateUrl))
                    {
                        NavigateTo(navigateUrl);
                    }
                }
                RecenterScreenToGaze();
                SetHudVisible(true, immediate: true);
                _virtualKeyboard?.HideAll(immediate: true);
            }
            else
            {
                if (_browserHandle != IntPtr.Zero)
                {
                    HvrVrBrowserNative.hvr_browser_set_capture_paused(_browserHandle, 1);
                }
                _clickStabilizer.Reset();
                _wasRightDownOnScreen = false;
                HvrUnifiedInputManager.SuppressKeyboardSelect = false;
                _virtualKeyboard?.HideAll(immediate: true);
            }
        }

        /// <summary>
        /// 同进程切入 3D 影院时的浏览器后台保活：静音并暂停网页视频与纹理采集，但不销毁 WebView2 实例，保留当前页面与滚动位置。
        /// </summary>
        public void SuspendForBackgroundCinema(out bool wasMuted)
        {
            wasMuted = _isMuted;
            _isActive = false;
            if (_root != null) _root.SetActive(false);

            if (_browserHandle != IntPtr.Zero)
            {
                HvrVrBrowserNative.hvr_browser_set_capture_paused(_browserHandle, 1);
                HvrVrBrowserNative.hvr_browser_set_muted(_browserHandle, 1);
                HvrVrBrowserNative.hvr_browser_eval_js(
                    _browserHandle,
                    "document.querySelectorAll('video').forEach(function(v){try{v.pause();}catch(e){}});");
            }
            _isMuted = true;
            HvrUnifiedInputManager.SuppressKeyboardSelect = false;
            _virtualKeyboard?.HideAll(immediate: true);
        }

        /// <summary>
        /// 从同进程 3D 影院返回浏览器：秒回保活中的原页面与滚动位置，恢复此前静音状态。
        /// </summary>
        public void ResumeFromBackgroundCinema(bool restoreMuted, string optionalNavigateUrl = null)
        {
            _isActive = true;
            if (_root != null) _root.SetActive(true);
            _isMuted = restoreMuted;

            if (_browserHandle != IntPtr.Zero)
            {
                HvrVrBrowserNative.hvr_browser_set_capture_paused(_browserHandle, 0);
                HvrVrBrowserNative.hvr_browser_set_muted(_browserHandle, restoreMuted ? 1 : 0);
                if (!string.IsNullOrWhiteSpace(optionalNavigateUrl))
                {
                    NavigateTo(optionalNavigateUrl);
                }
            }
            else
            {
                EnsureNativeBrowserStarted(string.IsNullOrWhiteSpace(optionalNavigateUrl) ? _currentUrl : optionalNavigateUrl);
                if (_browserHandle != IntPtr.Zero)
                {
                    HvrVrBrowserNative.hvr_browser_set_muted(_browserHandle, restoreMuted ? 1 : 0);
                }
            }

            RecenterScreenToGaze();
            SetHudVisible(true, immediate: true);
            _virtualKeyboard?.HideAll(immediate: true);
        }

        public void RefreshComfortSlidersLive()
        {
            _controller?.RefreshControlCenterUi();
        }

        public int SetWebZoomPercent(int targetPct)
        {
            int clamped = Mathf.Clamp(targetPct, 85, 220);
            _currentWebZoomPct = clamped;
            if (_browserHandle != IntPtr.Zero)
            {
                HvrVrBrowserNative.hvr_browser_set_zoom(_browserHandle, clamped / 100.0);
            }
            for (int i = 0; i < ZoomPresets.Length; i++)
            {
                if (Mathf.Abs((float)(ZoomPresets[i] * 100.0) - clamped) <= 10f)
                {
                    _zoomPresetIdx = i;
                    break;
                }
            }
            return clamped;
        }

        public int StepWebZoom(int stepDir)
        {
            _zoomPresetIdx = Mathf.Clamp(_zoomPresetIdx + (stepDir >= 0 ? 1 : -1), 0, ZoomPresets.Length - 1);
            return SetWebZoomPercent(Mathf.RoundToInt((float)(ZoomPresets[_zoomPresetIdx] * 100.0)));
        }

        public string SetSizePresetByName(string presetName)
        {
            string lower = (presetName ?? string.Empty).Trim().ToLowerInvariant();
            if (lower == "standard" || lower == "small") _sizePresetIdx = 0;
            else if (lower == "imax" || lower == "max") _sizePresetIdx = 2;
            else _sizePresetIdx = 1;

            _widthMeters = SizePresets[_sizePresetIdx];
            RebuildCurvedScreenMesh();
            string[] names = { "标准", "巨幕", "IMAX" };
            return names[_sizePresetIdx];
        }

        public void TriggerCycleSizePreset()
        {
            _sizePresetIdx = (_sizePresetIdx + 1) % SizePresets.Length;
            _widthMeters = SizePresets[_sizePresetIdx];
            RebuildCurvedScreenMesh();
        }

        public void SetCurveDegreesExplicit(float deg)
        {
            _curvatureDeg = Mathf.Clamp(deg, 0f, 55f);
            RebuildCurvedScreenMesh();
        }

        public void NavigateTo(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            _currentUrl = url;
            EnsureNativeBrowserStarted(url);
            if (_browserHandle != IntPtr.Zero)
            {
                HvrVrBrowserNative.hvr_browser_navigate(_browserHandle, url);
            }
            HighlightActiveSiteTab(url);
        }

        public void SearchOnBilibili(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return;
            NavigateTo("https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString(query.Trim()));
        }

        public void SearchOnYouTube(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return;
            NavigateTo("https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query.Trim()));
        }

        public void SearchOnCurrentSite(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return;
            string lower = (_currentUrl ?? string.Empty).ToLowerInvariant();
            if (lower.Contains("youtube.com") || lower.Contains("youtu.be")) SearchOnYouTube(query);
            else SearchOnBilibili(query);
        }

        public void ToggleWebFullscreen()
        {
            if (_browserHandle != IntPtr.Zero)
            {
                HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, "if(window.__hvrToggleCinemaPlayer) window.__hvrToggleCinemaPlayer();");
            }
        }

        public void ToggleWebVideoPlayPause(int forceMode = 0)
        {
            if (_browserHandle == IntPtr.Zero) return;
            string js = forceMode > 0
                ? "(function(){var v=document.querySelector('video');if(v)v.play();})();"
                : (forceMode < 0
                    ? "(function(){var v=document.querySelector('video');if(v)v.pause();})();"
                    : "(function(){var v=document.querySelector('video');if(v){if(v.paused)v.play();else v.pause();}})();");
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        public void SeekWebVideoRelative(float deltaSeconds)
        {
            if (_browserHandle == IntPtr.Zero) return;
            string dStr = deltaSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            HvrVrBrowserNative.hvr_browser_eval_js(
                _browserHandle,
                $"(function(){{var v=document.querySelector('video');if(v)v.currentTime=Math.max(0,v.currentTime+({dStr}));}})();");
        }

        public void ScrollWebPage(int wheelDelta)
        {
            if (_browserHandle == IntPtr.Zero || wheelDelta == 0) return;
            HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseWheel, 0.5f, 0.5f, wheelDelta, 0);
        }

        public void ScrollWebPageToTop()
        {
            if (_browserHandle == IntPtr.Zero) return;
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, "window.scrollTo({top:0,behavior:'smooth'});");
        }

        /// <summary>
        /// 深度语音控网页：精准点开当前 B站 / YouTube 搜索结果或推荐流中的第 N 个可见视频卡片（1-based），并原地打开不弹新窗口。
        /// </summary>
        public void ClickVideoCardByIndex(int oneBasedIndex)
        {
            if (_browserHandle == IntPtr.Zero) return;
            int idx = Mathf.Clamp(oneBasedIndex, 1, 20) - 1;
            string js =
                $"(function(targetIdx){{try{{" +
                $"var sels=['.bili-video-card a[href*=\"/video/\"]','.video-list-item a[href*=\"/video/\"]','.feed-card a[href*=\"/video/\"]'," +
                $"'.bili-video-card__info--tit a','a[href*=\"/bangumi/play/\"]','ytd-video-renderer a#video-title','ytd-rich-item-renderer a#video-title-link'," +
                $"'ytd-compact-video-renderer a#thumbnail','a[href*=\"/watch?v=\"]','a[href*=\"/video/BV\"]'];" +
                $"var seen=new Set(),cards=[];" +
                $"for(var s=0;s<sels.length;s++){{var list=document.querySelectorAll(sels[s]);" +
                $"for(var i=0;i<list.length;i++){{var a=list[i];var href=(a.href||'').split('#')[0];" +
                $"if(!href||seen.has(href))continue;var r=a.getBoundingClientRect();" +
                $"if(r.width<24||r.height<12)continue;seen.add(href);cards.push(a);}}" +
                $"if(cards.length>targetIdx)break;}}" +
                $"if(cards.length>targetIdx){{var el=cards[targetIdx];el.removeAttribute('target');" +
                $"el.scrollIntoView({{behavior:'smooth',block:'center'}});setTimeout(function(){{el.click();}},120);}}" +
                $"}}catch(e){{}}}})({idx});";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        /// <summary>
        /// 深度语音控网页：切换 B站弹幕开关（或 YouTube CC 字幕开关）。
        /// </summary>
        public void SetWebDanmakuEnabled(bool enabled)
        {
            if (_browserHandle == IntPtr.Zero) return;
            string flag = enabled ? "true" : "false";
            string js =
                $"(function(want){{try{{" +
                $"var cb=document.querySelector('.bui-danmaku-switch-input,.bpx-player-dm-switch input[type=checkbox],input.bui-switch-input');" +
                $"if(cb){{if(!!cb.checked!==want)cb.click();return;}}" +
                $"var dmBtn=document.querySelector('.bpx-player-dm-switch,.bilibili-player-video-danmaku-switch');" +
                $"if(dmBtn){{dmBtn.click();return;}}" +
                $"var ytCc=document.querySelector('.ytp-subtitles-button');" +
                $"if(ytCc){{var pressed=ytCc.getAttribute('aria-pressed')==='true';if(pressed!==want)ytCc.click();}}" +
                $"}}catch(e){{}}}})({flag});";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        /// <summary>
        /// 深度语音控网页：自动切换当前网页播放器至最高可用清晰度（支持 B站 / YouTube）。
        /// </summary>
        public void SetWebHighestQuality()
        {
            if (_browserHandle == IntPtr.Zero) return;
            const string js =
                "(function(){try{" +
                "var items=document.querySelectorAll('.bpx-player-ctrl-quality-menu-item,.squirtle-select-item');" +
                "if(items&&items.length>0){for(var i=0;i<items.length;i++){var it=items[i];" +
                "var txt=(it.textContent||'');if(txt.indexOf('大会员')>=0||txt.indexOf('VIP')>=0||it.querySelector('.bpx-player-ctrl-quality-badge-big'))continue;" +
                "it.click();return;}items[0].click();return;}" +
                "var ytSet=document.querySelector('.ytp-settings-button');if(ytSet){ytSet.click();}" +
                "}catch(e){}})();";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        public void SkipWebIntroSeconds(float seconds = 90f)
        {
            SeekWebVideoRelative(Mathf.Clamp(seconds, 15f, 300f));
        }

        public void GoBackInBrowser()
        {
            if (_browserHandle != IntPtr.Zero) HvrVrBrowserNative.hvr_browser_go_back(_browserHandle);
        }

        public void GoForwardInBrowser()
        {
            if (_browserHandle != IntPtr.Zero) HvrVrBrowserNative.hvr_browser_go_forward(_browserHandle);
        }

        public void ReloadBrowser()
        {
            if (_browserHandle != IntPtr.Zero) HvrVrBrowserNative.hvr_browser_reload(_browserHandle);
        }

        public void SetMutedExplicit(bool muted)
        {
            _isMuted = muted;
            if (_browserHandle != IntPtr.Zero) HvrVrBrowserNative.hvr_browser_set_muted(_browserHandle, muted ? 1 : 0);
        }

        public void StepScreenDistance(float deltaMeters)
        {
            SetScreenDistance(_distanceMeters + deltaMeters);
        }

        public void SetScreenDistance(float distanceMeters)
        {
            _distanceMeters = Mathf.Clamp(distanceMeters, 1.45f, 4.80f);
            ApplyScreenPoseImmediate();
        }

        public void SetHudVisible(bool visible, bool immediate = false)
        {
            _hudVisible = visible;
            _topBarFader?.SetVisible(visible, immediate);
            _windowGrabBar?.GetFader()?.SetVisible(visible, immediate);
            _controller?.SetSystemDockVisible(visible, immediate);
            if (!visible)
            {
                _controller?.CloseControlCenter(immediate);
                _virtualKeyboard?.HideAll(immediate);
            }
        }

        public void ToggleHudVisible()
        {
            if (_controller != null && _controller.IsControlCenterOpen)
            {
                _controller.CloseControlCenter();
                return;
            }
            SetHudVisible(!_hudVisible);
        }

        public void SetComfortDrawerVisible(bool visible)
        {
            if (_controller == null) return;
            if (visible) _controller.OpenControlCenterQuick();
            else _controller.CloseControlCenter();
        }

        public void SetLightsOut(bool dimmed)
        {
            _lightsOut = dimmed;
            _controller?.SetHallLightsDimmed(dimmed);
            _windowGrabBar?.SetLightsOutActive(dimmed);
        }

        public void ToggleVirtualKeyboard()
        {
            _virtualKeyboard?.ToggleKeyboard();
        }

        public void InjectTextIntoFocusedWebInput(string text, bool autoSubmit = false)
        {
            if (_browserHandle == IntPtr.Zero || string.IsNullOrEmpty(text)) return;
            string escaped = EscapeJsString(text);
            string submitJs = autoSubmit
                ? "var ev=new KeyboardEvent('keydown',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true});el.dispatchEvent(ev);if(el.form){el.form.submit();}"
                : string.Empty;
            string js =
                $"(function(){{var el=document.activeElement;if(!el||(!('value' in el)&&!el.isContentEditable)){{el=document.querySelector('input[type=search],input[type=text],input.nav-search-input,input#search');if(el)el.focus();}}" +
                $"if(!el)return;if('value' in el){{var desc=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value');var cur=el.value||'';var next=cur+'{escaped}';" +
                $"if(desc&&desc.set)desc.set.call(el,next);else el.value=next;el.dispatchEvent(new Event('input',{{bubbles:true}}));el.dispatchEvent(new Event('change',{{bubbles:true}}));{submitJs}}}" +
                $"else if(el.isContentEditable){{document.execCommand('insertText',false,'{escaped}');}}}})();";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        public void InjectBackspaceIntoFocusedWebInput()
        {
            if (_browserHandle == IntPtr.Zero) return;
            const string js =
                "(function(){var el=document.activeElement;if(!el||!('value' in el))return;var cur=el.value||'';if(!cur.length)return;" +
                "var next=cur.slice(0,-1);var desc=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value');" +
                "if(desc&&desc.set)desc.set.call(el,next);else el.value=next;el.dispatchEvent(new Event('input',{bubbles:true}));})();";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        public void InjectClearIntoFocusedWebInput()
        {
            if (_browserHandle == IntPtr.Zero) return;
            const string js =
                "(function(){var el=document.activeElement;if(!el||!('value' in el))return;" +
                "var desc=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value');" +
                "if(desc&&desc.set)desc.set.call(el,'');else el.value='';el.dispatchEvent(new Event('input',{bubbles:true}));})();";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        public void InjectSubmitIntoFocusedWebInput()
        {
            if (_browserHandle == IntPtr.Zero) return;
            const string js =
                "(function(){var el=document.activeElement;if(!el)return;" +
                "var kd=new KeyboardEvent('keydown',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true});" +
                "var ku=new KeyboardEvent('keyup',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true});" +
                "el.dispatchEvent(kd);el.dispatchEvent(ku);" +
                "var btn=document.querySelector('.nav-search-btn,#search-icon-legacy,button[type=submit]');if(btn)btn.click();else if(el.form)el.form.submit();})();";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        public string CaptureBrowserFrameJpegBase64(int maxWidth = 1152)
        {
            if (_activeScreenTex == null) return string.Empty;
            return HvrVisualFrameCapture.CaptureTextureToJpegBase64(_activeScreenTex, maxWidth, flipVertical: true, jpegQuality: 80);
        }

        public void SetAudioDuckRatio(float duckRatio)
        {
            if (_browserHandle == IntPtr.Zero) return;
            string rStr = Mathf.Clamp(duckRatio, 0.05f, 1.0f).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            string js =
                $"(function(r){{try{{var els=document.querySelectorAll('video,audio');for(var i=0;i<els.length;i++){{var m=els[i];" +
                $"if(r<0.985){{if(m.__hvrOrigVol===undefined)m.__hvrOrigVol=m.volume;m.volume=Math.max(0.03,Math.min(1.0,m.__hvrOrigVol*r));}}" +
                $"else if(m.__hvrOrigVol!==undefined){{m.volume=m.__hvrOrigVol;delete m.__hvrOrigVol;}}}}}}catch(e){{}}}})({rStr});";
            HvrVrBrowserNative.hvr_browser_eval_js(_browserHandle, js);
        }

        public void SyncVoiceAndPassthroughBadges(bool isListening, HvrPassthroughMode ptMode, bool isAiBusyOrSpeaking = false)
        {
            // Badges are now cleanly unified inside HvrUnifiedSystemDock & HvrControlCenterPanel
        }

        public void ShowToast(string msg, float durationSec = 2.6f)
        {
            _controller?.ShowQuietStatusChip(HvrIconKind.Browser, msg, durationSec);
        }

        public void OpenCurrentVideoInVr3DPlayer()
        {
            string url = _browserHandle != IntPtr.Zero ? HvrVrBrowserNative.GetUrl(_browserHandle) : _currentUrl;
            if (string.IsNullOrWhiteSpace(url)) url = _currentUrl;
            if (!IsPlayableVideoPageUrl(url))
            {
                ShowToast("请先点开一部具体视频，再点「3D影院」", 3.0f);
                return;
            }
            if (_browserHandle != IntPtr.Zero)
            {
                HvrVrBrowserNative.hvr_browser_export_cookies(_browserHandle, null);
            }
            ShowToast("正在原地热切至 3D 影院（浏览器后台静音保活）...", 2.2f);
            _controller?.EnterEmbeddedCinema(url, fromBrowser: true);
        }

        public void RecenterScreenToGaze()
        {
            if (_root == null) return;
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);

            Vector3 headPos = _inputService != null ? _inputService.HeadWorldPosition : new Vector3(0f, 1.25f, 0f);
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
                Vector3 flat = new Vector3(rawFwd.x, 0f, rawFwd.z);
                if (flat.sqrMagnitude < 0.001f) flat = Vector3.forward;
                _anchorForward = flat.normalized;
                _anchorUp = Vector3.up;
            }

            _anchorHeadPos = headPos;
            ApplyScreenPoseImmediate();
        }

        private void ApplyScreenDirectionFromDrag(Vector3 desiredDir)
        {
            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            _anchorHeadPos = _inputService != null ? _inputService.HeadWorldPosition : _anchorHeadPos;
            Quaternion headRot = _inputService != null ? _inputService.HeadWorldRotation : Quaternion.identity;

            Vector3 dir = desiredDir.sqrMagnitude > 0.001f ? desiredDir.normalized : Vector3.forward;
            _anchorForward = Vector3.Slerp(_anchorForward, dir, 0.35f).normalized;
            _anchorUp = _anchorForward.y > 0.42f || HvrPassthroughRuntimeBridge.IsReclinedMode
                ? HvrSweetSpotCanvasFollow.ComputeGimbalFreeUpVector(_anchorForward, headRot)
                : Vector3.up;
            ApplyScreenPoseImmediate();
        }

        private void ApplyScreenPoseImmediate()
        {
            if (_root == null) return;
            Vector3 up = _anchorUp.sqrMagnitude > 0.001f ? _anchorUp : Vector3.up;
            _root.transform.position = _anchorHeadPos + _anchorForward * _distanceMeters + up * 0.04f;
            _root.transform.rotation = Quaternion.LookRotation(_anchorForward, up);
        }

        private void Update()
        {
            if (!_isActive) return;

            if (_inputService == null) HvrServiceRegistry.TryResolve(out _inputService);
            if (_raycaster == null) HvrServiceRegistry.TryResolve(out _raycaster);

            PollBrowserFrame();
            UpdatePointerInteraction();

            // Sample ambient screen glow smoothly into the dark cinema lounge
            if (_activeScreenTex != null && _controller != null)
            {
                _controller.FeedAmbientScreenGlow(_activeScreenTex, _anchorForward);
            }

            _metaPollTimer += Time.unscaledDeltaTime;
            if (_metaPollTimer >= 0.45f)
            {
                _metaPollTimer = 0f;
                PollBrowserMetadata();
            }
        }

        private void EnsureNativeBrowserStarted(string initialUrl)
        {
            if (_browserHandle != IntPtr.Zero) return;
            try
            {
                _browserHandle = HvrVrBrowserNative.hvr_browser_create(
                    BrowserWidth,
                    BrowserHeight,
                    string.IsNullOrWhiteSpace(initialUrl) ? "https://www.bilibili.com" : initialUrl,
                    null);
                if (_browserHandle != IntPtr.Zero)
                {
                    _browserSessionId = HvrVrBrowserNative.hvr_browser_get_session_id(_browserHandle);
                    _renderEventFunc = HvrVrBrowserNative.hvr_browser_get_render_event_func();
                    HvrVrBrowserNative.hvr_browser_set_zoom(_browserHandle, ZoomPresets[_zoomPresetIdx]);
                }
                _lastSeq = 0;
                HighlightActiveSiteTab(initialUrl);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[VrEmbeddedBrowser] 启动 hvr_vr_browser.dll 失败：{ex.Message}");
            }
        }

        private void ShutdownNativeBrowser()
        {
            if (_browserHandle != IntPtr.Zero)
            {
                try
                {
                    HvrVrBrowserNative.hvr_browser_set_unity_target_texture(_browserHandle, IntPtr.Zero);
                    HvrVrBrowserNative.hvr_browser_destroy(_browserHandle);
                }
                catch (Exception ex)
                {
                    HvrRuntimeConfigStore.LogWarningRateLimited("browser_destroy", $"[VrEmbeddedBrowser] 释放原生浏览器句柄异常：{ex.Message}");
                }
                _browserHandle = IntPtr.Zero;
                _browserSessionId = 0;
            }
            if (_stagingBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_stagingBuffer);
                _stagingBuffer = IntPtr.Zero;
                _stagingCapacity = 0;
            }
            _lastSeq = 0;
        }

        private void PollBrowserFrame()
        {
            if (_browserHandle == IntPtr.Zero) return;
            if (HvrVrBrowserNative.hvr_browser_get_info(_browserHandle, out HvrBrowserFrameInfo info) == 0) return;

            bool focusedNow = info.input_focused != 0;
            HvrUnifiedInputManager.SuppressKeyboardSelect = focusedNow;

            if (focusedNow && !_wasInputFocused)
            {
                if (HvrUiPreferences.AutoPopupVirtualKeyboard) _virtualKeyboard?.ShowKeyboard();
                else _virtualKeyboard?.ShowMicroBar();
            }
            else if (!focusedNow && _wasInputFocused && _virtualKeyboard != null && !_virtualKeyboard.IsKeyboardOpen)
            {
                _virtualKeyboard.HideAll();
            }
            _wasInputFocused = focusedNow;

            if (info.width == 0 || info.height == 0) return;

            // Detect runtime fallback if D3D11 cross-device OpenSharedResource failed on an exotic multi-GPU setup
            if (_usingZeroCopy && HvrVrBrowserNative.hvr_browser_is_zero_copy_active(_browserHandle) == 0)
            {
                Debug.LogWarning("[VrEmbeddedBrowser] D3D11 共享纹理零拷贝降级，自动无缝切换至 CPU 兼容上传路径。");
                _zeroCopyDisabledForSession = true;
                HvrVrBrowserNative.hvr_browser_set_unity_target_texture(_browserHandle, IntPtr.Zero);
                ReleaseBrowserTextures();
                _lastSeq = 0;
            }

            if (info.frame_sequence == _lastSeq && _lastSeq != 0 && _activeScreenTex != null) return;

            if (_activeScreenTex == null || _texWidth != info.width || _texHeight != info.height)
            {
                HvrVrBrowserNative.hvr_browser_set_unity_target_texture(_browserHandle, IntPtr.Zero);
                ReleaseBrowserTextures();

                bool canZeroCopy =
                    !_zeroCopyDisabledForSession &&
                    SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Direct3D11 &&
                    SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.BGRA32) &&
                    _renderEventFunc != IntPtr.Zero &&
                    _browserSessionId > 0;

                if (canZeroCopy)
                {
                    var desc = new RenderTextureDescriptor((int)info.width, (int)info.height, RenderTextureFormat.BGRA32, 0)
                    {
                        sRGB = true,
                        useMipMap = false,
                        autoGenerateMips = false,
                        msaaSamples = 1
                    };
                    _browserZeroCopyRt = new RenderTexture(desc)
                    {
                        name = $"VrBrowserZeroCopyRT_{info.width}x{info.height}",
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    _browserZeroCopyRt.Create();
                    HvrVrBrowserNative.hvr_browser_set_unity_target_texture(_browserHandle, _browserZeroCopyRt.GetNativeTexturePtr());
                    _activeScreenTex = _browserZeroCopyRt;
                    _usingZeroCopy = true;
                }
                else
                {
                    _browserTexture = new Texture2D((int)info.width, (int)info.height, TextureFormat.BGRA32, false, false)
                    {
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    _activeScreenTex = _browserTexture;
                    _usingZeroCopy = false;
                }

                _texWidth = info.width;
                _texHeight = info.height;

                if (_screenMaterial != null) _screenMaterial.mainTexture = _activeScreenTex;
                RebuildCurvedScreenMesh();
            }

            if (_usingZeroCopy)
            {
                // Pure VRAM-to-VRAM KeyedMutex CopyResource on Unity Render Thread (0 CPU memcpy, 0 PCIe readback!)
                _lastSeq = info.frame_sequence;
                GL.IssuePluginEvent(_renderEventFunc, _browserSessionId);
                return;
            }

            uint neededBytes = info.width * info.height * 4u;
            if (_stagingCapacity < neededBytes || _stagingBuffer == IntPtr.Zero)
            {
                if (_stagingBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_stagingBuffer);
                _stagingBuffer = Marshal.AllocHGlobal((int)neededBytes);
                _stagingCapacity = neededBytes;
            }

            int res = HvrVrBrowserNative.hvr_browser_copy_latest_bgra(
                _browserHandle, _stagingBuffer, _stagingCapacity, _lastSeq, out HvrBrowserFrameInfo copied);
            if (res == 1 && copied.width == _texWidth && copied.height == _texHeight)
            {
                uint expectedBytes = copied.width * copied.height * 4u;
                if (expectedBytes > 0 && expectedBytes <= _stagingCapacity)
                {
                    _lastSeq = copied.frame_sequence;
                    _browserTexture.LoadRawTextureData(_stagingBuffer, (int)expectedBytes);
                    _browserTexture.Apply(false, false);
                }
            }
        }

        private void PollBrowserMetadata()
        {
            if (_browserHandle == IntPtr.Zero) return;
            string url = HvrVrBrowserNative.GetUrl(_browserHandle);
            string title = HvrVrBrowserNative.GetTitle(_browserHandle);
            if (!string.IsNullOrEmpty(url))
            {
                _currentUrl = url;
                HighlightActiveSiteTab(url);
            }
            if (!string.IsNullOrEmpty(title))
            {
                bool changed = !string.Equals(_currentTitle, title, StringComparison.Ordinal);
                _currentTitle = title;
                if (_pageTitleText != null) _pageTitleText.text = HvrGlassTheme.Truncate(title, 22);
                if (changed)
                {
                    _controller?.NotifyActiveMediaContextChanged(title, _currentUrl);
                }
            }
        }

        private void UpdatePointerInteraction()
        {
            if (_inputService == null) return;
            HvrPointerState ptr = _inputService.PrimaryPointer;
            if (!ptr.IsConnected) return;

            // Unified Recenter (Middle-click long press 0.42s / 6DoF Left Stick / Long Menu): aligns BOTH yaw & vertical pitch!
            if (ptr.RecenterTriggered)
            {
                HvrUiAudioFeedback.PlayRecenter();
                Vector3 headFwd = (_inputService.HeadWorldRotation * Vector3.forward).normalized;
                if (headFwd.y > 0.55f && !HvrPassthroughRuntimeBridge.IsReclinedMode)
                {
                    _controller?.SetReclinedMode(true);
                    return;
                }
                _controller?.TriggerFullRecenter();
                RecenterScreenToGaze();
                return;
            }

            // Unified Show/Hide HUD (Middle-click short press <0.42s / 6DoF A/X)
            if (ptr.ToggleHudTriggered)
            {
                HvrUiAudioFeedback.PlayClick();
                ToggleHudVisible();
                return;
            }

            // 6DoF Direct Screen Grab with Grip button (SKYBOX / Virtual Desktop style!)
            if (ptr.IsSixDofPositional && _screenCollider != null)
            {
                if (ptr.GripDown && (_raycaster == null || !_raycaster.IsExternalUiHovered) &&
                    _screenCollider.Raycast(ptr.WorldRay, out _, 12f))
                {
                    _isSixDofGrabbingScreen = true;
                    _sixDofGrabPrevDir = ptr.WorldRay.direction.normalized;
                }
                if (_isSixDofGrabbingScreen)
                {
                    if (!ptr.GripHeld)
                    {
                        _isSixDofGrabbingScreen = false;
                    }
                    else
                    {
                        Vector3 curDir = ptr.WorldRay.direction.normalized;
                        if ((curDir - _sixDofGrabPrevDir).sqrMagnitude > 0.000004f)
                        {
                            _sixDofGrabPrevDir = curDir;
                            ApplyScreenDirectionFromDrag(curDir);
                        }
                        if (Mathf.Abs(ptr.PrimaryAxis2D.y) > 0.25f)
                        {
                            SetScreenDistance(_distanceMeters + ptr.PrimaryAxis2D.y * Time.unscaledDeltaTime * 1.4f);
                        }
                        return;
                    }
                }
            }

            if (_browserHandle == IntPtr.Zero || _screenCollider == null) return;

            if (_raycaster != null && _raycaster.IsExternalUiHovered)
            {
                ReleaseScreenMouseButtonsIfNeeded(ptr);
                return;
            }

            if (_screenCollider.Raycast(ptr.WorldRay, out RaycastHit hit, 12f))
            {
                float u = Mathf.Clamp01(hit.textureCoord.x);
                float v = Mathf.Clamp01(1.0f - hit.textureCoord.y);
                float surfW = _texWidth > 0 ? _texWidth : BrowserWidth;
                float surfH = _texHeight > 0 ? _texHeight : BrowserHeight;

                HvrSurfaceClickStabilizer.Actions act = _clickStabilizer.UpdateOnSurface(
                    u, v,
                    ptr.SelectDown, ptr.SelectHeld, ptr.SelectUp,
                    ptr.IsSpatialMouse,
                    surfW, surfH,
                    Time.unscaledTime);

                if (act.SendHoverMove)
                {
                    HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseMove, act.HoverU, act.HoverV, 0, 0);
                }
                if (act.SendLeftDown)
                {
                    HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseLeftDown, act.DownU, act.DownV, 0, 1);
                }
                if (act.SendDragMove)
                {
                    HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseMove, act.DragU, act.DragV, 0, 1);
                }
                if (act.SendLeftUp)
                {
                    HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseLeftUp, act.UpU, act.UpV, 0, 0);
                }

                int leftHeld = _clickStabilizer.IsPressed ? 1 : 0;

                // 100% Native Right-Click forwarded cleanly to WebView2!
                if (ptr.IsRightClickNative)
                {
                    if (ptr.SecondaryDown)
                    {
                        _wasRightDownOnScreen = true;
                        HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseRightDown, u, v, 0, leftHeld);
                    }
                    else if (ptr.SecondaryUp && _wasRightDownOnScreen)
                    {
                        _wasRightDownOnScreen = false;
                        HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseRightUp, u, v, 0, leftHeld);
                    }
                }

                float wheelSteps = ptr.ScrollDelta;
                if (Mathf.Abs(wheelSteps) > 0.01f &&
                    (UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl)))
                {
                    SetScreenDistance(_distanceMeters - wheelSteps * 0.18f);
                }
                else
                {
                    if (Mathf.Abs(wheelSteps) < 0.01f && Mathf.Abs(ptr.PrimaryAxis2D.y) > 0.35f)
                    {
                        wheelSteps = ptr.PrimaryAxis2D.y * 0.25f;
                    }
                    if (Mathf.Abs(wheelSteps) > 0.01f)
                    {
                        int wheelDelta = Mathf.RoundToInt(wheelSteps * 120f);
                        if (wheelDelta != 0)
                        {
                            HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseWheel, u, v, wheelDelta, leftHeld);
                        }
                    }
                }
            }
            else
            {
                ReleaseScreenMouseButtonsIfNeeded(ptr);
            }
        }

        private void ReleaseScreenMouseButtonsIfNeeded(HvrPointerState ptr)
        {
            if (_clickStabilizer.ReleaseOffSurface(ptr.SelectHeld, out float upU, out float upV, out bool hadHover))
            {
                HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseLeftUp, upU, upV, 0, 0);
            }
            if (_wasRightDownOnScreen && !ptr.SecondaryHeld)
            {
                _wasRightDownOnScreen = false;
                HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseRightUp, Mathf.Clamp01(_clickStabilizer.LastSentU), Mathf.Clamp01(_clickStabilizer.LastSentV), 0, 0);
            }
            if (hadHover)
            {
                HvrVrBrowserNative.hvr_browser_send_mouse(_browserHandle, HvrVrBrowserNative.MouseLeave, 0f, 0f, 0, 0);
            }
        }

        private void HighlightActiveSiteTab(string url)
        {
            string lower = (url ?? string.Empty).ToLowerInvariant();
            bool isBili = lower.Contains("bilibili.com") || lower.Contains("b23.tv");
            bool isYtVr = (lower.Contains("youtube.com") || lower.Contains("youtu.be")) && lower.Contains("vr180");
            bool isYt = (lower.Contains("youtube.com") || lower.Contains("youtu.be")) && !isYtVr;

            _btnTabBili?.SetSelected(isBili);
            _btnTabYt?.SetSelected(isYt);
            _btnTabYtVr?.SetSelected(isYtVr);
        }

        private static bool IsPlayableVideoPageUrl(string url)
        {
            if (!AppController.IsSupportedOnlineUrl(url)) return false;
            string lower = url.ToLowerInvariant();
            if (lower.Contains("bilibili.com")) return lower.Contains("/video/") || lower.Contains("/bangumi/play/");
            if (lower.Contains("youtube.com")) return lower.Contains("/watch") || lower.Contains("/shorts/");
            return lower.Contains("youtu.be/") || lower.Contains("b23.tv/");
        }

        private static string EscapeJsString(string s)
        {
            return (s ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("'", "\\'")
                .Replace("\r", string.Empty)
                .Replace("\n", " ");
        }

        private void BuildHierarchy()
        {
            _root = new GameObject("VrEmbeddedBrowserCinemaRoot");
            _root.transform.SetParent(transform, false);

            // 1. Frameless Curved Cinema Screen
            _screenGo = new GameObject("EmbeddedBrowserCurvedMesh");
            _screenGo.transform.SetParent(_root.transform, false);
            _screenGo.transform.localPosition = new Vector3(0f, 0.08f, 0f);

            _screenMeshFilter = _screenGo.AddComponent<MeshFilter>();
            var mr = _screenGo.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;

            Shader casShader = Shader.Find("HvrGlass/DesktopScreenCas");
            if (casShader == null) casShader = Shader.Find("Unlit/Texture");
            _screenMaterial = new Material(casShader) { name = "HvrEmbeddedBrowserCasMat" };
            if (_screenMaterial.HasProperty("_Sharpness")) _screenMaterial.SetFloat("_Sharpness", 0.0f);
            if (_screenMaterial.HasProperty("_Brightness")) _screenMaterial.SetFloat("_Brightness", 0.96f);
            if (_screenMaterial.HasProperty("_Contrast")) _screenMaterial.SetFloat("_Contrast", 1.01f);
            if (_screenMaterial.HasProperty("_FlipY")) _screenMaterial.SetFloat("_FlipY", 1.0f);
            mr.sharedMaterial = _screenMaterial;

            _screenCollider = _screenGo.AddComponent<MeshCollider>();
            RebuildCurvedScreenMesh();

            // 2. Slim Top Navigation Capsule (narrower than screen — ZERO sandwich clutter!)
            BuildSlimTopNavCapsule();

            // 3. visionOS-style Window Grab Bar directly beneath screen
            _windowGrabBar = HvrWindowGrabBar.Create(_root.transform, new Vector3(0f, -0.74f, -0.14f), new Vector3(-8f, 0f, 0f));
            _windowGrabBar.OnWindowDraggedDirection += ApplyScreenDirectionFromDrag;
            _windowGrabBar.OnWindowDistanceScrolled += StepScreenDistance;
            _windowGrabBar.OnRecenterClicked += () =>
            {
                HvrUiAudioFeedback.PlayRecenter();
                _controller?.TriggerFullRecenter();
                RecenterScreenToGaze();
            };
            _windowGrabBar.OnLightsToggleClicked += () => SetLightsOut(!_lightsOut);

            // 4. Frosted Glass Virtual Keyboard + Input Micro-Bar
            _virtualKeyboard = HvrSpatialVirtualKeyboard.Create(_root.transform, new Vector3(0f, -0.92f, -0.26f), 0.00124f);
            _virtualKeyboard.OnCommitText += txt => InjectTextIntoFocusedWebInput(txt, false);
            _virtualKeyboard.OnBackspace += InjectBackspaceIntoFocusedWebInput;
            _virtualKeyboard.OnClearAll += InjectClearIntoFocusedWebInput;
            _virtualKeyboard.OnSubmitEnter += () =>
            {
                InjectSubmitIntoFocusedWebInput();
                _virtualKeyboard.HideAll();
            };
            _virtualKeyboard.OnVoiceDictateRequested += () => _controller?.StartVoiceDictationToBrowser();
        }

        private void BuildSlimTopNavCapsule()
        {
            _topBarCanvasGo = new GameObject("BrowserSlimTopCapsuleCanvas");
            _topBarCanvasGo.transform.SetParent(_root.transform, false);
            _topBarCanvasGo.transform.localPosition = new Vector3(0f, 0.90f, -0.14f);
            _topBarCanvasGo.transform.localRotation = Quaternion.Euler(5f, 0f, 0f);

            var canvas = _topBarCanvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 28;
            _topBarCanvasGo.AddComponent<CanvasScaler>().dynamicPixelsPerUnit = 4.0f;
            _topBarCanvasGo.AddComponent<GraphicRaycaster>();
            _topBarCanvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = _topBarCanvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(884f, 58f);
            rt.localScale = Vector3.one * 0.00128f;
            _topBarFader = _topBarCanvasGo.AddComponent<HvrCanvasFader>();
            _topBarFader.EnsureInit(rt, disableWhenHidden: true);

            RectTransform bar = HvrGlassTheme.CreateGlassPanel(rt, "TopNavGlassPill", Vector2.zero, new Vector2(884f, 58f), 29f);

            // Navigation icon trio
            HvrGlassTheme.CreateButton(bar, "BtnBack", string.Empty, HvrIconKind.Back, new Vector2(-408f, 0f), new Vector2(40f, 40f), 16, GoBackInBrowser, HvrButtonStyle.Borderless);
            HvrGlassTheme.CreateButton(bar, "BtnFwd", string.Empty, HvrIconKind.Forward, new Vector2(-366f, 0f), new Vector2(40f, 40f), 16, GoForwardInBrowser, HvrButtonStyle.Borderless);
            HvrGlassTheme.CreateButton(bar, "BtnReload", string.Empty, HvrIconKind.Reload, new Vector2(-324f, 0f), new Vector2(40f, 40f), 16, ReloadBrowser, HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateDivider(bar, "DivL", new Vector2(-294f, 0f), new Vector2(1.5f, 24f));

            // 3 compact site tabs (borderless monochrome -> ice-blue when active)
            _btnTabBili = HvrGlassTheme.CreateButton(bar, "TabBili", "B站", HvrIconKind.None, new Vector2(-248f, 0f), new Vector2(72f, 40f), 16, () => NavigateTo("https://www.bilibili.com"), HvrButtonStyle.Borderless, true);
            _btnTabYt = HvrGlassTheme.CreateButton(bar, "TabYt", "YouTube", HvrIconKind.None, new Vector2(-162f, 0f), new Vector2(92f, 40f), 16, () => NavigateTo("https://www.youtube.com"), HvrButtonStyle.Borderless, true);
            _btnTabYtVr = HvrGlassTheme.CreateButton(bar, "TabYtVr", "VR180", HvrIconKind.None, new Vector2(-76f, 0f), new Vector2(76f, 40f), 16, () => NavigateTo("https://www.youtube.com/results?search_query=vr180+3d+4k"), HvrButtonStyle.Borderless, true);

            HvrGlassTheme.CreateDivider(bar, "DivR", new Vector2(-28f, 0f), new Vector2(1.5f, 24f));

            _pageTitleText = HvrGlassTheme.CreateLabel(bar, "PageTitle", "Bilibili", new Vector2(64f, 0f), new Vector2(162f, 36f), 15, TextAnchor.MiddleLeft, HvrGlassTheme.TextSecondary);

            // Accent focal pill: Send to 3D Cinema + Obvious Settings & Home buttons!
            HvrGlassTheme.CreateButton(bar, "BtnSend3D", "3D 影院", HvrIconKind.Play, new Vector2(214f, 0f), new Vector2(114f, 40f), 15, OpenCurrentVideoInVr3DPlayer, HvrButtonStyle.AccentPill);
            HvrGlassTheme.CreateButton(bar, "BtnBrowserSettings", "设置", HvrIconKind.Sliders, new Vector2(326f, 0f), new Vector2(92f, 40f), 15, () => _controller?.ToggleControlCenter(), HvrButtonStyle.FilledPill);
            HvrGlassTheme.CreateButton(bar, "BtnBrowserHome", string.Empty, HvrIconKind.Home, new Vector2(404f, 0f), new Vector2(42f, 40f), 15, () => _controller?.ShowMainDesktop(), HvrButtonStyle.Borderless);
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

            var mesh = new Mesh { name = "VrEmbeddedBrowserMesh" };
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
