using System;
using System.Text.RegularExpressions;


namespace HvrGlass.Input
{
    public static partial class HvrVoiceIntentParser
    {
        public static float ParseDurationSecondsOrDefault(string text, float fallbackSec)
        {
            if (string.IsNullOrEmpty(text)) return fallbackSec;

            if (text.Contains("半分钟")) return 30f;
            if (text.Contains("一分半")) return 90f;

            bool isMinutes = text.Contains("分");
            Match digitMatch = Regex.Match(text, @"(\d+(?:\.\d+)?)");
            if (digitMatch.Success && float.TryParse(digitMatch.Groups[1].Value, out float num) && num > 0f)
            {
                return Math.Min(3600f, isMinutes ? num * 60f : num);
            }

            float cnVal = ParseSimpleChineseNumber(text);
            if (cnVal > 0f)
            {
                return Math.Min(3600f, isMinutes ? cnVal * 60f : cnVal);
            }

            return fallbackSec;
        }

        private static bool TryParseClickVideoCardIndex(string lower, out int oneBasedIndex)
        {
            oneBasedIndex = 0;
            if (string.IsNullOrEmpty(lower)) return false;

            Match m = Regex.Match(
                lower,
                @"(?:点开|点击|打开|播放|看|选|进入)?\s*第\s*([0-9一二两三四五六七八九十]{1,3})\s*(?:个|条|部|项)?\s*(?:视频|结果|作品|卡片|影片)?$");
            if (!m.Success)
            {
                m = Regex.Match(
                    lower,
                    @"(?:点开|点击|打开|播放|看|选)\s*第\s*([0-9一二两三四五六七八九十]{1,3})\s*(?:个|条|部|项)");
            }
            if (!m.Success) return false;

            // 必须带动词或“视频/结果/个”避免误拦截“第2集/第3分钟”
            if (lower.Contains("集") || lower.Contains("分钟") || lower.Contains("秒") || lower.Contains("步"))
            {
                return false;
            }
            if (!ContainsAny(lower, "点开", "点击", "打开", "播放", "视频", "结果", "个", "条", "部"))
            {
                return false;
            }

            string rawNum = m.Groups[1].Value;
            if (int.TryParse(rawNum, out int n) && n >= 1 && n <= 20)
            {
                oneBasedIndex = n;
                return true;
            }

            int cn = (int)Math.Round(ParseSimpleChineseNumber(rawNum));
            if (cn >= 1 && cn <= 20)
            {
                oneBasedIndex = cn;
                return true;
            }
            return false;
        }

        private static float ParseSimpleChineseNumber(string s)
        {
            if (s.Contains("九十")) return 90f;
            if (s.Contains("六十")) return 60f;
            if (s.Contains("五十")) return 50f;
            if (s.Contains("四十")) return 40f;
            if (s.Contains("三十")) return 30f;
            if (s.Contains("二十")) return 20f;
            if (s.Contains("十五")) return 15f;
            if (s.Contains("十四")) return 14f;
            if (s.Contains("十三")) return 13f;
            if (s.Contains("十二")) return 12f;
            if (s.Contains("十一")) return 11f;
            if (s.Contains("十")) return 10f;
            if (s.Contains("九")) return 9f;
            if (s.Contains("八")) return 8f;
            if (s.Contains("七")) return 7f;
            if (s.Contains("六")) return 6f;
            if (s.Contains("五")) return 5f;
            if (s.Contains("四")) return 4f;
            if (s.Contains("三")) return 3f;
            if (s.Contains("两") || s.Contains("二")) return 2f;
            if (s.Contains("一")) return 1f;
            return 0f;
        }

        private static bool TryParsePlaybackSpeed(string lower, out float speed)
        {
            speed = 1.0f;
            if (!lower.Contains("倍速") && !lower.Contains("原速") && !lower.Contains("慢放"))
            {
                return false;
            }

            if (ContainsAny(lower, "2.0", "2倍", "二倍", "两倍")) { speed = 2.0f; return true; }
            if (ContainsAny(lower, "1.5", "一点五", "一倍半")) { speed = 1.5f; return true; }
            if (ContainsAny(lower, "1.25", "一点二五")) { speed = 1.25f; return true; }
            if (ContainsAny(lower, "0.75", "零点七五")) { speed = 0.75f; return true; }
            if (ContainsAny(lower, "0.5", "零点五", "慢放")) { speed = 0.5f; return true; }
            if (ContainsAny(lower, "1.0", "一倍", "正常", "原速", "恢复倍速")) { speed = 1.0f; return true; }
            return false;
        }

