using System;
using System.IO;
using HvrGlass.Player.Media;
using HvrGlass.Player.Playback;
using HvrGlass.Player.Projection;
using HvrGlass.Player.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;


namespace HvrGlass.Player
{
    public sealed partial class HvrCinemaPlayerController
    {
        private void HandleVoiceStateChanged(HvrVoiceServiceState state, string msg)
        {
            _controlBar?.RefreshAllControls();
        }

        private void SetPlaybackSpeedClosest(float targetSpeed)
        {
            int bestIdx = 2;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < PlaybackSpeedSteps.Length; i++)
            {
                float d = Mathf.Abs(PlaybackSpeedSteps[i] - targetSpeed);
                if (d < bestDiff)
                {
                    bestDiff = d;
                    bestIdx = i;
                }
            }
            _speedIndex = bestIdx;
            ApplyPlaybackSpeedIndex();
        }

        private void ApplyOptionalVoiceStereoHint(string hint)
        {
            if (string.IsNullOrEmpty(hint)) return;
            if (hint == "sbs") SetStereoModeManual(VrStereoMode.SideBySide);
            else if (hint == "tb") SetStereoModeManual(VrStereoMode.TopBottom);
            else if (hint == "mono") SetStereoModeManual(VrStereoMode.Mono);
        }

