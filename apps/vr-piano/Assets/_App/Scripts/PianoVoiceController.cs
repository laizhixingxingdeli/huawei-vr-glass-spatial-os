using System;
using System.Globalization;
using System.Text.RegularExpressions;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using UnityEngine;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// 空间钢琴伴随式语音助手桥接器：
    /// - 复用全系统共享 HvrVoiceAssistantService + HvrVoiceFloatingHud（免唤醒常驻 + F2 / 鼠标侧键 4 / 手柄 B·Y 触发）
    /// - 毫秒级本地直控钢琴操作：切歌（如「起风了」「卡农」）、调倍速（「0.8倍 / 慢一点 / 快一点 / 原速」）、
    ///   开关伴奏乐队、切换自由/打歌/练琴模式、开始/暂停、自动演示、切换键位、重居中、回主页
    /// - 其余自然语言问题自动路由至云端语音 AI，并在聆听/播报时自动轻柔压低钢琴与伴奏音量。
    /// </summary>
    public sealed class PianoVoiceController : MonoBehaviour
    {
        private static readonly Regex SpeedNumberRegex = new Regex(@"([01](?:\.\d)?)\s*(?:倍|x|倍速)", RegexOptions.IgnoreCase);

        private AppController _app;
        private IHvrInputService _input;
        private HvrVoiceAssistantService _voiceService;
        private HvrVoiceFloatingHud _voiceHud;
        private float _basePianoGain = 0.42f;
        private float _baseBackingGain = 0.28f;

        public HvrVoiceAssistantService VoiceService => _voiceService;

        public void Initialize(AppController app)
        {
            _app = app;
            HvrServiceRegistry.TryResolve(out _input);

            if (_app.Synth != null) _basePianoGain = _app.Synth.MasterGain;
            if (_app.BackingBand != null) _baseBackingGain = _app.BackingBand.MasterGain;

            _voiceService = HvrVoiceAssistantService.EnsureInstalled(transform);
            _voiceService.OnTranscriptReady += HandleTranscriptReady;
            _voiceService.OnAiResponseReady += HandleAiResponseReady;
            _voiceService.OnAudioDuckingChanged += HandleAudioDuckingChanged;

            _voiceHud = HvrVoiceFloatingHud.EnsureInstalled(transform, _voiceService);
        }

        private void OnDestroy()
        {
            if (_voiceService != null)
            {
                _voiceService.OnTranscriptReady -= HandleTranscriptReady;
                _voiceService.OnAiResponseReady -= HandleAiResponseReady;
                _voiceService.OnAudioDuckingChanged -= HandleAudioDuckingChanged;
            }
        }

        private void Update()
        {
            if (_voiceService == null) return;

            bool triggerDown = Input.GetKeyDown(KeyCode.F2) || (_input != null && _input.VoiceTriggerDown);
            if (triggerDown)
            {
                _voiceService.ToggleListening();
            }
        }

        private void HandleAudioDuckingChanged(float duckRatio)
        {
            float scale = Mathf.Clamp(duckRatio, 0.15f, 1.0f);
            if (_app?.Synth != null) _app.Synth.MasterGain = _basePianoGain * scale;
            if (_app?.BackingBand != null) _app.BackingBand.MasterGain = _baseBackingGain * scale;
        }

        private void HandleAiResponseReady(HvrAiAssistantResponse resp)
        {
            if (resp == null || string.IsNullOrWhiteSpace(resp.reply_text)) return;
            _voiceHud?.ShowSilentControlFeedback(
                HvrIconKind.Sparkles,
                HvrGlassTheme.Truncate(resp.reply_text, 44),
                null, null, 4.5f);
        }

        private void HandleTranscriptReady(string transcript, float latencyMs)
        {
            if (string.IsNullOrWhiteSpace(transcript) || _app == null) return;

            string text = transcript.Trim();
            if (TryHandlePianoLocalCommand(text))
            {
                return;
            }

            // 通用本地意图（退下/重居中/退出）
            HvrVoiceIntent intent = HvrVoiceIntentParser.Parse(text);
            switch (intent.Kind)
            {
                case HvrVoiceIntentKind.DismissAssistant:
                    _voiceService?.DismissAssistantQuietly();
                    _voiceHud?.HideImmediate();
                    HvrUiAudioFeedback.PlaySilentVoiceAck();
                    return;
                case HvrVoiceIntentKind.Recenter:
                    _app.RecenterStageToHead();
                    ShowAck(HvrIconKind.Recenter, "已重居中钢琴舞台");
                    return;
                case HvrVoiceIntentKind.ReturnHome:
                    ShowAck(HvrIconKind.Home, "正在返回空间主页");
                    Application.Quit();
                    return;
            }

            // 其余自由问答自动转云端语音 AI 助手
            var ctx = new HvrAiAppContext
            {
                app = "vr-piano",
                active_view = "piano",
                current_title = _app.Waterfall?.CurrentSong?.Title ?? "HVR 空间钢琴",
                is_playing = _app.Waterfall != null && _app.Waterfall.IsPlaying
            };
            _voiceService?.AskAiAssistant(text, HvrAiVisualSource.None, null, ctx);
        }

        public bool TryHandlePianoLocalCommand(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || _app == null) return false;
            PianoWaterfallEngine wf = _app.Waterfall;
            PianoBackingBand band = _app.BackingBand;
            PianoKeyboardInput kb = _app.KeyboardInput;

            // 1. 精确倍速（例如「0.8倍」「1.2倍速」「原速」）
            Match m = SpeedNumberRegex.Match(text);
            if (m.Success && float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float targetSpd))
            {
                wf?.SetSpeed(targetSpd);
                ShowAck(HvrIconKind.Sliders, $"已调至 {wf.SpeedMultiplier:0.0}x 倍速");
                return true;
            }
            if (ContainsAny(text, "原速", "正常速度", "恢复速度"))
            {
                wf?.SetSpeed(1.0f);
                ShowAck(HvrIconKind.Sliders, "已恢复 1.0x 原速");
                return true;
            }
            if (ContainsAny(text, "慢一点", "减速", "调慢", "放慢", "太快了"))
            {
                wf?.AdjustSpeed(-0.1f);
                ShowAck(HvrIconKind.Sliders, $"已减速至 {wf.SpeedMultiplier:0.0}x");
                return true;
            }
            if (ContainsAny(text, "快一点", "加速", "调快", "太慢了"))
            {
                wf?.AdjustSpeed(0.1f);
                ShowAck(HvrIconKind.Sliders, $"已加速至 {wf.SpeedMultiplier:0.0}x");
                return true;
            }

            // 2. 伴奏乐队开关
            if (ContainsAny(text, "关伴奏", "关闭伴奏", "不要伴奏", "只要钢琴", "纯钢琴"))
            {
                band?.SetEnabled(false);
                ShowAck(HvrIconKind.VolumeMute, "伴奏乐队：已关闭（纯钢琴）");
                return true;
            }
            if (ContainsAny(text, "开伴奏", "打开伴奏", "开启伴奏", "加伴奏", "要伴奏"))
            {
                band?.SetEnabled(true);
                ShowAck(HvrIconKind.Volume, "伴奏乐队：已开启");
                return true;
            }

            // 3. 曲目点歌
            if (wf != null)
            {
                if (TrySelectSongByKeyword(wf, text, "起风了", "qifengle")) return true;
                if (TrySelectSongByKeyword(wf, text, "小星星", "twinkle")) return true;
                if (TrySelectSongByKeyword(wf, text, "欢乐颂", "ode_to_joy")) return true;
                if (TrySelectSongByKeyword(wf, text, "卡农", "canon")) return true;
                if (TrySelectSongByKeyword(wf, text, "千与千寻", "spirited_away") ||
                    TrySelectSongByKeyword(wf, text, "永远同在", "spirited_away")) return true;
                if (TrySelectSongByKeyword(wf, text, "梦中的婚礼", "mariage")) return true;

                if (ContainsAny(text, "下一首", "换一首", "切歌"))
                {
                    wf.SelectSong(wf.SongIndex + 1, autoStart: wf.IsPlaying);
                    ShowAck(HvrIconKind.Next, $"已切换：{wf.CurrentSong?.Title}");
                    return true;
                }
                if (ContainsAny(text, "上一首"))
                {
                    wf.SelectSong(wf.SongIndex - 1, autoStart: wf.IsPlaying);
                    ShowAck(HvrIconKind.Prev, $"已切换：{wf.CurrentSong?.Title}");
                    return true;
                }
                if (ContainsAny(text, "演示", "自动弹", "示范"))
                {
                    wf.ToggleAutoDemo();
                    ShowAck(HvrIconKind.Sparkles, wf.AutoDemo ? "自动演示：开" : "自动演示：关");
                    return true;
                }
                if (ContainsAny(text, "自由模式", "自由演奏"))
                {
                    wf.SetMode(PianoPlayMode.FreePlay);
                    ShowAck(HvrIconKind.Play, "已切换：自由演奏模式");
                    return true;
                }
                if (ContainsAny(text, "练琴", "等待模式"))
                {
                    wf.SetMode(PianoPlayMode.WaitPractice);
                    ShowAck(HvrIconKind.Play, "已切换：练琴等待模式");
                    return true;
                }
                if (ContainsAny(text, "打歌", "节奏模式"))
                {
                    wf.SetMode(PianoPlayMode.RhythmGame);
                    ShowAck(HvrIconKind.Play, "已切换：节奏打歌模式");
                    return true;
                }
                if (ContainsAny(text, "开始", "播放", "继续"))
                {
                    if (!wf.IsPlaying) wf.TogglePlayPause();
                    ShowAck(HvrIconKind.Play, "开始演奏");
                    return true;
                }
                if (ContainsAny(text, "暂停", "停止"))
                {
                    if (wf.IsPlaying) wf.TogglePlayPause();
                    ShowAck(HvrIconKind.Pause, "已暂停");
                    return true;
                }
            }

            // 4. 键位切换
            if (ContainsAny(text, "切换键位", "换键位", "三排白键", "黑白键"))
            {
                kb?.ToggleLayoutMode();
                ShowAck(HvrIconKind.Keyboard, PianoKeyboardInput.GetLayoutDisplayName(kb.LayoutMode));
                return true;
            }

            return false;
        }

        private bool TrySelectSongByKeyword(PianoWaterfallEngine wf, string text, string keyword, string songId)
        {
            if (text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) return false;
            var all = PianoSongLibrary.GetAllSongs();
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].Id, songId, StringComparison.OrdinalIgnoreCase))
                {
                    wf.SelectSong(i, autoStart: true);
                    ShowAck(HvrIconKind.Play, $"已点播：{all[i].Title}");
                    return true;
                }
            }
            return false;
        }

        private void ShowAck(HvrIconKind icon, string message)
        {
            HvrUiAudioFeedback.PlaySilentVoiceAck();
            _voiceHud?.ShowSilentControlFeedback(icon, message, null, null, 2.8f);
        }

        private static bool ContainsAny(string text, params string[] keywords)
        {
            for (int i = 0; i < keywords.Length; i++)
            {
                if (text.IndexOf(keywords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }
    }
}
