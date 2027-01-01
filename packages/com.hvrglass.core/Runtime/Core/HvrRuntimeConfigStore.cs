using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Debug = UnityEngine.Debug;

namespace HvrGlass.Core
{
    /// <summary>
    /// 跨应用与编辑器共享的运行时配置原子读写存储层：
    /// - 遵循「只读默认模板 (*.json) + 稀疏本地覆盖层 (*.local.json)」约定，避免污染 git 跟踪配置并自动继承新模板默认值；
    /// - 通过进程内互斥锁 + 唯一临时文件（.{pid}.{guid}.tmp）+ MoveFileExW 短退避重试消除跨进程并发读写竞态；
    /// - 提供 64 位双文件组合哈希戳（mtime + 文件字节长度）与限频告警日志。
    /// </summary>
    public static class HvrRuntimeConfigStore
    {
        public const float MinPassthroughOpacity = 0.35f;
        public const float MaxPassthroughOpacity = 1.00f;

        public static readonly object SyncRoot = new object();

        private struct CachedTemplateEntry
        {
            public long LastWriteTicks;
            public long Length;
            public string Content;
        }

        private static readonly Dictionary<string, CachedTemplateEntry> TemplateCache =
            new Dictionary<string, CachedTemplateEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly Regex FlatJsonFieldRegex = new Regex(
            "\"(?<k>[^\"]+)\"\\s*:\\s*(?<v>\"(?:\\\\.|[^\"\\\\])*\"|-?\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?|true|false)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Dictionary<string, Regex> FieldRegexCache =
            new Dictionary<string, Regex>(StringComparer.Ordinal);

        private static readonly object WarnLock = new object();
        private static readonly Dictionary<string, long> LastWarnTicks =
            new Dictionary<string, long>(StringComparer.Ordinal);

        private static int _cachedPid;

        private static int CurrentPid
        {
            get
            {
                if (_cachedPid == 0)
                {
                    try { _cachedPid = Process.GetCurrentProcess().Id; }
                    catch { _cachedPid = 1; }
                }
                return _cachedPid;
            }
        }

        public static string DeriveLocalOverridePath(string templatePath)
        {
            if (string.IsNullOrWhiteSpace(templatePath))
            {
                return string.Empty;
            }
            if (templatePath.EndsWith(".local.json", StringComparison.OrdinalIgnoreCase))
            {
                return templatePath;
            }
            if (templatePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                return templatePath.Substring(0, templatePath.Length - 5) + ".local.json";
            }
            return templatePath + ".local.json";
        }

        public static ulong GetEffectiveConfigStamp(string templatePath, string writePath)
        {
            ulong stamp = 0UL;
            try
            {
                if (!string.IsNullOrWhiteSpace(templatePath))
                {
                    var fiBase = new FileInfo(templatePath);
                    if (fiBase.Exists && fiBase.Length >= 2)
                    {
                        ulong baseTicks = (ulong)fiBase.LastWriteTimeUtc.Ticks;
                        ulong baseLen = (ulong)fiBase.Length;
                        stamp = baseTicks ^ (baseLen * 0x9E3779B185EBCA87UL);
                    }
                }

                if (!string.IsNullOrWhiteSpace(writePath) &&
                    !string.Equals(templatePath, writePath, StringComparison.OrdinalIgnoreCase))
                {
                    var fiLocal = new FileInfo(writePath);
                    if (fiLocal.Exists && fiLocal.Length >= 2)
                    {
                        ulong localTicks = (ulong)fiLocal.LastWriteTimeUtc.Ticks;
                        ulong localLen = (ulong)fiLocal.Length;
                        ulong localMix = localTicks ^ (localLen * 0xC2B2AE3D27D4EB4FUL);
                        stamp ^= (localMix * 0x9E3779B97F4A7C15UL) + 0x517CC1B727220A95UL;
                    }
                }
            }
            catch (Exception ex)
            {
                LogWarningRateLimited("stamp:" + writePath, $"[HvrConfigStore] 读取配置戳失败 ({writePath})：{ex.Message}");
            }
            return stamp;
        }

        public static DateTime GetEffectiveLastWriteUtc(string templatePath, string writePath)
        {
            DateTime latest = DateTime.MinValue;
            try
            {
                if (!string.IsNullOrWhiteSpace(templatePath) && File.Exists(templatePath))
                {
                    latest = File.GetLastWriteTimeUtc(templatePath);
                }
                if (!string.IsNullOrWhiteSpace(writePath) &&
                    !string.Equals(templatePath, writePath, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(writePath))
                {
                    DateTime localMt = File.GetLastWriteTimeUtc(writePath);
                    if (localMt > latest) latest = localMt;
                }
            }
            catch (Exception ex)
            {
                LogWarningRateLimited("mtime:" + writePath, $"[HvrConfigStore] 读取配置时间戳失败 ({writePath})：{ex.Message}");
            }
            return latest;
        }

        public static bool TryReadSharedText(string path, out string content)
        {
            content = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        content = sr.ReadToEnd();
                        return true;
                    }
                }
                catch (IOException)
                {
                    if (!File.Exists(path))
                    {
                        return false;
                    }
                    if (attempt < 2)
                    {
                        Thread.Sleep(2 * (attempt + 1));
                    }
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }

        private static bool TryReadCachedTemplateText(string templatePath, out string content)
        {
            content = null;
            if (string.IsNullOrWhiteSpace(templatePath))
            {
                return false;
            }

            try
            {
                var fi = new FileInfo(templatePath);
                if (!fi.Exists)
                {
                    TemplateCache.Remove(templatePath);
                    return false;
                }

                long ticks = fi.LastWriteTimeUtc.Ticks;
                long len = fi.Length;
                if (TemplateCache.TryGetValue(templatePath, out CachedTemplateEntry cached) &&
                    cached.LastWriteTicks == ticks &&
                    cached.Length == len &&
                    cached.Content != null)
                {
                    content = cached.Content;
                    return true;
                }

                if (TryReadSharedText(templatePath, out string fresh) && fresh != null)
                {
                    TemplateCache[templatePath] = new CachedTemplateEntry
                    {
                        LastWriteTicks = ticks,
                        Length = len,
                        Content = fresh
                    };
                    content = fresh;
                    return true;
                }
            }
            catch
            {
                return TryReadSharedText(templatePath, out content);
            }

            return false;
        }

        public static bool TryReadEffectiveJson(string templatePath, string writePath, out string mergedJson)
        {
            lock (SyncRoot)
            {
                bool samePath = string.Equals(templatePath, writePath, StringComparison.OrdinalIgnoreCase);
                bool hasTemplate = (samePath
                                       ? TryReadSharedText(templatePath, out string templateJson)
                                       : TryReadCachedTemplateText(templatePath, out templateJson)) &&
                                   !string.IsNullOrWhiteSpace(templateJson);

                string overrideJson = null;
                bool overrideExists = !samePath && !string.IsNullOrWhiteSpace(writePath) && File.Exists(writePath);
                bool hasOverride = overrideExists &&
                                   TryReadSharedText(writePath, out overrideJson) &&
                                   !string.IsNullOrWhiteSpace(overrideJson);

                if (overrideExists && overrideJson == null)
                {
                    LogWarningRateLimited("read_ov:" + writePath,
                        $"[HvrConfigStore] 读取本地覆盖配置失败 ({writePath})，拒绝回退模板以保护用户设置。");
                    mergedJson = null;
                    return false;
                }

                if (hasTemplate && hasOverride)
                {
                    mergedJson = OverlayFlatJsonFields(templateJson, overrideJson);
                    return true;
                }
                if (hasOverride)
                {
                    mergedJson = overrideJson;
                    return true;
                }
                if (hasTemplate)
                {
                    mergedJson = templateJson;
                    return true;
                }

                mergedJson = null;
                return false;
            }
        }

        public static string UpsertField(string json, Regex fieldRegex, string key, string rawValueLiteral)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return $"{{\n    \"{key}\": {rawValueLiteral}\n}}\n";
            }

