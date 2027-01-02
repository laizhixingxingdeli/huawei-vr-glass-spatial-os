using System;
using HvrGlass.Input;
using HvrGlass.Player;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrHome.Cinema
{
    /// <summary>
    /// vr-home 内置同进程 3D 影院宿主控制器（独立组件，避免向 AppController 堆砌代码）：
    /// - 通过 ~160ms 空间平滑淡入淡出原地热切进出 3D 影院，全程不断开 OpenXR、6DoF 追踪与语音 WebSocket；
    /// - 从内置浏览器切入时自动静音保活 WebView2 实例（不销毁页面与滚动位置），退出影院后秒回原网页；
    /// - 退出影院时立即释放视频解码器，零显存/解码器残留。
    /// </summary>
    public sealed class VrHomeEmbeddedCinemaHost : MonoBehaviour, IHvrCinemaPlayerHost
    {
        public enum ExitDestination
        {
            ReturnToOrigin = 0,
            Home = 1,
            Browser = 2,
            DesktopMirror = 3
        }

        private AppController _home;
        private VrSpatialTransitionFader _fader;
        private HvrCinemaPlayerController _cinema;
        private bool _isActive;
        private bool _enteredFromBrowser;
        private bool _browserWasMutedBeforeCinema;

        public bool IsEmbeddedMode => true;
        public bool IsCinemaActive => _isActive;
        public bool EnteredFromBrowser => _enteredFromBrowser;
        public HvrCinemaPlayerController CinemaController => _cinema;

        public void Initialize(
            AppController home,
            VrSpatialTransitionFader fader,
            HvrVoiceAssistantService sharedVoice,
            HvrVoiceFloatingHud sharedVoiceHud,
            HvrLiveSubtitleOverlay sharedLiveSubtitles)
        {
            _home = home;
            _fader = fader;

            if (_cinema == null)
            {
                var go = new GameObject("HvrEmbeddedCinemaSession");
                go.transform.SetParent(transform, false);
                _cinema = go.AddComponent<HvrCinemaPlayerController>();
                _cinema.ConfigureEmbedded(this, sharedVoice, sharedVoiceHud, sharedLiveSubtitles);
            }
        }

        public void EnterCinema(
            string optionalMediaPath = null,
            bool fromBrowser = false,
            bool openBrowserDrawerIfEmpty = false,
            bool immediate = false)
        {
            if (_cinema == null) return;

            // 若已在同进程 3D 影院内，直接原地切换影片无需重复离场再进场
            if (_isActive)
            {
                if (!string.IsNullOrWhiteSpace(optionalMediaPath))
                {
                    _cinema.OpenVideo(optionalMediaPath);
                }
                else if (openBrowserDrawerIfEmpty)
                {
                    _cinema.ControlBar?.OpenBrowserDrawerExplicit();
                }
                return;
            }

            Action applySwitch = () =>
            {
                _enteredFromBrowser = fromBrowser;
                _home?.OnBeforeEnterEmbeddedCinema(fromBrowser, out _browserWasMutedBeforeCinema);
                _isActive = true;
                _cinema.ActivateEmbeddedSession(optionalMediaPath, openBrowserDrawerIfEmpty);
            };

            if (immediate || _fader == null)
            {
                applySwitch();
            }
            else
            {
                _fader.RunCrossfade(applySwitch, totalDurationSec: 0.16f, peakAlpha: 0.86f);
            }
        }

        public void ExitCinema(ExitDestination destination = ExitDestination.ReturnToOrigin, string optionalBrowserUrl = null, bool immediate = false)
        {
            if (!_isActive) return;

            Action applyExit = () =>
            {
                bool restoreBrowser = destination == ExitDestination.Browser ||
                                      (destination == ExitDestination.ReturnToOrigin && _enteredFromBrowser);
                bool restoreMuted = _browserWasMutedBeforeCinema;
                _enteredFromBrowser = false;
                _isActive = false;

                _cinema?.DeactivateEmbeddedSessionAndReleaseDecoder();

                if (_home == null) return;
                if (restoreBrowser)
                {
                    _home.OnExitedEmbeddedCinemaToBrowser(restoreMuted, optionalBrowserUrl);
                }
                else if (destination == ExitDestination.DesktopMirror)
                {
                    _home.OnExitedEmbeddedCinemaToDesktopMirror();
                }
                else
                {
                    _home.OnExitedEmbeddedCinemaToHome();
                }
            };

            if (immediate || _fader == null)
            {
                applyExit();
            }
            else
            {
                _fader.RunCrossfade(applyExit, totalDurationSec: 0.16f, peakAlpha: 0.86f);
            }
        }

        public void HandleAudioDucking(float duckRatio)
        {
            if (!_isActive || _cinema == null || _cinema.VideoBackend == null) return;
            float baseVol = _cinema.MemoryStore != null ? _cinema.MemoryStore.Global.Volume : 0.85f;
            _cinema.VideoBackend.Volume = Mathf.Clamp01(baseVol * Mathf.Clamp(duckRatio, 0.15f, 1.0f));
        }

        public void ForwardVoiceStateChanged(HvrVoiceServiceState state, string msg)
        {
            if (_isActive) _cinema?.NotifyExternalVoiceStateChanged(state, msg);
        }

        public void ForwardVoiceTranscript(string transcript, float latencyMs)
        {
            if (_isActive) _cinema?.HandleExternalVoiceTranscript(transcript, latencyMs);
        }

        public void ForwardAiResponse(HvrAiAssistantResponse resp)
        {
            if (_isActive) _cinema?.HandleExternalAiResponse(resp);
        }

        public void OnCinemaRequestReturnHome()
        {
            ExitCinema(ExitDestination.ReturnToOrigin);
        }

        public void OnCinemaRequestOpenBrowser(string optionalUrl = null)
        {
            ExitCinema(ExitDestination.Browser, optionalUrl);
        }

        public void OnCinemaRequestOpenDesktopMirror()
        {
            ExitCinema(ExitDestination.DesktopMirror);
        }

        public void OnCinemaStatusNotice(HvrIconKind icon, string message, float durationSec = 2.6f)
        {
            _home?.ShowQuietStatusChip(icon, message, durationSec);
        }
    }
}