        private void HandleVoiceTranscriptReady(string transcript, float latencyMs)
        {
            _controlBar?.RefreshAllControls();

            // 双层混合路由：画面外语字幕翻译 / 剧情问答 / 透视桌面识物 / 复合控机 -> 走云端大模型 + 多模态视觉 + 眼镜扬声器语音播报
            if (HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    transcript,
                    browserOpen: false,
                    _passthroughMode,
                    out HvrVoiceIntent intent,
                    out HvrAiVisualSource visualSource,
                    out string cleanedAiQuery))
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
                        if (enableLive)
                        {
                            _liveSubtitleOverlay?.SnapToSweetSpot(includePitch: true);
                            if (_subtitleOverlay != null && _subtitleOverlay.SubtitlesEnabled && !_subtitleEngine.HasSubtitles)
                            {
                                _subtitleOverlay.SetEnabled(false);
                            }
                        }
                        _voiceUndo.Record("AI 双语字幕", () => _voiceService?.SetLiveSubtitlesEnabled(prevLive));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            enableLive ? "AI 实时双语字幕 · 开" : "AI 实时双语字幕 · 关",
                            enableLive ? "已开启实时双语翻译字幕" : "已关闭实时双语字幕",
                            HvrIconKind.Sparkles, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.LiveSubtitlesPinOn:
                case HvrVoiceIntentKind.LiveSubtitlesPinOff:
                    {
                        bool pin = intent.Kind == HvrVoiceIntentKind.LiveSubtitlesPinOn;
                        if (pin && _voiceService != null && !_voiceService.IsLiveSubtitlesEnabled)
                        {
                            _voiceService.SetLiveSubtitlesEnabled(true);
                        }
                        _liveSubtitleOverlay?.SetPinned(pin);
                        ConfirmPlayerVoiceAction(
                            transcript,
                            pin ? "双语字幕常驻显示 · 开" : "双语字幕自动隐藏 · 开",
                            pin ? "已将双语字幕设为常驻显示" : "已取消字幕常驻",
                            HvrIconKind.Sparkles);
                    }
                    break;
                case HvrVoiceIntentKind.SkipIntro:
                    {
                        double prevSec = _backend != null ? _backend.CurrentTimeSeconds : 0.0;
                        SeekRelative(90.0);
                        _voiceUndo.Record("跳过片头", () => _backend?.SeekSeconds(prevSec));
                        ConfirmPlayerVoiceAction(transcript, "跳过片头 +90 秒", "已跳过片头", HvrIconKind.SeekFwd, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.UndoLastAction:
                    ExecuteVoiceUndo();
                    break;
                case HvrVoiceIntentKind.PassthroughFull:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        SetPassthroughMode(HvrPassthroughMode.FullStereo, suppressHudBanner: true);
                        _voiceUndo.Record("全景透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, "全景 3D 透视 · 开", "已开启全景实景透视", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.PassthroughDeskPortal:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        SetPassthroughMode(HvrPassthroughMode.DeskPortal, suppressHudBanner: true);
                        _voiceUndo.Record("桌面小窗透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, "桌面键鼠小窗 · 开", "已开启桌面键鼠小窗", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.PassthroughOff:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        SetPassthroughMode(HvrPassthroughMode.Off, suppressHudBanner: true);
                        _voiceUndo.Record("关闭透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, "实景透视 · 关", "已关闭实景透视", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.PassthroughCycle:
                    {
                        HvrPassthroughMode prev = _passthroughMode;
                        CyclePassthroughMode();
                        _voiceUndo.Record("切换透视", () => SetPassthroughMode(prev, true));
                        ConfirmPlayerVoiceAction(transcript, $"透视 · {HvrPassthroughRuntimeBridge.GetModeDisplayName(_passthroughMode)}", $"透视已切换为{HvrPassthroughRuntimeBridge.GetModeDisplayName(_passthroughMode)}", HvrIconKind.Passthrough, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.Pause:
                    if (_backend != null && _backend.IsPlaying) TogglePlayPause();
                    ConfirmPlayerVoiceAction(transcript, "已暂停", "已暂停", HvrIconKind.Pause);
                    break;
                case HvrVoiceIntentKind.Play:
                    if (_backend != null && !_backend.IsPlaying) TogglePlayPause();
                    ConfirmPlayerVoiceAction(transcript, "继续播放", "继续播放", HvrIconKind.Play);
                    break;
                case HvrVoiceIntentKind.TogglePlayPause:
                    TogglePlayPause();
                    ConfirmPlayerVoiceAction(transcript, _backend != null && _backend.IsPlaying ? "继续播放" : "已暂停", _backend != null && _backend.IsPlaying ? "继续播放" : "已暂停", _backend != null && _backend.IsPlaying ? HvrIconKind.Play : HvrIconKind.Pause);
                    break;
                case HvrVoiceIntentKind.NextVideo:
                    PlayNextVideo();
                    ConfirmPlayerVoiceAction(transcript, "下一部视频", "已切换下一部视频", HvrIconKind.Next);
                    break;
                case HvrVoiceIntentKind.PreviousVideo:
                    PlayPreviousVideo();
                    ConfirmPlayerVoiceAction(transcript, "上一部视频", "已切换上一部视频", HvrIconKind.Prev);
                    break;
                case HvrVoiceIntentKind.SeekForward:
                    {
                        float sec = intent.FloatArgument > 0f ? intent.FloatArgument : 15f;
                        double prevSec = _backend != null ? _backend.CurrentTimeSeconds : 0.0;
                        SeekRelative(sec);
                        _voiceUndo.Record($"快进 {sec:F0}s", () => _backend?.SeekSeconds(prevSec));
                        ConfirmPlayerVoiceAction(transcript, $"快进 +{sec:F0} 秒", $"已快进{sec:F0}秒", HvrIconKind.SeekFwd, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SeekBackward:
                    {
                        float sec = intent.FloatArgument > 0f ? intent.FloatArgument : 10f;
                        double prevSec = _backend != null ? _backend.CurrentTimeSeconds : 0.0;
                        SeekRelative(-sec);
                        _voiceUndo.Record($"快退 {sec:F0}s", () => _backend?.SeekSeconds(prevSec));
                        ConfirmPlayerVoiceAction(transcript, $"快退 -{sec:F0} 秒", $"已后退{sec:F0}秒", HvrIconKind.SeekBack, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SetSpeed:
                    {
                        int prevIdx = _speedIndex;
                        SetPlaybackSpeedClosest(intent.FloatArgument);
                        _voiceUndo.Record("倍速调节", () => { _speedIndex = prevIdx; ApplyPlaybackSpeedIndex(); });
                        ConfirmPlayerVoiceAction(transcript, $"倍速 · {PlaybackSpeedSteps[_speedIndex]:0.##}x", $"倍速已调至{PlaybackSpeedSteps[_speedIndex]:0.##}倍", HvrIconKind.Play, null, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.SetVolume:
                    {
                        float prevVol = _backend != null ? _backend.Volume : 0.85f;
                        int pct = Mathf.Clamp(Mathf.RoundToInt(intent.FloatArgument), 0, 100);
                        SetVolume(pct / 100f);
                        _voiceUndo.Record("音量", () => SetVolume(prevVol));
                        ConfirmPlayerVoiceAction(transcript, $"音量 {pct}%", $"音量已调至百分之{pct}", HvrIconKind.Volume, pct / 100f, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.VolumeUp:
                    {
                        float prevVol = _backend != null ? _backend.Volume : 0.85f;
                        AdjustVolume(+0.12f);
                        float nowVol = _backend != null ? _backend.Volume : 1f;
                        _voiceUndo.Record("调大音量", () => SetVolume(prevVol));
                        ConfirmPlayerVoiceAction(transcript, $"音量 {Mathf.RoundToInt(nowVol * 100f)}%", "音量已调大", HvrIconKind.Volume, nowVol, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.VolumeDown:
                    {
                        float prevVol = _backend != null ? _backend.Volume : 0.85f;
                        AdjustVolume(-0.12f);
                        float nowVol = _backend != null ? _backend.Volume : 0f;
                        _voiceUndo.Record("调小音量", () => SetVolume(prevVol));
                        ConfirmPlayerVoiceAction(transcript, $"音量 {Mathf.RoundToInt(nowVol * 100f)}%", "音量已调小", HvrIconKind.Volume, nowVol, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.Mute:
                    if (_backend != null && !_backend.IsMuted)
                    {
                        ToggleMute();
                        _voiceUndo.Record("静音", () => { if (_backend != null && _backend.IsMuted) ToggleMute(); });
                    }
                    ConfirmPlayerVoiceAction(transcript, "已静音", "已静音", HvrIconKind.VolumeMute, 0f, true);
                    break;
                case HvrVoiceIntentKind.Unmute:
                    if (_backend != null && _backend.IsMuted) ToggleMute();
                    ConfirmPlayerVoiceAction(transcript, "已恢复声音", "已恢复声音", HvrIconKind.Volume, _backend != null ? _backend.Volume : 0.85f);
                    break;
                case HvrVoiceIntentKind.SubtitlesOn:
                    if (!AreSubtitlesEnabled) ToggleSubtitles();
                    ConfirmPlayerVoiceAction(transcript, "字幕 · 开", "已开启字幕", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.SubtitlesOff:
                    if (AreSubtitlesEnabled) ToggleSubtitles();
                    ConfirmPlayerVoiceAction(transcript, "字幕 · 关", "已关闭字幕", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.AbLoopCycle:
                    CycleAbLoop();
                    ConfirmPlayerVoiceAction(transcript, $"A-B 循环 · {_playlist.AbLoopState}", "已推进片段循环标记", HvrIconKind.Reload);
                    break;
                case HvrVoiceIntentKind.AbLoopOff:
                    _playlist?.ClearAbLoop();
                    _controlBar?.RefreshAllControls();
                    ConfirmPlayerVoiceAction(transcript, "A-B 循环 · 关", "已取消片段循环", HvrIconKind.Reload);
                    break;
                case HvrVoiceIntentKind.AutofocusOn:
                    SetAutofocusExplicit(true);
                    _voiceUndo.Record("自动防斗鸡眼", () => SetAutofocusExplicit(false));
                    ConfirmPlayerVoiceAction(transcript, "自动防斗鸡眼 · 开", "已开启自动防斗鸡眼对焦", HvrIconKind.Recenter, null, true);
                    break;
                case HvrVoiceIntentKind.AutofocusOff:
                    SetAutofocusExplicit(false);
                    _voiceUndo.Record("关闭自动对焦", () => SetAutofocusExplicit(true));
                    ConfirmPlayerVoiceAction(transcript, "自动防斗鸡眼 · 关", "已关闭自动对焦", HvrIconKind.Recenter, null, true);
                    break;
                case HvrVoiceIntentKind.SingleEyeOn:
                    SetSingleEyeExplicit(true);
                    _voiceUndo.Record("防晕单眼", () => SetSingleEyeExplicit(false));
                    ConfirmPlayerVoiceAction(transcript, "防晕单眼 2D · 开", "已开启防晕单眼模式", HvrIconKind.Passthrough, null, true);
                    break;
                case HvrVoiceIntentKind.SingleEyeOff:
                    SetSingleEyeExplicit(false);
                    _voiceUndo.Record("双目3D", () => SetSingleEyeExplicit(true));
                    ConfirmPlayerVoiceAction(transcript, "双目 3D · 恢复", "已恢复双目立体模式", HvrIconKind.Cinema3D, null, true);
                    break;
                case HvrVoiceIntentKind.OpenTestPattern:
                    ActivateTestPattern();
                    ConfirmPlayerVoiceAction(transcript, "光学测试图", "已打开光学测试图", HvrIconKind.Recenter);
                    break;
                case HvrVoiceIntentKind.OpenMediaLibrary:
                    _controlBar?.OpenBrowserDrawerExplicit();
                    ConfirmPlayerVoiceAction(transcript, "已打开媒体片库", "已打开媒体库", HvrIconKind.Library);
                    break;
                case HvrVoiceIntentKind.CloseMediaLibrary:
                    _controlBar?.CloseDrawers();
                    ConfirmPlayerVoiceAction(transcript, "已收起媒体片库", "已关闭媒体库", HvrIconKind.Library);
                    break;
                case HvrVoiceIntentKind.OpenFilePicker:
                    _controlBar?.OpenBrowserDrawerExplicit();
                    ConfirmPlayerVoiceAction(transcript, "已打开 VR 空间选片库（免摘眼镜直选）", "已打开媒体片库", HvrIconKind.Library);
                    break;
                case HvrVoiceIntentKind.DiagnosticsOn:
                case HvrVoiceIntentKind.DiagnosticsOff:
                    {
                        bool showDiag = intent.Kind == HvrVoiceIntentKind.DiagnosticsOn;
                        HvrDiagnosticsHud diag = FindObjectOfType<HvrDiagnosticsHud>(true);
                        diag?.SetHudVisible(showDiag);
                        ConfirmPlayerVoiceAction(
                            transcript,
                            showDiag ? "90Hz 诊断面板 · 开" : "90Hz 诊断面板 · 关",
                            showDiag ? "已显示实时帧率诊断面板" : "已关闭诊断面板",
                            HvrIconKind.Settings);
                    }
                    break;
                case HvrVoiceIntentKind.Vio6DofOn:
                case HvrVoiceIntentKind.Vio6DofOff:
                    {
                        bool vioOn = intent.Kind == HvrVoiceIntentKind.Vio6DofOn;
                        HvrPassthroughRuntimeBridge.SetStereoVioEnabled(vioOn);
                        _voiceUndo.Record("追踪模式", () => HvrPassthroughRuntimeBridge.SetStereoVioEnabled(!vioOn));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            vioOn ? "Stereo-VIO 6DoF · 开" : "纯 3DoF 姿态模式",
                            vioOn ? "已开启六自由度空间追踪" : "已切换为纯三自由度模式",
                            HvrIconKind.Settings, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SetIpd:
                case HvrVoiceIntentKind.IpdUp:
                case HvrVoiceIntentKind.IpdDown:
                    {
                        float nextIpd = intent.Kind == HvrVoiceIntentKind.SetIpd
                            ? intent.FloatArgument
                            : (intent.Kind == HvrVoiceIntentKind.IpdUp ? 65.0f : 63.0f);
                        HvrPassthroughRuntimeBridge.SetIpdMillimeters(nextIpd);
                        ConfirmPlayerVoiceAction(transcript, $"瞳距 IPD · {nextIpd:F1} mm", $"瞳距已调至{nextIpd:F1}毫米", HvrIconKind.Sliders, Mathf.InverseLerp(56f, 72f, nextIpd), false, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.DistortionOn:
                case HvrVoiceIntentKind.DistortionOff:
                    {
                        bool distOn = intent.Kind == HvrVoiceIntentKind.DistortionOn;
                        HvrPassthroughRuntimeBridge.SetDistortion(distOn);
                        _voiceUndo.Record("光学畸变", () => HvrPassthroughRuntimeBridge.SetDistortion(!distOn));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            distOn ? "光学反畸变 · 开" : "直通锐利模式",
                            distOn ? "已开启光学反畸变" : "已切换为直通锐利模式",
                            HvrIconKind.Sliders, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.Projection2D:
                case HvrVoiceIntentKind.Projection180:
                case HvrVoiceIntentKind.Projection360:
                case HvrVoiceIntentKind.ProjectionFisheye:
                case HvrVoiceIntentKind.ProjectionEac:
                    {
                        VrProjectionMode prevP = _projectionRig != null ? _projectionRig.ProjectionMode : VrProjectionMode.Flat2D;
                        VrStereoMode prevS = _projectionRig != null ? _projectionRig.StereoMode : VrStereoMode.Mono;
                        VrProjectionMode targetP = intent.Kind == HvrVoiceIntentKind.Projection2D ? VrProjectionMode.Flat2D
                            : (intent.Kind == HvrVoiceIntentKind.Projection180 ? VrProjectionMode.Hemisphere180
                            : (intent.Kind == HvrVoiceIntentKind.Projection360 ? VrProjectionMode.Sphere360
                            : (intent.Kind == HvrVoiceIntentKind.ProjectionFisheye ? VrProjectionMode.Fisheye180 : VrProjectionMode.Eac360)));
                        SetProjectionModeManual(targetP);
                        ApplyOptionalVoiceStereoHint(intent.QueryArgument);
                        _voiceUndo.Record("切换投影格式", () => { SetProjectionModeManual(prevP); SetStereoModeManual(prevS); });
                        string shortP = VrVideoFormatGuess.FormatProjectionShort(targetP);
                        ConfirmPlayerVoiceAction(transcript, $"投影 · {shortP}", $"已切换为{shortP}投影", HvrIconKind.Cinema3D, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.StereoMono:
                case HvrVoiceIntentKind.StereoSbs:
                case HvrVoiceIntentKind.StereoTb:
                    {
                        VrStereoMode prevS = _projectionRig != null ? _projectionRig.StereoMode : VrStereoMode.Mono;
                        VrStereoMode nextS = intent.Kind == HvrVoiceIntentKind.StereoMono ? VrStereoMode.Mono
                            : (intent.Kind == HvrVoiceIntentKind.StereoSbs ? VrStereoMode.SideBySide : VrStereoMode.TopBottom);
                        SetStereoModeManual(nextS);
                        _voiceUndo.Record("切换立体格式", () => SetStereoModeManual(prevS));
                        string sName = VrVideoFormatGuess.FormatStereoShort(nextS);
                        ConfirmPlayerVoiceAction(transcript, $"立体 · {sName}", $"已切换为{sName}格式", HvrIconKind.Cinema3D, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SwapEyes:
                    ToggleSwapEyes();
                    _voiceUndo.Record("交换眼序", ToggleSwapEyes);
                    ConfirmPlayerVoiceAction(transcript, "已交换左右眼序", "已交换左右眼顺序", HvrIconKind.Reload, null, true);
                    break;
                case HvrVoiceIntentKind.LightsOut:
                    {
                        bool prevEnv = _projectionRig == null || _projectionRig.CinemaEnvironmentEnabled;
                        _projectionRig?.SetCinemaEnvironmentEnabled(false);
                        PersistCurrentSettings();
                        _voiceUndo.Record("影院熄灯", () => { _projectionRig?.SetCinemaEnvironmentEnabled(prevEnv); PersistCurrentSettings(); });
                        ConfirmPlayerVoiceAction(transcript, "影院熄灯 · 纯黑", "已开启影院熄灯", HvrIconKind.Moon, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.LightsOn:
                    {
                        bool prevEnv = _projectionRig != null && _projectionRig.CinemaEnvironmentEnabled;
                        _projectionRig?.SetCinemaEnvironmentEnabled(true);
                        PersistCurrentSettings();
                        _voiceUndo.Record("影院柔光", () => { _projectionRig?.SetCinemaEnvironmentEnabled(prevEnv); PersistCurrentSettings(); });
                        ConfirmPlayerVoiceAction(transcript, "柔和影院环境灯 · 开", "已打开环境灯", HvrIconKind.Sun, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.ScreenCloser:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                        {
                            var s = _projectionRig.ScreenSettings;
                            s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters - 0.60f, 1.5f, 8.0f);
                            _projectionRig.SetScreenSettings(s);
                            PersistCurrentSettings();
                            _voiceUndo.Record("巨幕距离", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"巨幕距离 · {s.ScreenDistanceMeters:F1}m", $"屏幕已拉近至{s.ScreenDistanceMeters:F1}米", HvrIconKind.Display, Mathf.InverseLerp(1.5f, 8.0f, s.ScreenDistanceMeters), true, openFineTuneWindow: true);
                        }
                        else
                        {
                            AdjustDomeZoom(+0.08f);
                            _voiceUndo.Record("视野缩放", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"视野缩放 · {_projectionRig.ScreenSettings.DomeZoom:F2}x", "已拉近视野", HvrIconKind.Display, null, true, openFineTuneWindow: true);
                        }
                    }
                    break;
                case HvrVoiceIntentKind.ScreenFarther:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        if (_projectionRig.ProjectionMode == VrProjectionMode.Flat2D)
                        {
                            var s = _projectionRig.ScreenSettings;
                            s.ScreenDistanceMeters = Mathf.Clamp(s.ScreenDistanceMeters + 0.60f, 1.5f, 8.0f);
                            _projectionRig.SetScreenSettings(s);
                            PersistCurrentSettings();
                            _voiceUndo.Record("巨幕距离", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"巨幕距离 · {s.ScreenDistanceMeters:F1}m", $"屏幕已推远至{s.ScreenDistanceMeters:F1}米", HvrIconKind.Display, Mathf.InverseLerp(1.5f, 8.0f, s.ScreenDistanceMeters), true, openFineTuneWindow: true);
                        }
                        else
                        {
                            AdjustDomeZoom(-0.08f);
                            _voiceUndo.Record("视野缩放", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); });
                            ConfirmPlayerVoiceAction(transcript, $"视野缩放 · {_projectionRig.ScreenSettings.DomeZoom:F2}x", "已推远视野", HvrIconKind.Display, null, true, openFineTuneWindow: true);
                        }
                    }
                    break;
                case HvrVoiceIntentKind.ScreenCycleSize:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        var s = _projectionRig.ScreenSettings;
                        s.ScreenWidthMeters = s.ScreenWidthMeters < 3.2f ? 3.8f : (s.ScreenWidthMeters < 4.6f ? 5.2f : 2.6f);
                        _projectionRig.SetScreenSettings(s);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("巨幕尺寸", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        ConfirmPlayerVoiceAction(transcript, $"巨幕宽度 · {s.ScreenWidthMeters:F1}m", $"巨幕宽度已调为{s.ScreenWidthMeters:F1}米", HvrIconKind.Display, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.HideHud:
                    _controlBar?.SetHudVisible(false, false);
                    ConfirmPlayerVoiceAction(transcript, "已隐藏控制栏", "已隐藏控制栏", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.ShowHud:
                    _controlBar?.SetHudVisible(true, true);
                    ConfirmPlayerVoiceAction(transcript, "已显示控制栏", "已显示控制栏", HvrIconKind.Check);
                    break;
                case HvrVoiceIntentKind.Recenter:
                    TriggerRecenter();
                    ConfirmPlayerVoiceAction(transcript, "已对齐当前视线", "屏幕已重居中", HvrIconKind.Recenter);
                    break;
                case HvrVoiceIntentKind.ReclinedModeOn:
                    {
                        bool prevRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
                        SetReclinedCeilingMode(true, suppressHudBanner: true);
                        _voiceUndo.Record("躺看模式", () => SetReclinedCeilingMode(prevRec, true));
                        ConfirmPlayerVoiceAction(transcript, "躺看天花板 · 开", "已开启躺看天花板模式", HvrIconKind.Recline, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.ReclinedModeOff:
                    {
                        bool prevRec = HvrPassthroughRuntimeBridge.IsReclinedMode;
                        SetReclinedCeilingMode(false, suppressHudBanner: true);
                        _voiceUndo.Record("坐姿模式", () => SetReclinedCeilingMode(prevRec, true));
                        ConfirmPlayerVoiceAction(transcript, "标准坐姿 · 恢复", "已恢复正常坐姿模式", HvrIconKind.Recline, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.SetDiopter:
                    {
                        float prevL = HvrPassthroughRuntimeBridge.LeftDiopterDeg;
                        float prevR = HvrPassthroughRuntimeBridge.RightDiopterDeg;
                        SetDiopterPrescription(intent.FloatArgument, intent.SecondaryFloatArgument, true, showOsd: false);
                        _voiceUndo.Record("近视配平", () => SetDiopterPrescription(prevL, prevR, true, false));
                        ConfirmPlayerVoiceAction(
                            transcript,
                            $"近视配平 L {HvrPassthroughRuntimeBridge.LeftDiopterDeg:F0}° / R {HvrPassthroughRuntimeBridge.RightDiopterDeg:F0}°",
                            $"近视配平已设为左眼{HvrPassthroughRuntimeBridge.LeftDiopterDeg:F0}度，右眼{HvrPassthroughRuntimeBridge.RightDiopterDeg:F0}度",
                            HvrIconKind.Sliders, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.OpenSettings:
                    _controlBar?.OpenControlCenterCategory(HvrSettingsCategory.DisplayComfort);
                    ConfirmPlayerVoiceAction(transcript, "已打开控制中心", "已打开画质与屏幕设置", HvrIconKind.Sliders);
                    break;
                case HvrVoiceIntentKind.OpenDriverCalibration:
                    _controlBar?.OpenControlCenterCategory(HvrSettingsCategory.HardwareCalibration);
                    ConfirmPlayerVoiceAction(transcript, "已打开硬件标定设置", "已打开硬件标定面板", HvrIconKind.Settings);
                    break;
                case HvrVoiceIntentKind.CloseSettings:
                    _controlBar?.CloseDrawers();
                    ConfirmPlayerVoiceAction(transcript, "已收起设置", "已关闭设置面板", HvrIconKind.Close);
                    break;
                case HvrVoiceIntentKind.ResetOptics:
                    _projectionRig?.ResetImageSettings();
                    _projectionRig?.ResetScreenSettings();
                    PersistCurrentSettings();
                    _controlBar?.RefreshAllControls();
                    ConfirmPlayerVoiceAction(transcript, "已重置影院画质参数", "已恢复默认影院画质", HvrIconKind.Reload);
                    break;
                case HvrVoiceIntentKind.SetBrightness:
                case HvrVoiceIntentKind.BrightnessUp:
                case HvrVoiceIntentKind.BrightnessDown:
                    if (_projectionRig != null)
                    {
                        var prevImg = _projectionRig.ImageSettings;
                        var img = _projectionRig.ImageSettings;
                        img.Brightness = intent.Kind == HvrVoiceIntentKind.SetBrightness
                            ? Mathf.Clamp(intent.FloatArgument - 1.0f, -0.45f, 0.45f)
                            : Mathf.Clamp(img.Brightness + (intent.Kind == HvrVoiceIntentKind.BrightnessUp ? +0.10f : -0.10f), -0.45f, 0.45f);
                        _projectionRig.SetImageSettings(img);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("亮度", () => { _projectionRig?.SetImageSettings(prevImg); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        int pct = Mathf.RoundToInt((1.0f + img.Brightness) * 100f);
                        ConfirmPlayerVoiceAction(transcript, $"亮度 {pct}%", $"亮度已调至百分之{pct}", HvrIconKind.Sun, Mathf.InverseLerp(-0.45f, 0.45f, img.Brightness), true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.SetSharpness:
                case HvrVoiceIntentKind.SharpnessUp:
                case HvrVoiceIntentKind.SharpnessDown:
                    if (_projectionRig != null)
                    {
                        var prevImg = _projectionRig.ImageSettings;
                        var img = _projectionRig.ImageSettings;
                        img.Sharpness = intent.Kind == HvrVoiceIntentKind.SetSharpness
                            ? Mathf.Clamp01(intent.FloatArgument)
                            : Mathf.Clamp01(img.Sharpness + (intent.Kind == HvrVoiceIntentKind.SharpnessUp ? +0.15f : -0.15f));
                        _projectionRig.SetImageSettings(img);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("锐化", () => { _projectionRig?.SetImageSettings(prevImg); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        int pct = Mathf.RoundToInt(img.Sharpness * 100f);
                        ConfirmPlayerVoiceAction(transcript, $"CAS 锐化 {pct}%", $"锐化已调至百分之{pct}", HvrIconKind.Sparkles, img.Sharpness, true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.SetRenderScale:
                case HvrVoiceIntentKind.RenderScaleUp:
                case HvrVoiceIntentKind.RenderScaleDown:
                    {
                        float curRs = _displayGovernor != null ? _displayGovernor.ActiveRenderScale : (_memoryStore != null ? _memoryStore.Global.EyeRenderScale : 1.80f);
                        float nextRs = intent.Kind == HvrVoiceIntentKind.SetRenderScale
                            ? intent.FloatArgument
                            : Mathf.Clamp(curRs + (intent.Kind == HvrVoiceIntentKind.RenderScaleUp ? +0.20f : -0.20f), 0.80f, 2.25f);
                        nextRs = Mathf.Clamp(Mathf.Round(nextRs * 20f) / 20f, 0.80f, 2.25f);
                        _displayGovernor?.SetRenderScale(nextRs);
                        SaveGlobalRenderScale(nextRs);
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("超采样率", () => { _displayGovernor?.SetRenderScale(curRs); SaveGlobalRenderScale(curRs); _controlBar?.RefreshAllControls(); });
                        int eyePx = Mathf.RoundToInt(1600f * nextRs);
                        ConfirmPlayerVoiceAction(
                            transcript,
                            $"超采样 {nextRs:F2}x ({eyePx}px)",
                            $"超采样率已调至{nextRs:F2}倍，单眼分辨率{eyePx}乘{eyePx}",
                            HvrIconKind.Sparkles, Mathf.InverseLerp(0.8f, 2.25f, nextRs), true, openFineTuneWindow: true);
                    }
                    break;
                case HvrVoiceIntentKind.ScreenFlat:
                case HvrVoiceIntentKind.ScreenCurved:
                    if (_projectionRig != null)
                    {
                        var prevScr = _projectionRig.ScreenSettings;
                        var s = _projectionRig.ScreenSettings;
                        s.ScreenCurvatureDeg = intent.Kind == HvrVoiceIntentKind.ScreenFlat ? 0f : 32f;
                        _projectionRig.SetScreenSettings(s);
                        PersistCurrentSettings();
                        _controlBar?.RefreshAllControls();
                        _voiceUndo.Record("屏幕曲率", () => { _projectionRig?.SetScreenSettings(prevScr); PersistCurrentSettings(); _controlBar?.RefreshAllControls(); });
                        ConfirmPlayerVoiceAction(
                            transcript,
                            s.ScreenCurvatureDeg < 1f ? "纯平影院巨幕" : "32° 曲面巨幕",
                            s.ScreenCurvatureDeg < 1f ? "已切换为平面巨幕" : "已切换为曲面巨幕",
                            HvrIconKind.Display, null, true);
                    }
                    break;
                case HvrVoiceIntentKind.WakeWordOn:
                    _voiceService?.SetAlwaysOnWakeEnabled(true);
                    ConfirmPlayerVoiceAction(transcript, "免按键唤醒 · 开", "已开启免按键语音唤醒", HvrIconKind.Mic);
                    break;
                case HvrVoiceIntentKind.WakeWordOff:
                    _voiceService?.SetAlwaysOnWakeEnabled(false);
                    ConfirmPlayerVoiceAction(transcript, "免按键唤醒 · 关", "已关闭免按键唤醒", HvrIconKind.Mic);
                    break;
                case HvrVoiceIntentKind.ReturnHome:
                    ReturnToVrHome();
                    break;
                case HvrVoiceIntentKind.OpenBilibiliHome:
                    RequestOpenBrowser("https://www.bilibili.com");
                    break;
                case HvrVoiceIntentKind.OpenYouTubeHome:
                    RequestOpenBrowser("https://www.youtube.com");
                    break;
                default:
                    if (!string.IsNullOrWhiteSpace(intent.CleanText))
                    {
                        DispatchAiAssistantQuery(intent.CleanText, HvrAiVisualSource.None);
                    }
                    break;
            }
        }

    }
}