            if (fieldRegex.IsMatch(json))
            {
                return fieldRegex.Replace(json, _ => $"\"{key}\": {rawValueLiteral}", 1);
            }

            int brace = json.LastIndexOf('}');
            if (brace > 0)
            {
                string prefix = json.Substring(0, brace).TrimEnd();
                string sep = prefix.EndsWith("{", StringComparison.Ordinal) ? "\n" : ",\n";
                return prefix + $"{sep}    \"{key}\": {rawValueLiteral}\n}}\n";
            }
            return json;
        }

        public static string OverlayFlatJsonFields(string baseJson, string patchJson)
        {
            if (string.IsNullOrWhiteSpace(patchJson))
            {
                return baseJson ?? string.Empty;
            }
            if (string.IsNullOrWhiteSpace(baseJson))
            {
                return patchJson;
            }

            string result = baseJson;
            MatchCollection matches = FlatJsonFieldRegex.Matches(patchJson);
            for (int i = 0; i < matches.Count; i++)
            {
                Match m = matches[i];
                string key = m.Groups["k"].Value;
                string rawVal = m.Groups["v"].Value;
                if (string.IsNullOrEmpty(key)) continue;
                Regex rx = GetOrCreateFieldRegex(key);
                result = UpsertField(result, rx, key, rawVal);
            }
            return result;
        }

