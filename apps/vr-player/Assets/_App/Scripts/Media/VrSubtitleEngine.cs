using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace HvrApps.VrPlayer.Media
{
    public readonly struct VrSubtitleCue
    {
        public readonly double StartSeconds;
        public readonly double EndSeconds;
        public readonly string Text;

        public VrSubtitleCue(double startSeconds, double endSeconds, string text)
        {
            StartSeconds = startSeconds;
            EndSeconds = endSeconds;
            Text = text;
        }
    }

    /// <summary>
    /// 纯 C# 零依赖外挂字幕解析引擎（对标 SKYBOX / HereSphere）：
    /// - 支持 .srt / .vtt / .ass / .ssa 四大主流外挂字幕格式；
    /// - 自动探测 UTF-8 / UTF-16 BOM / 严格 UTF-8 / Windows 系统中文 GBK 编码，避免中文乱码；
    /// - 自动扫描视频同目录同名及 .zh / .chs / .cn / .en 后缀字幕文件；
    /// - O(log N) 零分配实时查询当前字幕文本，并支持 ±10s 字幕同步时间偏移。
    /// </summary>
    public sealed class VrSubtitleEngine
    {
        private static readonly Regex RxSrtTime = new Regex(
            @"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})",
            RegexOptions.Compiled);

        private static readonly Regex RxVttShortTime = new Regex(
            @"(\d{1,2}):(\d{2})\.(\d{1,3})\s*-->\s*(\d{1,2}):(\d{2})\.(\d{1,3})",
            RegexOptions.Compiled);

        private static readonly Regex RxAssTags = new Regex(@"\{[^}]*\}", RegexOptions.Compiled);
        private static readonly Regex RxHtmlTags = new Regex(@"</?(?:i|b|u|font|c|ruby|rt)[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] AutoMatchSuffixes =
        {
            ".zh.srt", ".chs.srt", ".zh-cn.srt", ".cn.srt", ".srt",
            ".zh.ass", ".chs.ass", ".ass", ".ssa",
            ".zh.vtt", ".vtt",
            ".en.srt", ".en.ass", ".en.vtt"
        };

        private readonly List<VrSubtitleCue> _cues = new List<VrSubtitleCue>(512);
        private readonly StringBuilder _activeBuilder = new StringBuilder(256);

        public string LoadedSubtitlePath { get; private set; } = string.Empty;
        public int CueCount => _cues.Count;
        public bool HasSubtitles => _cues.Count > 0;
        public double TimeOffsetSeconds { get; set; }

        public void Clear()
        {
            _cues.Clear();
            LoadedSubtitlePath = string.Empty;
            TimeOffsetSeconds = 0.0;
        }

        public static string FindMatchingSubtitlePath(string videoFilePath)
        {
            if (string.IsNullOrWhiteSpace(videoFilePath) || !File.Exists(videoFilePath))
            {
                return null;
            }

            try
            {
                string dir = Path.GetDirectoryName(videoFilePath);
                string baseName = Path.GetFileNameWithoutExtension(videoFilePath);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(baseName))
                {
                    return null;
                }

                for (int i = 0; i < AutoMatchSuffixes.Length; i++)
                {
                    string candidate = Path.Combine(dir, baseName + AutoMatchSuffixes[i]);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // Ignore IO errors
            }

            return null;
        }

        public bool LoadFromFile(string subtitleFilePath)
        {
            Clear();
            if (string.IsNullOrWhiteSpace(subtitleFilePath) || !File.Exists(subtitleFilePath))
            {
                return false;
            }

            try
            {
                string rawText = ReadTextSmartEncoding(subtitleFilePath);
                string ext = Path.GetExtension(subtitleFilePath).ToLowerInvariant();
                if (ext == ".ass" || ext == ".ssa")
                {
                    ParseAssContent(rawText);
                }
                else
                {
                    ParseSrtOrVttContent(rawText);
                }

                _cues.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
                LoadedSubtitlePath = subtitleFilePath;
                return _cues.Count > 0;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        public bool LoadFromString(string content, bool isAssFormat = false)
        {
            Clear();
            if (string.IsNullOrWhiteSpace(content))
            {
                return false;
            }

            if (isAssFormat)
            {
                ParseAssContent(content);
            }
            else
            {
                ParseSrtOrVttContent(content);
            }

            _cues.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
            return _cues.Count > 0;
        }

        public string GetActiveSubtitleText(double playbackTimeSeconds)
        {
            if (_cues.Count == 0)
            {
                return string.Empty;
            }

            double t = playbackTimeSeconds + TimeOffsetSeconds;

            // 二分定位首个 StartSeconds > t 的位置，再向前回扫重叠条目（支持双语双行同时显示）
            int lo = 0;
            int hi = _cues.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (_cues[mid].StartSeconds <= t)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            int searchStart = Math.Max(0, lo - 12);
            _activeBuilder.Clear();
            for (int i = searchStart; i < lo; i++)
            {
                VrSubtitleCue cue = _cues[i];
                if (t >= cue.StartSeconds && t <= cue.EndSeconds)
                {
                    if (_activeBuilder.Length > 0)
                    {
                        _activeBuilder.Append('\n');
                    }
                    _activeBuilder.Append(cue.Text);
                }
            }

            return _activeBuilder.Length > 0 ? _activeBuilder.ToString() : string.Empty;
        }

        private void ParseSrtOrVttContent(string raw)
        {
            string normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] blocks = Regex.Split(normalized, @"\n{2,}");

            for (int i = 0; i < blocks.Length; i++)
            {
                string block = blocks[i].Trim();
                if (string.IsNullOrEmpty(block) || block.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) || block.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] lines = block.Split('\n');
                int timeLineIdx = -1;
                double startSec = 0.0;
                double endSec = 0.0;

                for (int l = 0; l < Math.Min(lines.Length, 3); l++)
                {
                    if (TryParseSrtVttTimeLine(lines[l], out startSec, out endSec))
                    {
                        timeLineIdx = l;
                        break;
                    }
                }

                if (timeLineIdx < 0 || timeLineIdx + 1 >= lines.Length || endSec <= startSec)
                {
                    continue;
                }

                var sb = new StringBuilder(128);
                for (int l = timeLineIdx + 1; l < lines.Length; l++)
                {
                    string cleaned = CleanSubtitleText(lines[l]);
                    if (!string.IsNullOrEmpty(cleaned))
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(cleaned);
                    }
                }

                if (sb.Length > 0)
                {
                    _cues.Add(new VrSubtitleCue(startSec, endSec, sb.ToString()));
                }
            }
        }

        private void ParseAssContent(string raw)
        {
            string normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            int startIdx = 1;
            int endIdx = 2;
            int textIdx = 9;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    string[] cols = line.Substring(7).Split(',');
                    for (int c = 0; c < cols.Length; c++)
                    {
                        string colName = cols[c].Trim().ToLowerInvariant();
                        if (colName == "start") startIdx = c;
                        else if (colName == "end") endIdx = c;
                        else if (colName == "text") textIdx = c;
                    }
                    continue;
                }

                if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string payload = line.Substring(9).TrimStart();
                string[] parts = SplitAssFields(payload, textIdx + 1);
                if (parts.Length <= textIdx)
                {
                    continue;
                }

                if (!TryParseAssTimestamp(parts[startIdx], out double startSec) ||
                    !TryParseAssTimestamp(parts[endIdx], out double endSec) ||
                    endSec <= startSec)
                {
                    continue;
                }

                string text = parts[textIdx]
                    .Replace("\\N", "\n")
                    .Replace("\\n", "\n")
                    .Replace("\\h", " ");
                text = CleanSubtitleText(text);

                if (!string.IsNullOrEmpty(text))
                {
                    _cues.Add(new VrSubtitleCue(startSec, endSec, text));
                }
            }
        }

        private static bool TryParseSrtVttTimeLine(string line, out double startSec, out double endSec)
        {
            startSec = 0.0;
            endSec = 0.0;

            Match m = RxSrtTime.Match(line);
            if (m.Success)
            {
                startSec = ParseHmsMs(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value);
                endSec = ParseHmsMs(m.Groups[5].Value, m.Groups[6].Value, m.Groups[7].Value, m.Groups[8].Value);
                return true;
            }

            Match ms = RxVttShortTime.Match(line);
            if (ms.Success)
            {
                startSec = ParseHmsMs("0", ms.Groups[1].Value, ms.Groups[2].Value, ms.Groups[3].Value);
                endSec = ParseHmsMs("0", ms.Groups[4].Value, ms.Groups[5].Value, ms.Groups[6].Value);
                return true;
            }

            return false;
        }

        private static double ParseHmsMs(string hStr, string mStr, string sStr, string msStr)
        {
            int h = int.Parse(hStr, CultureInfo.InvariantCulture);
            int m = int.Parse(mStr, CultureInfo.InvariantCulture);
            int s = int.Parse(sStr, CultureInfo.InvariantCulture);
            string paddedMs = msStr.Length < 3 ? msStr.PadRight(3, '0') : msStr.Substring(0, 3);
            int ms = int.Parse(paddedMs, CultureInfo.InvariantCulture);
            return h * 3600.0 + m * 60.0 + s + ms * 0.001;
        }

        private static bool TryParseAssTimestamp(string raw, out double seconds)
        {
            seconds = 0.0;
            string[] parts = raw.Trim().Split(':');
            if (parts.Length != 3)
            {
                return false;
            }

            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
            {
                seconds = h * 3600.0 + m * 60.0 + s;
                return true;
            }

            return false;
        }

        private static string[] SplitAssFields(string input, int maxParts)
        {
            var result = new List<string>(maxParts);
            int start = 0;
            for (int i = 0; i < maxParts - 1; i++)
            {
                int comma = input.IndexOf(',', start);
                if (comma < 0)
                {
                    break;
                }
                result.Add(input.Substring(start, comma - start));
                start = comma + 1;
            }
            result.Add(input.Substring(start));
            return result.ToArray();
        }

        private static string CleanSubtitleText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string cleaned = RxAssTags.Replace(text, string.Empty);
            cleaned = RxHtmlTags.Replace(cleaned, string.Empty);
            return cleaned.Trim();
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int MultiByteToWideChar(
            uint codePage, uint dwFlags, byte[] lpMultiByteStr, int cbMultiByte,
            [Out] char[] lpWideCharStr, int cchWideChar);
#endif

        private static string DecodeGbkFallback(byte[] bytes)
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            int len = MultiByteToWideChar(936u, 0u, bytes, bytes.Length, null, 0);
            if (len > 0)
            {
                char[] chars = new char[len];
                int written = MultiByteToWideChar(936u, 0u, bytes, bytes.Length, chars, len);
                if (written > 0)
                {
                    return new string(chars, 0, written);
                }
            }
#endif
            try { return Encoding.GetEncoding(936).GetString(bytes); }
            catch { return Encoding.UTF8.GetString(bytes); }
        }

        private static string ReadTextSmartEncoding(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }

            if (bytes.Length >= 8)
            {
                int evenZero = 0, oddZero = 0;
                int check = Math.Min(bytes.Length, 128);
                for (int i = 0; i < check; i++)
                {
                    if (bytes[i] == 0)
                    {
                        if ((i & 1) == 0) evenZero++;
                        else oddZero++;
                    }
                }
                if (oddZero > check / 4 && evenZero == 0) return Encoding.Unicode.GetString(bytes);
                if (evenZero > check / 4 && oddZero == 0) return Encoding.BigEndianUnicode.GetString(bytes);
            }

            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                return strictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return DecodeGbkFallback(bytes);
            }
        }
    }
}
