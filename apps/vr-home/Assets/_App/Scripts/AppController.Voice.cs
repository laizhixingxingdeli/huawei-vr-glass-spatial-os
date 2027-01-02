using System;
using HvrApps.VrHome.Browser;
using HvrApps.VrHome.Desktop;
using HvrApps.VrHome.Driver;
using HvrApps.VrHome.Launcher;
using HvrApps.VrHome.Spatial;
using HvrApps.VrHome.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;


namespace HvrApps.VrHome
{
    public sealed partial class AppController
    {
        // ==================== Voice Dual-Track & Undo Routing ====================

        private void SyncVoiceAndPassthroughUi()
        {
            bool listening = _voiceService != null && _voiceService.IsListening;
            bool aiActive = _voiceService != null && (_voiceService.IsThinking || _voiceService.IsSpeaking);
            _dashboard?.SyncVoiceAndPassthroughBadges(listening, _activePassthroughMode, aiActive);
            _systemDock?.SyncSystemStates(listening || aiActive, _activePassthroughMode, IsControlCenterOpen);
        }

        private void HandleAudioDuckingChanged(float duckRatio)
        {
            if (IsEmbeddedCinemaActive)
            {
                _embeddedCinema.HandleAudioDucking(duckRatio);
                return;
            }
            if (_embeddedBrowser != null && _embeddedBrowser.IsActive)
            {
                _embeddedBrowser.SetAudioDuckRatio(duckRatio);
            }
        }

        private void HandleVoiceStateChanged(HvrVoiceServiceState state, string msg)
        {
            SyncVoiceAndPassthroughUi();
            if (IsEmbeddedCinemaActive)
            {
                _embeddedCinema.ForwardVoiceStateChanged(state, msg);
            }
        }

        private void HandleVoiceTranscriptReady(string transcript, float latencyMs)
        {
            SyncVoiceAndPassthroughUi();
            if (IsEmbeddedCinemaActive)
            {
                _embeddedCinema.ForwardVoiceTranscript(transcript, latencyMs);
                return;
            }
            bool browserOpen = _embeddedBrowser != null && _embeddedBrowser.IsActive;

            // Voice Dictation directly into active WebView2 search input!
            if (_pendingBrowserVoiceDictation)
            {
                _pendingBrowserVoiceDictation = false;
                if (browserOpen && !string.IsNullOrWhiteSpace(transcript))
                {
                    _embeddedBrowser.InjectTextIntoFocusedWebInput(transcript.Trim(), autoSubmit: true);
                    HvrUiAudioFeedback.PlaySilentVoiceAck();
                    _voiceHud?.ShowSilentControlFeedback(HvrIconKind.Search, $"已语音填入并搜索：{HvrGlassTheme.Truncate(transcript, 18)}", null, null, 2.6f);
                }
                return;
            }

            if (HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    transcript, browserOpen, _activePassthroughMode,
                    out HvrVoiceIntent intent, out HvrAiVisualSource visualSource, out string cleanedAiQuery))
            {
                DispatchAiAssistantQuery(cleanedAiQuery, visualSource);
                return;
            }