        public static string BuildSparseOverrideJson(string templateJson, string effectiveJson)
        {
            if (string.IsNullOrWhiteSpace(templateJson) || string.IsNullOrWhiteSpace(effectiveJson))
            {
                return effectiveJson ?? "{\n}\n";
            }

            var baseMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            MatchCollection baseMatches = FlatJsonFieldRegex.Matches(templateJson);
            for (int i = 0; i < baseMatches.Count; i++)
            {
                Match m = baseMatches[i];
                string k = m.Groups["k"].Value;
                if (!string.IsNullOrEmpty(k))
                {
                    baseMap[k] = m.Groups["v"].Value;
                }
            }

            var sb = new StringBuilder(256);
            sb.Append("{\n");
            bool first = true;
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            MatchCollection curMatches = FlatJsonFieldRegex.Matches(effectiveJson);
            for (int i = 0; i < curMatches.Count; i++)
            {
                Match m = curMatches[i];
                string k = m.Groups["k"].Value;
                string v = m.Groups["v"].Value;
                if (string.IsNullOrEmpty(k) || !emitted.Add(k))
                {
                    continue;
                }

                if (baseMap.TryGetValue(k, out string baseVal) && JsonLiteralsEquivalent(baseVal, v))
                {
                    continue;
                }

                if (!first) sb.Append(",\n");
                first = false;
                sb.Append("    \"").Append(k).Append("\": ").Append(FormatCleanJsonLiteral(v));
            }
            if (!first) sb.Append('\n');
            sb.Append("}\n");
            return sb.ToString();
        }

        public static bool UpdateJsonAtomic(string templatePath, string writePath, Func<string, string> mutator)
        {
            if (mutator == null || string.IsNullOrWhiteSpace(writePath))
            {
                return false;
            }

            lock (SyncRoot)
            {
                if (!TryReadEffectiveJson(templatePath, writePath, out string current) || string.IsNullOrWhiteSpace(current))
                {
                    return false;
                }
                string updated = mutator(current);
                if (string.IsNullOrWhiteSpace(updated))
                {
                    return false;
                }

                string toWrite = updated;
                bool samePath = string.Equals(templatePath, writePath, StringComparison.OrdinalIgnoreCase);
                if (!samePath &&
                    TryReadCachedTemplateText(templatePath, out string templateJson) &&
                    !string.IsNullOrWhiteSpace(templateJson))
                {
                    toWrite = BuildSparseOverrideJson(templateJson, updated);
                }
                return TryWriteAtomicText(writePath, toWrite);
            }
        }

        public static bool SaveTypedJsonMergedAtomic(string templatePath, string writePath, string serializedTypedJson)
        {
            if (string.IsNullOrWhiteSpace(writePath) || string.IsNullOrWhiteSpace(serializedTypedJson))
            {
                return false;
            }

            lock (SyncRoot)
            {
                bool samePath = string.Equals(templatePath, writePath, StringComparison.OrdinalIgnoreCase);
                bool anyExisting = (!samePath && !string.IsNullOrWhiteSpace(templatePath) && File.Exists(templatePath)) ||
                                   (!string.IsNullOrWhiteSpace(writePath) && File.Exists(writePath));

                string payload = serializedTypedJson;
                if (anyExisting)
                {
                    if (!TryReadEffectiveJson(templatePath, writePath, out string existing) || string.IsNullOrWhiteSpace(existing))
                    {
                        return false;
                    }
                    payload = OverlayFlatJsonFields(existing, serializedTypedJson);
                }

                string toWrite = payload;
                if (!samePath &&
                    TryReadCachedTemplateText(templatePath, out string templateJson) &&
                    !string.IsNullOrWhiteSpace(templateJson))
                {
                    toWrite = BuildSparseOverrideJson(templateJson, payload);
                }
                return TryWriteAtomicText(writePath, toWrite);
            }
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);
        private const uint MOVEFILE_REPLACE_EXISTING = 0x1u;
        private const uint MOVEFILE_WRITE_THROUGH = 0x8u;
#endif

