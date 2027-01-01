using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Debug = UnityEngine.Debug;

namespace HvrGlass.Core
{
    /// <summary>
    /// 跨应用与编辑器共享的运行时配置原子读写存储层：
    /// - 遵循「只读默认模板 (*.json) + 本地忽略覆盖层 (*.local.json)」约定，避免运行时污染 git 跟踪配置；
    /// - 通过进程内互斥锁 + 唯一临时文件（.{pid}.{guid}.tmp）+ MoveFileExW 原子替换消除并发写入竞态；
    /// - 整文件序列化合并时保留未知扩展字段，并提供限频告警日志辅助实机排障。
    /// </summary>
    public static class HvrRuntimeConfigStore
    {
        public const float MinPassthroughOpacity = 0.35f;
        public const float MaxPassthroughOpacity = 1.00f;

        public static readonly object SyncRoot = new object();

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

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    content = sr.ReadToEnd();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool TryReadEffectiveJson(string templatePath, string writePath, out string mergedJson)
        {
            lock (SyncRoot)
            {
                bool hasTemplate = TryReadSharedText(templatePath, out string templateJson) &&
                                   !string.IsNullOrWhiteSpace(templateJson);
                bool samePath = string.Equals(templatePath, writePath, StringComparison.OrdinalIgnoreCase);
                bool hasOverride = !samePath &&
                                   TryReadSharedText(writePath, out string overrideJson) &&
                                   !string.IsNullOrWhiteSpace(overrideJson);

                if (hasTemplate && hasOverride)
                {
                    TryReadSharedText(writePath, out string ov);
                    mergedJson = OverlayFlatJsonFields(templateJson, ov);
                    return true;
                }
                if (hasOverride)
                {
                    TryReadSharedText(writePath, out mergedJson);
                    return !string.IsNullOrWhiteSpace(mergedJson);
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
                return TryWriteAtomicText(writePath, updated);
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
                string payload = serializedTypedJson;
                if (TryReadEffectiveJson(templatePath, writePath, out string existing) &&
                    !string.IsNullOrWhiteSpace(existing))
                {
                    payload = OverlayFlatJsonFields(existing, serializedTypedJson);
                }
                return TryWriteAtomicText(writePath, payload);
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
                    if (MoveFileExW(tmp, path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
                    {
                        return true;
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