            switch (intent.Kind)
            {
                case HvrVoiceIntentKind.DismissAssistant:
                    _voiceService?.DismissAssistantQuietly();
                    _voiceHud?.HideImmediate();
                    HvrUiAudioFeedback.PlaySilentVoiceAck();
                    break;
                case HvrVoiceIntentKind.LiveSubtitlesOn:
                case HvrVoiceIntentKind.LiveSubtitlesOff:
                {
                    bool enableLive = intent.Kind == HvrVoiceIntentKind.LiveSubtitlesOn;
                    bool prevLive = _voiceService != null && _voiceService.IsLiveSubtitlesEnabled;
                    _voiceService?.SetLiveSubtitlesEnabled(enableLive);
                    if (enableLive) _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles,
                        enableLive ? "AI 实时双语字幕：开" : "AI 实时双语字幕：关",
                        enableLive ? "已开启实时双语翻译字幕" : "已关闭实时双语字幕",
                        null, () => _voiceService?.SetLiveSubtitlesEnabled(prevLive));
                    break;
                }
                case HvrVoiceIntentKind.LiveSubtitlesPinOn:
                case HvrVoiceIntentKind.LiveSubtitlesPinOff:
                {
                    bool pin = intent.Kind == HvrVoiceIntentKind.LiveSubtitlesPinOn;
                    if (pin && _voiceService != null && !_voiceService.IsLiveSubtitlesEnabled)
                    {
                        _voiceService.SetLiveSubtitlesEnabled(true);
                    }
                    _liveSubtitleOverlay?.SetPinned(pin);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles,
                        pin ? "双语字幕常驻显示：开" : "双语字幕自动隐藏：开",
                        pin ? "已将双语字幕设为常驻显示" : "已取消字幕常驻");
                    break;
                }
                case HvrVoiceIntentKind.BrowserClickVideoIndex:
                {
                    int idx = Mathf.Clamp(Mathf.RoundToInt(intent.FloatArgument), 1, 20);
                    if (browserOpen)
                    {
                        _embeddedBrowser.ClickVideoCardByIndex(idx);
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"已点开第 {idx} 个视频", $"正在打开第{idx}个视频");
                    }
                    else if (_catalog != null && idx - 1 < _catalog.RecentVideos.Count)
                    {
                        VrRecentVideoEntry rv = _catalog.RecentVideos[idx - 1];
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"续播第 {idx} 部：{HvrGlassTheme.Truncate(rv.DisplayTitle, 16)}", $"正在打开第{idx}部最近影片");
                        LaunchPlayerWithVideo(rv.FilePath);
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Browser, $"当前页面未找到第 {idx} 个视频", $"未找到第{idx}个视频");
                    }
                    break;
                }
                case HvrVoiceIntentKind.BrowserDanmakuOn:
                case HvrVoiceIntentKind.BrowserDanmakuOff:
                {
                    bool dmOn = intent.Kind == HvrVoiceIntentKind.BrowserDanmakuOn;
                    if (browserOpen) _embeddedBrowser.SetWebDanmakuEnabled(dmOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, dmOn ? "网页弹幕：开" : "网页弹幕：关", dmOn ? "已打开弹幕" : "已关掉弹幕", null, () => _embeddedBrowser?.SetWebDanmakuEnabled(!dmOn));
                    break;
                }
                case HvrVoiceIntentKind.BrowserHighestQuality:
                    if (browserOpen) _embeddedBrowser.SetWebHighestQuality();
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles, "已切换最高可用画质", "已尝试切换最高画质");
                    break;
                case HvrVoiceIntentKind.SkipIntro:
                    if (browserOpen) _embeddedBrowser.SkipWebIntroSeconds(90f);
                    ConfirmVoiceAction(transcript, HvrIconKind.SeekFwd, "跳过片头 +90 秒", "已跳过片头", null, () => _embeddedBrowser?.SeekWebVideoRelative(-90f));
                    break;
                case HvrVoiceIntentKind.UndoLastAction:
                    if (_voiceUndo.TryUndo(out string undone))
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Undo, $"已撤销：{undone}", "已为您撤销上一步操作");
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Undo, "暂无可撤销的最近操作", "暂无可撤销操作");
                    }
                    break;
                case HvrVoiceIntentKind.SearchBilibili:
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    _embeddedBrowser?.SearchOnBilibili(intent.QueryArgument);
                    ConfirmVoiceAction(transcript, HvrIconKind.Search, $"B站搜索：{intent.QueryArgument}", $"正在B站搜索{intent.QueryArgument}");
                    break;
                case HvrVoiceIntentKind.SearchYouTube:
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    _embeddedBrowser?.SearchOnYouTube(intent.QueryArgument);
                    ConfirmVoiceAction(transcript, HvrIconKind.Search, $"YouTube 搜索：{intent.QueryArgument}", $"正在YouTube搜索{intent.QueryArgument}");
                    break;
                case HvrVoiceIntentKind.SearchCurrentSite:
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    _embeddedBrowser?.SearchOnCurrentSite(intent.QueryArgument);
                    ConfirmVoiceAction(transcript, HvrIconKind.Search, $"搜索：{intent.QueryArgument}", $"正在搜索{intent.QueryArgument}");
                    break;
                case HvrVoiceIntentKind.PassthroughFull:
                case HvrVoiceIntentKind.PassthroughDeskPortal:
                case HvrVoiceIntentKind.PassthroughOff:
                case HvrVoiceIntentKind.PassthroughCycle:
                {
                    HvrPassthroughMode prevPt = _activePassthroughMode;
                    HvrPassthroughMode nextPt = intent.Kind == HvrVoiceIntentKind.PassthroughFull ? HvrPassthroughMode.FullStereo
                        : (intent.Kind == HvrVoiceIntentKind.PassthroughDeskPortal ? HvrPassthroughMode.DeskPortal
                        : (intent.Kind == HvrVoiceIntentKind.PassthroughOff ? HvrPassthroughMode.Off : HvrPassthroughRuntimeBridge.CycleNextMode(prevPt)));
                    SetPassthroughMode(nextPt, suppressHudBanner: true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Passthrough, $"透视：{HvrPassthroughRuntimeBridge.GetModeDisplayName(nextPt)}", $"透视已切为{HvrPassthroughRuntimeBridge.GetModeDisplayName(nextPt)}", null, () => SetPassthroughMode(prevPt, true));
                    break;
                }
                case HvrVoiceIntentKind.OpenIn3DCinema:
                    ConfirmVoiceAction(transcript, HvrIconKind.Cinema3D, "正在送入真 3D 影院", "正在打开3D影院");
                    if (browserOpen) _embeddedBrowser.OpenCurrentVideoInVr3DPlayer();
                    else LaunchPlayerFromClipboardOrPicker();
                    break;
                case HvrVoiceIntentKind.OpenLocalPlayer:
                    VrHomeAppEntry player = _catalog?.FindAppById("vr-player");
                    if (player != null) LaunchApp(player, null);
                    break;
                case HvrVoiceIntentKind.OpenDesktopMirror:
                    EnterVirtualDesktopCinema();
                    ConfirmVoiceAction(transcript, HvrIconKind.Desktop, "已切入电脑曲面屏", "已切换到电脑桌面投屏");
                    break;
                case HvrVoiceIntentKind.OpenBilibiliHome:
                    EnterEmbeddedBrowser("https://www.bilibili.com");
                    ConfirmVoiceAction(transcript, HvrIconKind.Browser, "已打开 Bilibili", "已打开B站");
                    break;
                case HvrVoiceIntentKind.OpenYouTubeHome:
                    EnterEmbeddedBrowser("https://www.youtube.com");
                    ConfirmVoiceAction(transcript, HvrIconKind.Browser, "已打开 YouTube", "已打开YouTube");
                    break;
                case HvrVoiceIntentKind.OpenYouTubeVr180:
                    EnterEmbeddedBrowser("https://www.youtube.com/results?search_query=vr180+3d+4k");
                    ConfirmVoiceAction(transcript, HvrIconKind.Browser, "已打开 VR180 专区", "已打开VR一百八十度专区");
                    break;
                case HvrVoiceIntentKind.ReturnHome:
                    ShowMainDesktop();
                    ConfirmVoiceAction(transcript, HvrIconKind.Home, "已返回空间主页", "已回到主页");
                    break;
                case HvrVoiceIntentKind.OpenSettings:
                    OpenControlCenterCategory(HvrSettingsCategory.DisplayComfort);
                    ConfirmVoiceAction(transcript, HvrIconKind.Settings, "已打开画质与护眼设置", "已打开设置");
                    break;
                case HvrVoiceIntentKind.OpenDriverCalibration:
                    OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sliders, "已打开硬件与 6DoF 标定", "已打开驱动标定");
                    break;
                case HvrVoiceIntentKind.CloseSettings:
                    CloseControlCenter();
                    ConfirmVoiceAction(transcript, HvrIconKind.Close, "已收起设置面板", "已关闭设置");
                    break;
                case HvrVoiceIntentKind.ResetOptics:
                    ResetToRecommendedDefaults();
                    ConfirmVoiceAction(transcript, HvrIconKind.Undo, "已恢复 CV10 推荐画质", "已恢复默认画质");
                    break;
                case HvrVoiceIntentKind.Recenter:
                    TriggerRecenter();
                    ConfirmVoiceAction(transcript, HvrIconKind.Recenter, "视角与巨幕已重居中", "屏幕已重居中");
                    break;
                case HvrVoiceIntentKind.ReclinedModeOn:
                case HvrVoiceIntentKind.ReclinedModeOff:
                {
                    bool prevRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
                    bool nextRec = intent.Kind == HvrVoiceIntentKind.ReclinedModeOn;
                    SetReclinedMode(nextRec, suppressHudBanner: true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Recline, nextRec ? "躺看天花板模式：开" : "已恢复坐姿水平模式", nextRec ? "已开启躺看模式" : "已恢复坐姿模式", null, () => SetReclinedMode(prevRec, true));
                    break;
                }
                case HvrVoiceIntentKind.SetDiopter:
                {
                    float prevL = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : 0f;
                    float prevR = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : 0f;
                    SetDiopterPrescription(intent.FloatArgument, intent.SecondaryFloatArgument, true, showOsd: false);
                    float nowL = _driverBridge != null ? _driverBridge.OpticsConfig.left_diopter_deg : 0f;
                    float nowR = _driverBridge != null ? _driverBridge.OpticsConfig.right_diopter_deg : 0f;
                    ConfirmVoiceAction(transcript, HvrIconKind.Sun, $"近视配平 左{nowL:F0}° / 右{nowR:F0}°", $"近视配平已设为左{nowL:F0}度右{nowR:F0}度", Mathf.Clamp01(Mathf.Max(nowL, nowR) / 700f), () => SetDiopterPrescription(prevL, prevR, true, false), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetBrightness:
                case HvrVoiceIntentKind.BrightnessUp:
                case HvrVoiceIntentKind.BrightnessDown:
                {
                    float prevBr = _driverBridge != null ? _driverBridge.OpticsConfig.brightness : 1.10f;
                    float nextBr = intent.Kind == HvrVoiceIntentKind.SetBrightness
                        ? intent.FloatArgument
                        : Mathf.Clamp(prevBr + (intent.Kind == HvrVoiceIntentKind.BrightnessUp ? +0.12f : -0.12f), 0.72f, 1.50f);
                    SetBrightness(nextBr);
                    RefreshControlCenterUi();
                    int pct = Mathf.RoundToInt(nextBr * 100f);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sun, $"亮度 {pct}%", $"亮度已调至百分之{pct}", Mathf.InverseLerp(0.72f, 1.50f, nextBr), () => { SetBrightness(prevBr); RefreshControlCenterUi(); }, openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetSharpness:
                case HvrVoiceIntentKind.SharpnessUp:
                case HvrVoiceIntentKind.SharpnessDown:
                {
                    float prevSh = _driverBridge != null ? _driverBridge.OpticsConfig.sharpness : 0.55f;
                    float nextSh = intent.Kind == HvrVoiceIntentKind.SetSharpness
                        ? intent.FloatArgument
                        : Mathf.Clamp01(prevSh + (intent.Kind == HvrVoiceIntentKind.SharpnessUp ? +0.15f : -0.15f));
                    SetSharpness(nextSh);
                    RefreshControlCenterUi();
                    int pct = Mathf.RoundToInt(nextSh * 100f);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles, $"CAS 锐化 {pct}%", $"锐化已调至百分之{pct}", nextSh, () => { SetSharpness(prevSh); RefreshControlCenterUi(); }, openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetRenderScale:
                case HvrVoiceIntentKind.RenderScaleUp:
                case HvrVoiceIntentKind.RenderScaleDown:
                {
                    float prevRs = ActiveEyeRenderScale;
                    float targetRs = intent.Kind == HvrVoiceIntentKind.SetRenderScale
                        ? intent.FloatArgument
                        : Mathf.Clamp(prevRs + (intent.Kind == HvrVoiceIntentKind.RenderScaleUp ? +0.20f : -0.20f), 0.80f, 2.25f);
                    float appliedRs = SetEyeRenderScale(targetRs);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, $"超采样 {appliedRs:F2}x ({Mathf.RoundToInt(1600f * appliedRs)}px)", $"超采样已调至{appliedRs:F2}倍", Mathf.InverseLerp(0.80f, 2.25f, appliedRs), () => SetEyeRenderScale(prevRs), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.SetIpd:
                case HvrVoiceIntentKind.IpdUp:
                case HvrVoiceIntentKind.IpdDown:
                {
                    float prevIpd = _driverBridge != null ? (_driverBridge.OpticsConfig.ipd_meters * 1000f) : 64.0f;
                    float nextIpd = intent.Kind == HvrVoiceIntentKind.SetIpd
                        ? intent.FloatArgument
                        : Mathf.Clamp(prevIpd + (intent.Kind == HvrVoiceIntentKind.IpdUp ? +1.0f : -1.0f), 54f, 74f);
                    SetIpdMm(nextIpd);
                    RefreshControlCenterUi();
                    ConfirmVoiceAction(transcript, HvrIconKind.Passthrough, $"双目瞳距 {nextIpd:F1} mm", $"瞳距已调至{nextIpd:F1}毫米", Mathf.InverseLerp(54f, 74f, nextIpd), () => { SetIpdMm(prevIpd); RefreshControlCenterUi(); }, openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.DistortionOn:
                case HvrVoiceIntentKind.DistortionOff:
                {
                    bool prevDist = _driverBridge == null || _driverBridge.OpticsConfig.distortion_enabled;
                    bool nextDist = intent.Kind == HvrVoiceIntentKind.DistortionOn;
                    SetDistortion(nextDist, _driverBridge != null ? _driverBridge.OpticsConfig.k1_green : 0.048f);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, nextDist ? "短焦反畸变：开" : "直通锐利：开", nextDist ? "已开启反畸变" : "已切为直通锐利", null, () => SetDistortion(prevDist, _driverBridge != null ? _driverBridge.OpticsConfig.k1_green : 0.048f));
                    break;
                }
                case HvrVoiceIntentKind.WebZoomIn:
                case HvrVoiceIntentKind.WebZoomOut:
                case HvrVoiceIntentKind.SetWebZoom:
                {
                    if (!browserOpen) EnterEmbeddedBrowser(null);
                    int prevPct = _embeddedBrowser != null ? _embeddedBrowser.CurrentWebZoomPercent : 155;
                    int nextPct = _embeddedBrowser != null
                        ? (intent.Kind == HvrVoiceIntentKind.SetWebZoom ? _embeddedBrowser.SetWebZoomPercent(Mathf.RoundToInt(intent.FloatArgument)) : _embeddedBrowser.StepWebZoom(intent.Kind == HvrVoiceIntentKind.WebZoomIn ? +1 : -1))
                        : 155;
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, $"网页字号 {nextPct}%", $"字号已调至百分之{nextPct}", Mathf.InverseLerp(85f, 220f, nextPct), () => _embeddedBrowser?.SetWebZoomPercent(prevPct), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.ScreenFlat:
                case HvrVoiceIntentKind.ScreenCurved:
                {
                    float prevC = _embeddedBrowser != null ? _embeddedBrowser.ScreenCurvatureDeg : 22f;
                    float nextC = intent.Kind == HvrVoiceIntentKind.ScreenFlat ? 0f : 24f;
                    SetScreenCurvature(nextC);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, nextC < 1f ? "平面巨幕" : "环绕曲面巨幕", nextC < 1f ? "已切为平面屏" : "已切为曲面屏", null, () => SetScreenCurvature(prevC));
                    break;
                }
                case HvrVoiceIntentKind.WakeWordOn:
                case HvrVoiceIntentKind.WakeWordOff:
                    SetWakeWordEnabled(intent.Kind == HvrVoiceIntentKind.WakeWordOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sparkles, intent.Kind == HvrVoiceIntentKind.WakeWordOn ? "免唤醒语音：开" : "免唤醒语音：关", intent.Kind == HvrVoiceIntentKind.WakeWordOn ? "已开启语音唤醒" : "已关闭语音唤醒");
                    break;
                case HvrVoiceIntentKind.LightsOut:
                case HvrVoiceIntentKind.LightsOn:
                {
                    bool prevL = _hallEnvironment != null && _hallEnvironment.IsLightsOut;
                    bool nextL = intent.Kind == HvrVoiceIntentKind.LightsOut;
                    SetLightsOut(nextL);
                    ConfirmVoiceAction(transcript, HvrIconKind.Moon, nextL ? "影院熄灯：纯黑" : "影院环境光：开", nextL ? "已开启影院熄灯" : "已打开环境光", null, () => SetLightsOut(prevL));
                    break;
                }
                case HvrVoiceIntentKind.WebFullscreen:
                    if (browserOpen) _embeddedBrowser.ToggleWebFullscreen();
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, "已切换网页全屏", "已切换全屏");
                    break;
                case HvrVoiceIntentKind.ScreenCloser:
                case HvrVoiceIntentKind.ScreenFarther:
                {
                    float prevD = _embeddedBrowser != null ? _embeddedBrowser.ScreenDistanceMeters : 2.65f;
                    float delta = intent.Kind == HvrVoiceIntentKind.ScreenCloser ? -0.35f : +0.35f;
                    SetScreenDistance(prevD + delta);
                    float nowD = _embeddedBrowser != null ? _embeddedBrowser.ScreenDistanceMeters : 2.65f;
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, $"巨幕距离 {nowD:F2} m", $"屏幕距离{nowD:F1}米", Mathf.InverseLerp(1.45f, 4.80f, nowD), () => SetScreenDistance(prevD), openFineTuneWindow: true);
                    break;
                }
                case HvrVoiceIntentKind.ScreenCycleSize:
                    CycleSizePreset();
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, "已切换巨幕尺寸", "已切换巨幕尺寸");
                    break;
                case HvrVoiceIntentKind.HideHud:
                    if (browserOpen) _embeddedBrowser.SetHudVisible(false);
                    ConfirmVoiceAction(transcript, HvrIconKind.Close, "已隐藏界面栏（中键短按唤出）", "已隐藏控制栏");
                    break;
                case HvrVoiceIntentKind.ShowHud:
                    if (browserOpen) _embeddedBrowser.SetHudVisible(true);
                    ConfirmVoiceAction(transcript, HvrIconKind.Display, "已显示界面栏", "已显示控制栏");
                    break;
                case HvrVoiceIntentKind.Pause:
                    if (browserOpen) _embeddedBrowser.ToggleWebVideoPlayPause(-1);
                    ConfirmVoiceAction(transcript, HvrIconKind.Pause, "已暂停", "已暂停");
                    break;
                case HvrVoiceIntentKind.Play:
                case HvrVoiceIntentKind.TogglePlayPause:
                    if (browserOpen)
                    {
                        _embeddedBrowser.ToggleWebVideoPlayPause(1);
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, "继续播放", "继续播放");
                    }
                    else if (_catalog != null && _catalog.RecentVideos.Count > 0)
                    {
                        VrRecentVideoEntry latest = _catalog.RecentVideos[0];
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"续播：{HvrGlassTheme.Truncate(latest.DisplayTitle, 18)}", "正在继续播放上次看的影片");
                        LaunchPlayerWithVideo(latest.FilePath);
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, "暂无最近观看记录，请先挑选影片", "暂无最近观看记录");
                    }
                    break;
                case HvrVoiceIntentKind.SeekForward:
                case HvrVoiceIntentKind.SeekBackward:
                {
                    float sec = intent.FloatArgument > 0f ? intent.FloatArgument : (intent.Kind == HvrVoiceIntentKind.SeekForward ? 15f : 10f);
                    float signed = intent.Kind == HvrVoiceIntentKind.SeekForward ? sec : -sec;
                    if (browserOpen) _embeddedBrowser.SeekWebVideoRelative(signed);
                    ConfirmVoiceAction(transcript, signed >= 0 ? HvrIconKind.SeekFwd : HvrIconKind.SeekBack, signed >= 0 ? $"快进 {sec:F0} 秒" : $"快退 {sec:F0} 秒", signed >= 0 ? $"已快进{sec:F0}秒" : $"已后退{sec:F0}秒", null, () => _embeddedBrowser?.SeekWebVideoRelative(-signed));
                    break;
                }
                case HvrVoiceIntentKind.Mute:
                    if (browserOpen) _embeddedBrowser.SetMutedExplicit(true);
                    ConfirmVoiceAction(transcript, HvrIconKind.VolumeMute, "已静音", "已静音", null, () => _embeddedBrowser?.SetMutedExplicit(false));
                    break;
                case HvrVoiceIntentKind.Unmute:
                    if (browserOpen) _embeddedBrowser.SetMutedExplicit(false);
                    ConfirmVoiceAction(transcript, HvrIconKind.Volume, "已恢复声音", "已恢复声音");
                    break;
                case HvrVoiceIntentKind.PlayRecentVideo:
                    if (_catalog != null && _catalog.RecentVideos.Count > 0)
                    {
                        VrRecentVideoEntry latest = _catalog.RecentVideos[0];
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, $"续播：{HvrGlassTheme.Truncate(latest.DisplayTitle, 18)}", "正在续播最近看过的影片");
                        LaunchPlayerWithVideo(latest.FilePath);
                    }
                    else
                    {
                        ConfirmVoiceAction(transcript, HvrIconKind.Play, "暂无最近观看记录", "暂无最近观看记录");
                    }
                    break;
                case HvrVoiceIntentKind.PlayClipboardUrl:
                    LaunchPlayerFromClipboardUrl();
                    break;
                case HvrVoiceIntentKind.OpenFilePicker:
                    PickVideoAndLaunchPlayer();
                    break;
                case HvrVoiceIntentKind.BrowserBack:
                    _embeddedBrowser?.GoBackInBrowser();
                    ConfirmVoiceAction(transcript, HvrIconKind.Back, "网页后退", "已返回上一页");
                    break;
                case HvrVoiceIntentKind.BrowserForward:
                    _embeddedBrowser?.GoForwardInBrowser();
                    ConfirmVoiceAction(transcript, HvrIconKind.Forward, "网页前进", "已前进一页");
                    break;
                case HvrVoiceIntentKind.BrowserReload:
                    _embeddedBrowser?.ReloadBrowser();
                    ConfirmVoiceAction(transcript, HvrIconKind.Reload, "正在刷新网页", "正在刷新");
                    break;
                case HvrVoiceIntentKind.ScrollTop:
                    _embeddedBrowser?.ScrollWebPageToTop();
                    ConfirmVoiceAction(transcript, HvrIconKind.ChevronDown, "已回到网页顶部", string.Empty);
                    break;
                case HvrVoiceIntentKind.ScrollDown:
                    _embeddedBrowser?.ScrollWebPage(-420);
                    ConfirmVoiceAction(transcript, HvrIconKind.ChevronDown, "向下滚动", string.Empty);
                    break;
                case HvrVoiceIntentKind.ScrollUp:
                    _embeddedBrowser?.ScrollWebPage(+420);
                    ConfirmVoiceAction(transcript, HvrIconKind.ChevronDown, "向上滚动", string.Empty);
                    break;
                case HvrVoiceIntentKind.Vio6DofOn:
                case HvrVoiceIntentKind.Vio6DofOff:
                    SetStereoVio6Dof(intent.Kind == HvrVoiceIntentKind.Vio6DofOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Recenter, intent.Kind == HvrVoiceIntentKind.Vio6DofOn ? "6DoF VIO：开" : "纯 3DoF IMU", intent.Kind == HvrVoiceIntentKind.Vio6DofOn ? "已开启6DoF" : "已切为3DoF");
                    break;
                case HvrVoiceIntentKind.DiagnosticsOn:
                case HvrVoiceIntentKind.DiagnosticsOff:
                    FindObjectOfType<HvrDiagnosticsHud>(true)?.SetHudVisible(intent.Kind == HvrVoiceIntentKind.DiagnosticsOn);
                    ConfirmVoiceAction(transcript, HvrIconKind.Sliders, intent.Kind == HvrVoiceIntentKind.DiagnosticsOn ? "帧率诊断：开" : "帧率诊断：关", string.Empty);
                    break;
                case HvrVoiceIntentKind.ExitVrSystem:
                    RequestExitDesktop();
                    break;
                default:
                    if (!string.IsNullOrWhiteSpace(intent.CleanText))
                    {
                        DispatchAiAssistantQuery(intent.CleanText, HvrAiVisualSource.None);
                    }
                    break;
            }
        }

        /// <summary>
        /// 双轨语音反馈：
        /// - 默认沉浸静默风：清脆极轻“哒”声 + 眼前极简磨砂数值胶囊（含可点击撤销），绝不压低电影声音！
        /// - 可选语音播报风：在设置中切换后，播报晓晓柔和语音确认。
        /// </summary>
        private void ConfirmVoiceAction(
            string recognizedTranscript,
            HvrIconKind icon,
            string visualSummary,
            string spokenSummary,
            float? numeric01 = null,
            Action undoAction = null,
            bool openFineTuneWindow = false)
        {
            if (undoAction != null)
            {
                _voiceUndo.Record(visualSummary, undoAction);
            }

            if (!string.IsNullOrWhiteSpace(visualSummary))
            {
                _lastSystemNotice = visualSummary.Trim();
            }

            _voiceHud?.ShowSilentControlFeedback(icon, visualSummary, numeric01, undoAction, openFineTuneWindow ? 4.5f : 2.8f);

            if (HvrUiPreferences.IsImmersiveSilentVoice)
            {
                HvrUiAudioFeedback.PlaySilentVoiceAck();
            }
            else if (!string.IsNullOrWhiteSpace(spokenSummary))
            {
                _voiceService?.SpeakQuickFeedbackAsync(spokenSummary);
            }

            // 同步本地 <1ms 操作写入 AI 多轮上下文，并对连续参数类调节自动开启 5 秒免唤醒微调窗！
            _voiceService?.RecordLocalActionContext(visualSummary, openFineTuneWindow);
        }

    }
}