        public static bool TryWriteAtomicText(string path, string content)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            lock (SyncRoot)
            {
                string tmp = $"{path}.{CurrentPid}.{Guid.NewGuid():N}.tmp";
                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    File.WriteAllText(tmp, content, new UTF8Encoding(false));
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        if (MoveFileExW(tmp, path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
                        {
                            return true;
                        }
                        if (attempt < 3)
                        {
                            Thread.Sleep(4 * (attempt + 1));
                        }
                    }
#endif
                    File.Copy(tmp, path, true);
                    File.Delete(tmp);
                    return true;
                }
                catch (Exception ex)
                {
                    LogWarningRateLimited("write:" + path, $"[HvrConfigStore] 原子写入配置失败 ({path})：{ex.Message}");
                    return false;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tmp)) File.Delete(tmp);
                    }
                    catch
                    {
                        // Best-effort cleanup of temp file
                    }
                }
            }
        }

        public static void LogWarningRateLimited(string key, string message, double minIntervalSec = 5.0)
        {
            long now = DateTime.UtcNow.Ticks;
            long minTicks = (long)(minIntervalSec * TimeSpan.TicksPerSecond);
            lock (WarnLock)
            {
                if (LastWarnTicks.TryGetValue(key, out long prev) && (now - prev) < minTicks)
                {
                    return;
                }
                LastWarnTicks[key] = now;
            }
            Debug.LogWarning(message);
        }

        private static bool JsonLiteralsEquivalent(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;

            bool aStr = a[0] == '"';
            bool bStr = b[0] == '"';
            if (aStr || bStr)
            {
                return aStr && bStr && string.Equals(a, b, StringComparison.Ordinal);
            }

            if (bool.TryParse(a, out bool ba) && bool.TryParse(b, out bool bb))
            {
                return ba == bb;
            }

            bool aIntLike = a.IndexOf('.') < 0 && a.IndexOf('e') < 0 && a.IndexOf('E') < 0;
            bool bIntLike = b.IndexOf('.') < 0 && b.IndexOf('e') < 0 && b.IndexOf('E') < 0;
            if (aIntLike && bIntLike &&
                long.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out long la) &&
                long.TryParse(b, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lb))
            {
                return la == lb;
            }

            if (float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out float fa) &&
                float.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out float fb))
            {
                float scale = Math.Max(1f, Math.Max(Math.Abs(fa), Math.Abs(fb)));
                return Math.Abs(fa - fb) <= 1e-6f * scale;
            }

            return false;
        }

        private static string FormatCleanJsonLiteral(string rawLiteral)
        {
            if (string.IsNullOrEmpty(rawLiteral) || rawLiteral[0] == '"' || rawLiteral.Length <= 10)
            {
                return rawLiteral;
            }

            if ((rawLiteral.IndexOf('.') >= 0 || rawLiteral.IndexOf('e') >= 0 || rawLiteral.IndexOf('E') >= 0) &&
                float.TryParse(rawLiteral, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv))
            {
                return fv.ToString("R", CultureInfo.InvariantCulture);
            }
            return rawLiteral;
        }

        private static Regex GetOrCreateFieldRegex(string key)
        {
            lock (FieldRegexCache)
            {
                if (!FieldRegexCache.TryGetValue(key, out Regex rx))
                {
                    string esc = Regex.Escape(key);
                    rx = new Regex(
                        $"\"{esc}\"\\s*:\\s*(\"(?:\\\\.|[^\"\\\\])*\"|-?\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?|true|false)",
                        RegexOptions.Compiled | RegexOptions.IgnoreCase);
                    FieldRegexCache[key] = rx;
                }
                return rx;
            }
        }
    }
}