        private static bool TryParseDiopterPrescription(string lower, out float leftDeg, out float rightDeg)
        {
            leftDeg = -1f;
            rightDeg = -1f;

            if (ContainsAny(lower, "近视归零", "度数归零", "不近视", "取消近视配平", "重置近视", "平光"))
            {
                leftDeg = 0f;
                rightDeg = 0f;
                return true;
            }

            bool hasLeft = lower.Contains("左眼") || lower.Contains("左镜");
            bool hasRight = lower.Contains("右眼") || lower.Contains("右镜");
            bool hasBinocularKeyword = ContainsAny(lower, "双眼", "两眼", "近视", "近视度数", "光学配平", "度数配平");
            if (!hasLeft && !hasRight && !hasBinocularKeyword)
            {
                return false;
            }

            if (hasLeft || hasRight)
            {
                if (hasLeft)
                {
                    int li = lower.IndexOf("左眼", StringComparison.Ordinal);
                    if (li < 0) li = lower.IndexOf("左镜", StringComparison.Ordinal);
                    int ri = lower.IndexOf("右眼", StringComparison.Ordinal);
                    if (ri < 0) ri = lower.IndexOf("右镜", StringComparison.Ordinal);
                    string seg = (ri > li) ? lower.Substring(li, ri - li) : lower.Substring(li);
                    if (TryExtractDiopterDegrees(seg, out float lv))
                    {
                        leftDeg = lv;
                    }
                }
                if (hasRight)
                {
                    int ri = lower.IndexOf("右眼", StringComparison.Ordinal);
                    if (ri < 0) ri = lower.IndexOf("右镜", StringComparison.Ordinal);
                    int li = lower.IndexOf("左眼", StringComparison.Ordinal);
                    if (li < 0) li = lower.IndexOf("左镜", StringComparison.Ordinal);
                    string seg = (li > ri) ? lower.Substring(ri, li - ri) : lower.Substring(ri);
                    if (TryExtractDiopterDegrees(seg, out float rv))
                    {
                        rightDeg = rv;
                    }
                }
                return leftDeg >= 0f || rightDeg >= 0f;
            }

            // 双眼同度数（如“双眼400度” / “近视350度”）
            if (TryExtractDiopterDegrees(lower, out float bothVal))
            {
                leftDeg = bothVal;
                rightDeg = bothVal;
                return true;
            }
            return false;
        }

        private static bool TryExtractDiopterDegrees(string segment, out float deg)
        {
            deg = -1f;
            if (string.IsNullOrEmpty(segment)) return false;

            if (ContainsAny(segment, "平光", "不近视", "归零"))
            {
                deg = 0f;
                return true;
            }

            Match dm = Regex.Match(segment, @"(\d{1,3}(?:\.\d+)?)");
            if (dm.Success && float.TryParse(dm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float num))
            {
                // 若用户说 "-4.25" 或 "4.25D" (0 < num <= 7.0 且带小数点或 d) 则自动换算为 425°
                if (num > 0f && num <= 7.0f && (segment.Contains(".") || segment.Contains("d")))
                {
                    num *= 100f;
                }
                deg = Math.Min(700f, Math.Max(0f, num));
                return true;
            }

            if (segment.Contains("零度"))
            {
                deg = 0f;
                return true;
            }

            Match cm = Regex.Match(segment, @"([零一二两三四五六七八九百十]+)");
            if (cm.Success && TryParseChineseDiopterNumber(cm.Groups[1].Value, out float cnVal))
            {
                deg = Math.Min(700f, Math.Max(0f, cnVal));
                return true;
            }
            return false;
        }

        private static bool TryParseChineseDiopterNumber(string cn, out float value)
        {
            value = 0f;
            if (string.IsNullOrEmpty(cn)) return false;
            if (cn == "零") { value = 0f; return true; }

            int hundreds = 0;
            int tens = 0;
            int ones = 0;

            int baiIdx = cn.IndexOf('百');
            if (baiIdx >= 0)
            {
                hundreds = baiIdx > 0 ? ChineseDigitValue(cn[baiIdx - 1]) : 1;
                string rem = cn.Substring(baiIdx + 1);
                if (rem.Length == 1 && rem[0] != '零' && rem[0] != '十')
                {
                    // 口语习惯：“三百五” = 350 度，“二百二” = 220 度
                    tens = ChineseDigitValue(rem[0]);
                }
                else if (rem.Length > 0)
                {
                    int shiIdx = rem.IndexOf('十');
                    if (shiIdx >= 0)
                    {
                        tens = shiIdx > 0 && rem[shiIdx - 1] != '零' ? ChineseDigitValue(rem[shiIdx - 1]) : 1;
                        if (shiIdx + 1 < rem.Length) ones = ChineseDigitValue(rem[shiIdx + 1]);
                    }
                    else if (rem[0] == '零' && rem.Length >= 2)
                    {
                        ones = ChineseDigitValue(rem[1]);
                    }
                }
                value = hundreds * 100f + tens * 10f + ones;
                return value >= 0f;
            }

            int sIdx = cn.IndexOf('十');
            if (sIdx >= 0)
            {
                tens = sIdx > 0 ? ChineseDigitValue(cn[sIdx - 1]) : 1;
                if (sIdx + 1 < cn.Length) ones = ChineseDigitValue(cn[sIdx + 1]);
                value = tens * 10f + ones;
                return value > 0f;
            }

            return false;
        }

        private static int ChineseDigitValue(char c)
        {
            switch (c)
            {
                case '一': return 1;
                case '二':
                case '两': return 2;
                case '三': return 3;
                case '四': return 4;
                case '五': return 5;
                case '六': return 6;
                case '七': return 7;
                case '八': return 8;
                case '九': return 9;
                default: return 0;
            }
        }

        private static bool TryExtractFirstFloat(string text, out float value)
        {
            value = 0f;
            if (string.IsNullOrEmpty(text)) return false;
            Match m = Regex.Match(text, @"(\d+(?:\.\d+)?)");
            if (m.Success && float.TryParse(
                    m.Groups[1].Value,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out float parsed))
            {
                value = parsed;
                return true;
            }
            return false;
        }

        private static bool ContainsAny(string haystack, params string[] needles)
        {
            for (int i = 0; i < needles.Length; i++)
            {
                if (haystack.Contains(needles[i])) return true;
            }
            return false;
        }

        private static bool EqualsAny(string value, params string[] candidates)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                if (string.Equals(value, candidates[i], StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
