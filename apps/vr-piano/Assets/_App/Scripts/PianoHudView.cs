using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// 动感空间暗色玻璃 HUD：
    /// - 判定文字弹性缩放弹出（PERFECT / GOOD / 连击爆发）
    /// - 顶部歌曲实时发光进度条与连击 Fever 边框染色
    /// - 底部延音踏板发光指示与全快捷键提示
    /// </summary>
    public sealed class PianoHudView : MonoBehaviour
    {
        private Text _headerText;
        private Text _judgeText;
        private RectTransform _judgeRt;
        private Text _statsText;
        private Text _keysText;
        private Text _helpText;
        private Image _topAccentBar;
        private RectTransform _progressFillRt;
        private Image _progressFillImg;
        private Image _sustainPillImg;
        private Text _sustainPillText;
        private float _judgePunch;
        private float _accentPulse;
        private Color _accentColor = new Color(0.24f, 0.84f, 1.0f, 0.92f);
        private readonly StringBuilder _sb = new StringBuilder(128);

        public void BuildHud(Transform stageParent)
        {
            if (transform.Find("HudCanvas") != null) return;

            transform.SetParent(stageParent, false);
            // 悬于宽幅瀑布流上方正中，略高于瀑布流顶点避免音符遮挡
            transform.localPosition = new Vector3(0f, 0.86f, 0.44f);
            transform.localRotation = Quaternion.Euler(11f, 0f, 0f);

            var canvasGo = new GameObject("HudCanvas");
            canvasGo.transform.SetParent(transform, false);
            canvasGo.transform.localScale = Vector3.one * 0.00095f;

            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            RectTransform rootRt = canvasGo.GetComponent<RectTransform>();
            rootRt.sizeDelta = new Vector2(960f, 250f);

            // 深空半透明底板
            Image bg = canvasGo.AddComponent<Image>();
            bg.color = new Color(0.035f, 0.055f, 0.11f, 0.82f);

            // 顶部脉冲光边条
            var accentGo = new GameObject("TopAccentBar");
            accentGo.transform.SetParent(canvasGo.transform, false);
            RectTransform accentRt = accentGo.AddComponent<RectTransform>();
            accentRt.anchoredPosition = new Vector2(0f, 122f);
            accentRt.sizeDelta = new Vector2(960f, 6f);
            _topAccentBar = accentGo.AddComponent<Image>();
            _topAccentBar.color = _accentColor;

            // 歌曲进度轨道 + 填充条
            var progBg = new GameObject("ProgressBg");
            progBg.transform.SetParent(canvasGo.transform, false);
            RectTransform progBgRt = progBg.AddComponent<RectTransform>();
            progBgRt.anchoredPosition = new Vector2(0f, 113f);
            progBgRt.sizeDelta = new Vector2(920f, 5f);
            Image progBgImg = progBg.AddComponent<Image>();
            progBgImg.color = new Color(1f, 1f, 1f, 0.12f);

            var progFill = new GameObject("ProgressFill");
            progFill.transform.SetParent(progBg.transform, false);
            _progressFillRt = progFill.AddComponent<RectTransform>();
            _progressFillRt.anchorMin = new Vector2(0f, 0f);
            _progressFillRt.anchorMax = new Vector2(0f, 1f);
            _progressFillRt.offsetMin = Vector2.zero;
            _progressFillRt.offsetMax = Vector2.zero;
            _progressFillImg = progFill.AddComponent<Image>();
            _progressFillImg.color = new Color(0.28f, 0.94f, 0.72f, 0.95f);

            Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
                        ?? Resources.GetBuiltinResource<Font>("Arial.ttf");

            _headerText = CreateText(canvasGo.transform, font, "HeaderText", new Vector2(0f, 82f), new Vector2(900f, 42f), 28, FontStyle.Bold, new Color(0.94f, 0.97f, 1.0f));
            _judgeText = CreateText(canvasGo.transform, font, "JudgeText", new Vector2(0f, 30f), new Vector2(900f, 52f), 38, FontStyle.Bold, new Color(1.0f, 0.86f, 0.28f));
            _judgeRt = _judgeText.GetComponent<RectTransform>();
            _statsText = CreateText(canvasGo.transform, font, "StatsText", new Vector2(-50f, -20f), new Vector2(780f, 34f), 22, FontStyle.Normal, new Color(0.76f, 0.89f, 1.0f));

            // 右下角独立发光「延音踏板」胶囊
            var susGo = new GameObject("SustainPill");
            susGo.transform.SetParent(canvasGo.transform, false);
            RectTransform susRt = susGo.AddComponent<RectTransform>();
            susRt.anchoredPosition = new Vector2(390f, -20f);
            susRt.sizeDelta = new Vector2(124f, 32f);
            _sustainPillImg = susGo.AddComponent<Image>();
            _sustainPillImg.color = new Color(1f, 1f, 1f, 0.10f);
            _sustainPillText = CreateText(susGo.transform, font, "SustainText", Vector2.zero, new Vector2(120f, 28f), 17, FontStyle.Bold, new Color(0.72f, 0.78f, 0.88f));
            _sustainPillText.text = "延音 关";

            _keysText = CreateText(canvasGo.transform, font, "KeysText", new Vector2(0f, -60f), new Vector2(900f, 34f), 22, FontStyle.Bold, new Color(0.45f, 0.96f, 0.82f));
            _helpText = CreateText(canvasGo.transform, font, "HelpText", new Vector2(0f, -98f), new Vector2(920f, 30f), 17, FontStyle.Normal, new Color(0.62f, 0.70f, 0.84f));
            _helpText.text = "Enter 开始 | ←/→ 切歌 | Tab 模式 | [/] 调倍速 | F8 伴奏乐队 | K 换键位 | Space 延音 | F9 演示 | Home 回主页";
        }

        public void PulseImpact(Color color, float strength = 1.0f)
        {
            _judgePunch = Mathf.Clamp(Mathf.Max(_judgePunch, strength), 0f, 1.4f);
            _accentPulse = Mathf.Clamp01(Mathf.Max(_accentPulse, strength));
            _accentColor = color;
        }

        public void Refresh(
            PianoWaterfallEngine waterfall,
            PianoKeyboardInput input,
            IReadOnlyCollection<int> activeMidiNotes,
            bool backingBandEnabled = true)
        {
            if (_headerText == null || waterfall == null || input == null) return;

            float dt = Time.deltaTime;
            _judgePunch = Mathf.MoveTowards(_judgePunch, 0f, dt * 4.2f);
            _accentPulse = Mathf.MoveTowards(_accentPulse, 0f, dt * 3.0f);

            if (_judgeRt != null)
            {
                float s = 1f + _judgePunch * 0.24f;
                _judgeRt.localScale = new Vector3(s, s, 1f);
            }

            if (_topAccentBar != null)
            {
                Color feverBase = waterfall.Combo >= 20
                    ? new Color(1.0f, 0.78f, 0.22f, 0.95f)
                    : (waterfall.Combo >= 8
                        ? new Color(0.28f, 0.96f, 0.68f, 0.92f)
                        : new Color(0.24f, 0.82f, 1.0f, 0.88f));
                _topAccentBar.color = Color.Lerp(feverBase, Color.Lerp(_accentColor, Color.white, 0.45f), _accentPulse);
            }

            PianoSong song = waterfall.CurrentSong;
            if (_progressFillRt != null && song != null)
            {
                float progress = song.TotalDurationSec > 0.1f
                    ? Mathf.Clamp01(waterfall.SongTime / song.TotalDurationSec)
                    : 0f;
                _progressFillRt.anchorMax = new Vector2(progress, 1f);
                if (_progressFillImg != null)
                {
                    _progressFillImg.color = Color.Lerp(new Color(0.22f, 0.84f, 1.0f, 0.92f), new Color(1.0f, 0.82f, 0.26f, 0.95f), progress);
                }
            }

            string modeLabel = waterfall.Mode == PianoPlayMode.FreePlay
                ? "自由演奏"
                : (waterfall.Mode == PianoPlayMode.WaitPractice ? "练琴等待" : "节奏打歌");
            string songTitle = song != null ? $"{song.Title} ({song.Difficulty})" : "-";

            string backingStr = backingBandEnabled ? "伴奏:开(F8)" : "伴奏:关(F8)";
            _headerText.text = $"[{modeLabel}]  {songTitle}   |   倍速 {waterfall.SpeedMultiplier:0.0}x ([/])   |   {backingStr}";
            _judgeText.text = waterfall.LastJudgement;
            _judgeText.color = waterfall.LastJudgementColor;

            string layoutShort = input.LayoutMode == PianoKeyLayoutMode.ThreeRowWhite ? "三排白键(Shift黑键)" : "DAW黑白键";
            _statsText.text = $"得分 {waterfall.Score}  |  连击 {waterfall.Combo} (最高 {waterfall.MaxCombo})  |  准确率 {waterfall.AccuracyPercent:F0}%  |  {layoutShort}";

            if (_sustainPillImg != null && _sustainPillText != null)
            {
                bool sus = input.SustainHeld;
                _sustainPillImg.color = sus ? new Color(1.0f, 0.78f, 0.22f, 0.92f) : new Color(1f, 1f, 1f, 0.10f);
                _sustainPillText.color = sus ? new Color(0.08f, 0.08f, 0.10f, 1f) : new Color(0.72f, 0.78f, 0.88f, 1f);
                _sustainPillText.text = sus ? "延音 开" : "延音 关";
            }

            _sb.Clear();
            _sb.Append("当前按键：");
            if (activeMidiNotes == null || activeMidiNotes.Count == 0)
            {
                _sb.Append(input.LayoutMode == PianoKeyLayoutMode.ThreeRowWhite
                    ? "（Z-M 低音 / A-J 中音 / Q-U 高音 · 按住 Shift 弹黑键）"
                    : "（Z-M+SDGHJ 低音 / Q-P+23567 高音）");
            }
            else
            {
                bool first = true;
                foreach (int m in activeMidiNotes)
                {
                    if (!first) _sb.Append("  ");
                    _sb.Append(PianoKeyboardInput.MidiToNoteName(m));
                    first = false;
                }
            }
            _keysText.text = _sb.ToString();
        }

        private static Text CreateText(
            Transform parent,
            Font font,
            string name,
            Vector2 anchoredPos,
            Vector2 size,
            int fontSize,
            FontStyle style,
            Color color)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            Text text = go.AddComponent<Text>();
            text.font = font;
            text.fontSize = fontSize;
            text.fontStyle = style;
            text.alignment = TextAnchor.MiddleCenter;
            text.color = color;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            return text;
        }
    }
}
