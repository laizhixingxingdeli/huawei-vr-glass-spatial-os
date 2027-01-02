using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using HvrGlass.Player.Playback;
using Microsoft.Win32;
using UnityEngine;

namespace HvrGlass.Player.Media
{
    public sealed partial class VrOnlineStreamResolver
    {
        private static string GetVrBrowserCookieFilePath()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                {
                    string candidate = Path.Combine(localAppData, "HvrGlass", "vr_browser_cookies.txt");
                    if (File.Exists(candidate) && new FileInfo(candidate).Length > 40)
                    {
                        return candidate;
                    }
                }
            }
            catch { }
            return null;
        }

        private void AppendCommonYtDlpFlags(StringBuilder sb, string proxyUrl, string ffmpegDir)
        {
            if (!string.IsNullOrEmpty(proxyUrl))
            {
                sb.Append("--proxy \"").Append(proxyUrl).Append("\" ");
            }
            if (!string.IsNullOrEmpty(ffmpegDir))
            {
                sb.Append("--ffmpeg-location \"").Append(ffmpegDir).Append("\" ");
            }
            if (CookieSource == VrBrowserCookieSource.Edge)
            {
                sb.Append("--cookies-from-browser edge ");
            }
            else if (CookieSource == VrBrowserCookieSource.Chrome)
            {
                sb.Append("--cookies-from-browser chrome ");
            }
            else
            {
                // 自动继承用户在 VR 内置浏览器中登录过的 B站 / YouTube Cookie（官方 WebView2 CookieManager 导出）
                string vrCookieFile = GetVrBrowserCookieFilePath();
                if (!string.IsNullOrEmpty(vrCookieFile))
                {
                    sb.Append("--cookies \"").Append(vrCookieFile).Append("\" ");
                }
            }
        }

        private static void DetectOnlineVrHints(
            string textLower,
            string site,
            out bool hasHint,
            out VrProjectionMode proj,
            out VrStereoMode stereo)
        {
            hasHint = false;
            proj = VrProjectionMode.Flat2D;
            stereo = VrStereoMode.Mono;

            bool is180 = textLower.Contains("vr180") || textLower.Contains("180°") || textLower.Contains("180vr") || textLower.Contains("180 3d") || textLower.Contains("3d 180");
            bool is360 = textLower.Contains("360°") || textLower.Contains("vr360") || textLower.Contains("360 vr") || textLower.Contains("360 video") || textLower.Contains("全景");
            bool is3d = textLower.Contains("3d") || textLower.Contains("sbs") || textLower.Contains("vr180") || textLower.Contains("立体");
            bool isTb = textLower.Contains("tb") || textLower.Contains("ou") || textLower.Contains("over-under");

            if (is180)
            {
                hasHint = true;
                proj = VrProjectionMode.Hemisphere180;
                stereo = isTb ? VrStereoMode.TopBottom : (is3d ? VrStereoMode.SideBySide : VrStereoMode.Mono);
            }
            else if (is360)
            {
                hasHint = true;
                proj = textLower.Contains("eac") ? VrProjectionMode.Eac360 : VrProjectionMode.Sphere360;
                stereo = isTb ? VrStereoMode.TopBottom : (is3d ? VrStereoMode.SideBySide : VrStereoMode.Mono);
            }
        }

        private void NormalizeDownloadedSubtitle(string key)
        {
            try
            {
                string targetSrt = Path.Combine(_cacheDir, key + ".srt");
                if (File.Exists(targetSrt)) return;

                string[] subs = Directory.GetFiles(_cacheDir, key + ".*.srt", SearchOption.TopDirectoryOnly);
                if (subs.Length == 0) subs = Directory.GetFiles(_cacheDir, key + ".*.vtt", SearchOption.TopDirectoryOnly);
                if (subs.Length > 0)
                {
                    // 优先挑中文字幕
                    string chosen = subs[0];
                    for (int i = 0; i < subs.Length; i++)
                    {
                        if (subs[i].ToLowerInvariant().Contains(".zh"))
                        {
                            chosen = subs[i];
                            break;
                        }
                    }
                    string ext = Path.GetExtension(chosen);
                    File.Copy(chosen, Path.Combine(_cacheDir, key + ext), true);
                }
            }
            catch { }
        }

        private void PruneCacheIfNeeded(string keepFile)
        {
            try
            {
                var files = new List<FileInfo>();
                long total = 0;
                foreach (string p in Directory.GetFiles(_cacheDir, "*.mp4", SearchOption.TopDirectoryOnly))
                {
                    var fi = new FileInfo(p);
                    files.Add(fi);
                    total += fi.Length;
                }
                if (total <= MaxCacheBytes) return;

                files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                for (int i = 0; i < files.Count && total > MaxCacheBytes; i++)
                {
                    if (string.Equals(files[i].FullName, keepFile, StringComparison.OrdinalIgnoreCase)) continue;
                    total -= files[i].Length;
                    string stem = Path.GetFileNameWithoutExtension(files[i].Name);
                    try { files[i].Delete(); } catch { }
                    try { File.Delete(Path.Combine(_cacheDir, stem + ".meta.json")); } catch { }
                }
            }
            catch { }
        }

        private int RunToolCapture(string exePath, string arguments, out string stdout, out string stderr, Action<string> onLine)
        {
            stdout = string.Empty;
            stderr = string.Empty;
            if (_cancelRequested) return -1;

            var outSb = new StringBuilder();
            var errSb = new StringBuilder();

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            using (var proc = new Process { StartInfo = psi })
            {
                proc.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    outSb.AppendLine(e.Data);
                    onLine?.Invoke(e.Data);
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    errSb.AppendLine(e.Data);
                    onLine?.Invoke(e.Data);
                };

                _activeProcess = proc;
                try
                {
                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    while (!proc.WaitForExit(120))
                    {
                        if (_cancelRequested)
                        {
                            try { proc.Kill(); } catch { }
                            return -1;
                        }
                    }
                    proc.WaitForExit();
                    stdout = outSb.ToString();
                    stderr = errSb.ToString();
                    return proc.ExitCode;
                }
                finally
                {
                    _activeProcess = null;
                }
            }
        }

        private void UpdateProgress(string msg, float pct)
        {
            lock (_lock)
            {
                _latestProgress.StageMessage = msg;
                _latestProgress.Progress01 = Mathf.Clamp01(pct);
            }
        }

        private void CompleteSuccess(VrOnlineResolvedMedia media)
        {
            lock (_lock)
            {
                _latestProgress = new VrOnlineResolveProgress
                {
                    StageMessage = $"已就绪：{media.DisplayTitle}",
                    Progress01 = 1f,
                    IsDone = true,
                    Succeeded = true,
                    Result = media
                };
                _hasUnconsumedFinal = true;
            }
            _isBusy = false;
        }

        private void CompleteError(string err)
        {
            lock (_lock)
            {
                _latestProgress = new VrOnlineResolveProgress
                {
                    StageMessage = err,
                    Progress01 = 0f,
                    IsDone = true,
                    Succeeded = false,
                    ErrorMessage = err
                };
                _hasUnconsumedFinal = true;
            }
            _isBusy = false;
        }

        private static string FindOnPath(string exeName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] dirs = pathEnv.Split(';');
            for (int i = 0; i < dirs.Length; i++)
            {
                string d = dirs[i].Trim().Trim('"');
                if (string.IsNullOrEmpty(d)) continue;
                string full = Path.Combine(d, exeName);
                if (File.Exists(full)) return full;
            }
            return null;
        }

        private static string ExtractUsefulError(string stderr)
        {
            string[] lines = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (lines[i].Contains("ERROR:"))
                {
                    return Shorten(lines[i].Replace("ERROR:", string.Empty).Trim(), 70);
                }
            }
            return lines.Length > 0 ? Shorten(lines[lines.Length - 1].Trim(), 70) : "未知错误";
        }

        private static string Shorten(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s ?? string.Empty;
            return s.Substring(0, Math.Max(4, maxLen - 1)) + "…";
        }
    }
}
