using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace HvrApps.VrPiano
{
    /// <summary>
    /// 悬浮于瀑布流幕布上方的暗色磨砂玻璃 HUD：显示曲目、模式、得分连击、实时按键与快捷键速查。
    /// </summary>
    public sealed class PianoHudView : MonoBehaviour
    {
        private Text _headerText;
        private Text _judgeText;
        private Text _statsText;
        private Text _keysText;
        private Text _helpText;
        private readonly StringBuilder _sb = new StringBuilder(128);

        public void BuildHud(Transform stageParent)
        {
            if (transform.Find("HudCanvas") != null) return;

            transform.SetParent(stageParent, false);
            // 位于瀑布流上方舒适视野（约眼平线上方 +14°），无需抬头即可清晰阅读
            transform.localPosition = new Vector3(0f, 0.72f, 0.42f);
            transform.localRotation = Quaternion.Euler(10f, 0f, 0f);

            var canvasGo = new GameObject("HudCanvas");
            canvasGo.transform.SetParent(transform, false);
            canvasGo.transform.localScale = Vector3.one * 0.00086f;

            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            RectTransform rootRt = canvasGo.GetComponent<RectTransform>();
            rootRt.sizeDelta = new Vector2(860f, 240f);

            // 半透明深空底板
            Image bg = canvasGo.AddComponent<Image>();
            bg.color = new Color(0.04f, 0.06f, 0.11f, 0.80f);

            Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
                        ?? Resources.GetBuiltinResource<Font>("Arial.ttf");

            _headerText = CreateText(canvasGo.transform, font, "HeaderText", new Vector2(0f, 84f), new Vector2(820f, 44f), 28, FontStyle.Bold, new Color(0.92f, 0.96f, 1.0f));
            _judgeText = CreateText(canvasGo.transform, font, "JudgeText", new Vector2(0f, 32f), new Vector2(820f, 48f), 34, FontStyle.Bold, new Color(1.0f, 0.86f, 0.28f));
            _statsText = CreateText(canvasGo.transform, font, "StatsText", new Vector2(0f, -18f), new Vector2(820f, 36f), 22, FontStyle.Normal, new Color(0.75f, 0.88f, 1.0f));
            _keysText = CreateText(canvasGo.transform, font, "KeysText", new Vector2(0f, -58f), new Vector2(820f, 34f), 22, FontStyle.Bold, new Color(0.45f, 0.95f, 0.82f));
            _helpText = CreateText(canvasGo.transform, font, "HelpText", new Vector2(0f, -96f), new Vector2(820f, 32f), 17, FontStyle.Normal, new Color(0.60f, 0.68f, 0.82f));

            _helpText.text = "Enter 开始/暂停 | ←/→ 切歌 | Tab 模式 | Space 延音 | -/= 八度 | [/] 变速 | F9 演示 | F5 重居中 | Home/Esc 回主页";
        }

        public void Refresh(
            PianoWaterfallEngine waterfall,
            PianoKeyboardInput input,
            IReadOnlyCollection<int> activeMidiNotes)
        {
            if (_headerText == null || waterfall == null || input == null) return;

            string modeLabel = waterfall.Mode == PianoPlayMode.FreePlay
                ? "自由演奏"
                : (waterfall.Mode == PianoPlayMode.WaitPractice ? "练琴等待" : "节奏打歌");
            PianoSong song = waterfall.CurrentSong;
            string songTitle = song != null ? $"{song.Title} ({song.Difficulty})" : "-";

            _headerText.text = $"[{modeLabel}]  {songTitle}   |   速度 {waterfall.SpeedMultiplier:0.0}x";
            _judgeText.text = waterfall.LastJudgement;
            _judgeText.color = waterfall.LastJudgementColor;

            string sustain = input.SustainHeld ? "延音:开" : "延音:关";
            string oct = input.OctaveShift == 0 ? "标准(C4-C6)" : (input.OctaveShift > 0 ? "高八度(C5-C7)" : "低八度(C3-C5)");
            _statsText.text = $"得分 {waterfall.Score}   |   连击 {waterfall.Combo} (最高 {waterfall.MaxCombo})   |   准确率 {waterfall.AccuracyPercent:F0}%   |   {oct}   |   {sustain}";

            _sb.Clear();
            _sb.Append("当前按键：");
            if (activeMidiNotes == null || activeMidiNotes.Count == 0)
            {
                _sb.Append("（请用机械键盘 Z-M / Q-I 弹奏）");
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
