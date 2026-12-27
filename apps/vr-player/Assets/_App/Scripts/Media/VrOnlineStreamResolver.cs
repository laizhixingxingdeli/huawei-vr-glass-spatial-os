using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using HvrApps.VrPlayer.Playback;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HvrApps.VrPlayer.Media
{
    public enum VrBrowserCookieSource
    {
        None = 0,
        Edge = 1,
        Chrome = 2
    }

    [Serializable]
    public sealed class VrOnlineResolvedMedia
    {
        public string OriginalUrl = string.Empty;
        public string LocalMediaPath = string.Empty;
        public string DisplayTitle = string.Empty;
        public string SourceSite = string.Empty;
        public bool HasProjectionHint;
        public VrProjectionMode SuggestedProjection = VrProjectionMode.Flat2D;
        public VrStereoMode SuggestedStereo = VrStereoMode.Mono;
        public bool WasFromCache;
    }

    public sealed class VrOnlineResolveProgress
    {
        public string StageMessage = string.Empty;
        public float Progress01;
        public bool IsDone;
        public bool Succeeded;
        public string ErrorMessage = string.Empty;
        public VrOnlineResolvedMedia Result;
    }

    /// <summary>
    /// YouTube（含 VR180 3D / 360° / EAC）与 Bilibili（含 1080p60/4K DASH、自动 Referer、可选浏览器 Cookie）
    /// 异步在线流解析与 RTX NVENC 硬件兼容缓存引擎：
    /// - 全程在后台线程运行 yt-dlp + ffmpeg，VR 头显 90Hz 渲染零卡顿、随时可取消；
    /// - 自动读取 Windows 系统代理（如 127.0.0.1:7890），YouTube 代理与 B 站直连开箱即用；
    /// - 优先拉取原生 H.264/HEVC+AAC 零重编码封装；遇到 YouTube 4K VR180 常见的 VP9/AV1 时自动调用
    ///   RTX 4070 SUPER NVENC 硬件高速转封为 MP4（300+ fps），同时自动拉取中英文字幕与本地缓存（上限 8GB 自动清理）。
    /// </summary>
    public sealed class VrOnlineStreamResolver : IDisposable
    {
        private const long MaxCacheBytes = 8L * 1024L * 1024L * 1024L; // 8 GB

        private readonly string _cacheDir;
        private readonly object _lock = new object();
        private readonly VrLocalStreamProxy _streamProxy = new VrLocalStreamProxy();

        private Thread _workerThread;
        private Process _activeProcess;
        private volatile bool _cancelRequested;
        private volatile bool _isBusy;

        private VrOnlineResolveProgress _latestProgress = new VrOnlineResolveProgress();
        private bool _hasUnconsumedFinal;

        public string CacheDirectory => _cacheDir;
        public bool IsBusy => _isBusy;
        public VrBrowserCookieSource CookieSource { get; set; } = VrBrowserCookieSource.None;

        public VrOnlineStreamResolver(string customCacheDir = null)
        {
            _cacheDir = !string.IsNullOrWhiteSpace(customCacheDir)
                ? customCacheDir
                : Path.Combine(Application.persistentDataPath, "online-cache");
        }

        public static bool IsHttpUrl(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return false;
            string s = input.Trim().Trim('"');
            return s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsDirectPlayableMediaUrl(string url)
        {
            if (!IsHttpUrl(url)) return false;
            string lower = url.Split('?')[0].ToLowerInvariant();
            return lower.EndsWith(".mp4") || lower.EndsWith(".m4v") || lower.EndsWith(".mov") ||
                   lower.EndsWith(".webm") || lower.EndsWith(".m3u8");
        }

        public static string DetectSiteName(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "Online";
            string lower = url.ToLowerInvariant();
            if (lower.Contains("youtube.com") || lower.Contains("youtu.be")) return "YouTube";
            if (lower.Contains("bilibili.com") || lower.Contains("b23.tv")) return "Bilibili";
            return "Online";
        }

        public static string ExtractStableVideoKey(string url)
        {
            string trimmed = (url ?? string.Empty).Trim().Trim('"');
            string site = DetectSiteName(trimmed).ToLowerInvariant();

            Match ytMatch = Regex.Match(trimmed, @"(?:v=|youtu\.be/|shorts/|embed/)([A-Za-z0-9_-]{11})");
            if (site == "youtube" && ytMatch.Success)
            {
                return $"youtube_{ytMatch.Groups[1].Value}";
            }

            Match bvMatch = Regex.Match(trimmed, @"(BV[0-9A-Za-z]{10})", RegexOptions.IgnoreCase);
            if (site == "bilibili" && bvMatch.Success)
            {
                return $"bilibili_{bvMatch.Groups[1].Value}";
            }

            using (var sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(trimmed));
                var sb = new StringBuilder(site + "_");
                for (int i = 0; i < 6; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static string FindYtDlpExecutable()
        {
            string fromPath = FindOnPath("yt-dlp.exe");
            if (!string.IsNullOrEmpty(fromPath)) return fromPath;

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] candidates =
            {
                Path.Combine(appData, "Python", "Python314", "Scripts", "yt-dlp.exe"),
                Path.Combine(appData, "Python", "Python313", "Scripts", "yt-dlp.exe"),
                Path.Combine(appData, "Python", "Python312", "Scripts", "yt-dlp.exe"),
                Path.Combine(appData, "Python", "Python311", "Scripts", "yt-dlp.exe"),
                @"C:\ProgramData\chocolatey\bin\yt-dlp.exe",
                @"C:\tools\yt-dlp.exe"
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }
            return null;
        }

        public static string FindFfmpegExecutable()
        {
            string fromPath = FindOnPath("ffmpeg.exe");
            if (!string.IsNullOrEmpty(fromPath)) return fromPath;

            string[] candidates =
            {
                @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
                @"C:\ffmpeg\bin\ffmpeg.exe",
                @"C:\tools\ffmpeg\bin\ffmpeg.exe"
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }
            return null;
        }

        public static string DetectWindowsSystemProxy()
        {
            try
            {
                string envProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY") ??
                                  Environment.GetEnvironmentVariable("HTTP_PROXY");
                if (!string.IsNullOrWhiteSpace(envProxy))
                {
                    return envProxy.Trim();
                }

                IWebProxy sysProxy = WebRequest.DefaultWebProxy;
                if (sysProxy != null)
                {
                    var probe = new Uri("https://www.youtube.com/");
                    if (!sysProxy.IsBypassed(probe))
                    {
                        Uri proxyUri = sysProxy.GetProxy(probe);
                        if (proxyUri != null && !string.Equals(proxyUri.Host, probe.Host, StringComparison.OrdinalIgnoreCase))
                        {
                            return proxyUri.AbsoluteUri.TrimEnd('/');
                        }
                    }
                }
            }
            catch
            {
                // Ignore proxy detection failures
            }
            return null;
        }

        private static bool TrySanitizeHttpUrl(string rawUrl, out string safeUrl)
        {
            safeUrl = string.Empty;
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            string trimmed = rawUrl.Trim().Trim('"').Trim();
            if (trimmed.StartsWith("-") || trimmed.IndexOfAny(new[] { '"', '\r', '\n', '\0', '`' }) >= 0)
            {
                return false;
            }
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri parsed) ||
                (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            safeUrl = parsed.AbsoluteUri;
            return safeUrl.IndexOf('"') < 0;
        }

        public bool StartResolveAsync(string rawUrl)
        {
            if (!TrySanitizeHttpUrl(rawUrl, out string url)) return false;
            Cancel();
            Thread prev = _workerThread;
            if (prev != null && prev.IsAlive)
            {
                prev.Join(800);
            }

            _cancelRequested = false;
            _isBusy = true;

            lock (_lock)
            {
                _hasUnconsumedFinal = false;
                _latestProgress = new VrOnlineResolveProgress
                {
                    StageMessage = $"正在解析 {DetectSiteName(url)} 链接...",
                    Progress01 = 0.05f
                };
            }

            _workerThread = new Thread(() => ResolveWorker(url))
            {
                IsBackground = true,
                Name = "HvrOnlineStreamResolver"
            };
            _workerThread.Start();
            return true;
        }

        public bool TryPollProgress(out VrOnlineResolveProgress progress, out bool justFinished)
        {
            lock (_lock)
            {
                justFinished = _hasUnconsumedFinal;
                if (_hasUnconsumedFinal)
                {
                    _hasUnconsumedFinal = false;
                }
                progress = new VrOnlineResolveProgress
                {
                    StageMessage = _latestProgress.StageMessage,
                    Progress01 = _latestProgress.Progress01,
                    IsDone = _latestProgress.IsDone,
                    Succeeded = _latestProgress.Succeeded,
                    ErrorMessage = _latestProgress.ErrorMessage,
                    Result = _latestProgress.Result
                };
                return _isBusy || justFinished;
            }
        }

        public void Cancel()
        {
            _cancelRequested = true;
            try
            {
                Process p = _activeProcess;
                if (p != null && !p.HasExited)
                {
                    p.Kill();
                }
            }
            catch { }
            _isBusy = false;
        }

        public void Dispose()
        {
            Cancel();
            _streamProxy?.Dispose();
        }

        public List<VrOnlineResolvedMedia> ListCachedOnlineVideos()
        {
            var list = new List<VrOnlineResolvedMedia>();
            if (!Directory.Exists(_cacheDir)) return list;

            try
            {
                string[] metas = Directory.GetFiles(_cacheDir, "*.meta.json", SearchOption.TopDirectoryOnly);
                Array.Sort(metas, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                for (int i = 0; i < metas.Length; i++)
                {
                    try
                    {
                        string json = File.ReadAllText(metas[i], Encoding.UTF8);
                        var m = JsonUtility.FromJson<VrOnlineResolvedMedia>(json);
                        if (m != null && !string.IsNullOrEmpty(m.LocalMediaPath) && File.Exists(m.LocalMediaPath))
                        {
                            m.WasFromCache = true;
                            list.Add(m);
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        private void ResolveWorker(string url)
        {
            try
            {
                // 1. 直接可播媒体直链（.mp4 / .m3u8）
                if (IsDirectPlayableMediaUrl(url))
                {
                    CompleteSuccess(new VrOnlineResolvedMedia
                    {
                        OriginalUrl = url,
                        LocalMediaPath = url,
                        DisplayTitle = Path.GetFileName(url.Split('?')[0]),
                        SourceSite = "Direct"
                    });
                    return;
                }

                Directory.CreateDirectory(_cacheDir);
                string key = ExtractStableVideoKey(url);
                string site = DetectSiteName(url);
                string cachedMp4 = Path.Combine(_cacheDir, key + ".mp4");
                string metaPath = Path.Combine(_cacheDir, key + ".meta.json");

                // 2. 命中本地高速缓存 -> 0 秒秒开！
                if (File.Exists(cachedMp4) && new FileInfo(cachedMp4).Length > 200 * 1024)
                {
                    VrOnlineResolvedMedia cached = null;
                    if (File.Exists(metaPath))
                    {
                        try { cached = JsonUtility.FromJson<VrOnlineResolvedMedia>(File.ReadAllText(metaPath, Encoding.UTF8)); } catch { }
                    }
                    if (cached == null)
                    {
                        cached = new VrOnlineResolvedMedia
                        {
                            OriginalUrl = url,
                            LocalMediaPath = cachedMp4,
                            DisplayTitle = key + ".mp4",
                            SourceSite = site
                        };
                    }
                    cached.LocalMediaPath = cachedMp4;
                    cached.WasFromCache = true;
                    CompleteSuccess(cached);
                    return;
                }

                string ytdlp = FindYtDlpExecutable();
                if (string.IsNullOrEmpty(ytdlp))
                {
                    CompleteError("未找到 yt-dlp.exe，请先安装：pip install yt-dlp");
                    return;
                }

                string ffmpeg = FindFfmpegExecutable();
                string ffmpegDir = !string.IsNullOrEmpty(ffmpeg) ? Path.GetDirectoryName(ffmpeg) : string.Empty;
                string proxyUrl = DetectWindowsSystemProxy();

                // 3. 快速读取元信息 + 尝试秒开直链流（Progressive H.264 MP4 -> 2秒秒开免下载！）
                UpdateProgress($"正在极速解析 {site} 视频流（{(string.IsNullOrEmpty(proxyUrl) ? "直连" : "已走系统代理")}）...", 0.12f);
                string title = key;
                int metaHeight = 0;
                VrProjectionMode hintedProj = VrProjectionMode.Flat2D;
                VrStereoMode hintedStereo = VrStereoMode.Mono;
                bool hasVrHint = false;

                var metaArgs = new StringBuilder("--encoding utf-8 --no-playlist --skip-download --print \"%(title)s|||%(width)s|||%(height)s|||%(tags)s\" ");
                AppendCommonYtDlpFlags(metaArgs, proxyUrl, ffmpegDir);
                metaArgs.Append("-- \"").Append(url).Append('"');

                int metaExit = RunToolCapture(ytdlp, metaArgs.ToString(), out string metaOut, out string metaErr, null);

                // 若 YouTube 在免登录模式下遇到代理风控，自动切用 Edge Cookie 重试一次（用户零配置！）
                if (metaExit != 0 && !_cancelRequested && CookieSource == VrBrowserCookieSource.None &&
                    (metaErr.Contains("Sign in to confirm") || metaErr.Contains("bot")))
                {
                    UpdateProgress($"检测到 {site} 校验，自动使用浏览器登录态秒开重试...", 0.16f);
                    CookieSource = VrBrowserCookieSource.Edge;
                    metaArgs.Clear();
                    metaArgs.Append("--encoding utf-8 --no-playlist --skip-download --print \"%(title)s|||%(width)s|||%(height)s|||%(tags)s\" ");
                    AppendCommonYtDlpFlags(metaArgs, proxyUrl, ffmpegDir);
                    metaArgs.Append("-- \"").Append(url).Append('"');
                    metaExit = RunToolCapture(ytdlp, metaArgs.ToString(), out metaOut, out metaErr, null);
                }

                if (metaExit == 0 && !string.IsNullOrWhiteSpace(metaOut))
                {
                    string[] lines = metaOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length > 0)
                    {
                        string[] parts = lines[0].Split(new[] { "|||" }, StringSplitOptions.None);
                        if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                        {
                            title = parts[0].Trim();
                        }
                        if (parts.Length >= 3)
                        {
                            int.TryParse(parts[2].Trim(), out metaHeight);
                        }
                        string combinedHints = lines[0].ToLowerInvariant();
                        DetectOnlineVrHints(combinedHints, site, out hasVrHint, out hintedProj, out hintedStereo);
                    }
                }
                else if (_cancelRequested)
                {
                    CompleteError("已取消在线解析");
                    return;
                }

                // 3.5 秒开 HTTP Range 预读中继直链探测：
                // 对原生单文件 MP4（最高 4K/8K，含非 DASH VR180）直接走 16MB 预缓冲代理 + D3D11VA 硬解秒开，
                // 但绝不把 4K/8K DASH-only 源片降级成 1080p（只有找到与源分辨率匹配的直链才走秒开）。
                if (!_cancelRequested)
                {
                    int minStreamHeight = metaHeight >= 2160 ? 2160 : (metaHeight >= 1440 ? 1440 : 1080);
                    UpdateProgress($"正在探测 {minStreamHeight}p+ 原画秒开直链：{Shorten(title, 24)}...", 0.22f);
                    var streamArgs = new StringBuilder($"--encoding utf-8 --no-playlist --get-url -f \"best[ext=mp4][vcodec^=hev1][acodec!=none][height>={minStreamHeight}][height<=4320]/best[ext=mp4][vcodec^=hvc1][acodec!=none][height>={minStreamHeight}][height<=4320]/best[ext=mp4][vcodec^=avc1][acodec!=none][height>={minStreamHeight}][height<=4320]/best[ext=mp4][acodec!=none][height>={minStreamHeight}][height<=4320]\" ");
                    AppendCommonYtDlpFlags(streamArgs, proxyUrl, ffmpegDir);
                    streamArgs.Append("-- \"").Append(url).Append('"');

                    if (RunToolCapture(ytdlp, streamArgs.ToString(), out string streamOut, out _, null) == 0 && !string.IsNullOrWhiteSpace(streamOut))
                    {
                        string[] urls = streamOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        if (urls.Length == 1 && IsHttpUrl(urls[0]))
                        {
                            string refHdr = string.Equals(site, "Bilibili", StringComparison.OrdinalIgnoreCase)
                                ? "https://www.bilibili.com/"
                                : "https://www.youtube.com/";
                            string localStreamUrl = _streamProxy.StartOrUpdateRoute(urls[0].Trim(), refHdr, null, proxyUrl);
                            if (!string.IsNullOrEmpty(localStreamUrl))
                            {
                                CompleteSuccess(new VrOnlineResolvedMedia
                                {
                                    OriginalUrl = url,
                                    LocalMediaPath = localStreamUrl,
                                    DisplayTitle = title,
                                    SourceSite = site + "·秒播",
                                    HasProjectionHint = hasVrHint,
                                    SuggestedProjection = hintedProj,
                                    SuggestedStereo = hintedStereo,
                                    WasFromCache = false
                                });
                                return;
                            }
                        }
                    }
                }

                // 4. 拉取最高 8K (4320p 60fps) DASH 满血原画流：
                // 关键修正：必须先优先匹配 4K/8K (height>=2160 && height<=4320)，避免 YouTube 的 avc1 1080p 拦截掉 4K/8K VP9/AV1 原画！
                UpdateProgress($"正在拉取最高 8K/4K 60fps 满血原画流 {site}：{Shorten(title, 22)}...", 0.26f);
                string outTemplate = Path.Combine(_cacheDir, key + ".%(ext)s");

                var dlArgs = new StringBuilder();
                dlArgs.Append("--encoding utf-8 --no-playlist --newline --concurrent-fragments 16 --buffer-size 16M --http-chunk-size 10M --merge-output-format mp4 ");
                dlArgs.Append("-f \"bestvideo[height>=2160][height<=4320][vcodec^=hev1]+bestaudio[acodec^=mp4a]/bestvideo[height>=2160][height<=4320][vcodec^=hvc1]+bestaudio[acodec^=mp4a]/bestvideo[height>=2160][height<=4320]+bestaudio/bestvideo[vcodec^=hev1][height<=4320]+bestaudio[acodec^=mp4a]/bestvideo[vcodec^=hvc1][height<=4320]+bestaudio[acodec^=mp4a]/bestvideo[vcodec^=avc1][height<=4320]+bestaudio[acodec^=mp4a]/bestvideo[height<=4320]+bestaudio/best\" ");
                dlArgs.Append("--write-subs --write-auto-subs --sub-langs \"zh-Hans,zh-CN,zh,en\" --convert-subs srt ");
                AppendCommonYtDlpFlags(dlArgs, proxyUrl, ffmpegDir);
                dlArgs.Append("-o \"").Append(outTemplate).Append("\" -- \"").Append(url).Append('"');

                int dlExit = RunToolCapture(ytdlp, dlArgs.ToString(), out _, out string dlErr, line =>
                {
                    Match m = Regex.Match(line, @"\[download\]\s+(\d+(?:\.\d+)?)%\s+of\s+([^\s]+)(?:\s+at\s+([^\s]+))?");
                    if (m.Success && float.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pct))
                    {
                        string sizeStr = m.Groups[2].Value;
                        string spdStr = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;
                        float mapped = 0.18f + (pct / 100f) * 0.68f;
                        UpdateProgress($"下载 {site} {pct:F0}% ({sizeStr} {spdStr}) · {Shorten(title, 20)}", mapped);
                    }
                    else if (line.Contains("[Merger]") || line.Contains("Merging formats"))
                    {
                        UpdateProgress($"正在高速封装音视频流：{Shorten(title, 24)}...", 0.88f);
                    }
                });

                if (_cancelRequested)
                {
                    CompleteError("已取消下载");
                    return;
                }

                if (dlExit != 0 || !File.Exists(cachedMp4))
                {
                    string hint = string.IsNullOrWhiteSpace(dlErr) ? $"退出码 {dlExit}" : ExtractUsefulError(dlErr);
                    CompleteError($"{site} 解析/下载失败：{hint}");
                    return;
                }

                // 5. 若下载到了 VP9/AV1（YouTube 4K/8K VR180 常见），调用 RTX 4070 SUPER NVDEC + Ada 第八代 HEVC NVENC 满血硬件转码
                if (!string.IsNullOrEmpty(ffmpeg))
                {
                    string ffprobe = Path.Combine(ffmpegDir, "ffprobe.exe");
                    if (File.Exists(ffprobe))
                    {
                        RunToolCapture(ffprobe, $"-v error -select_streams v:0 -show_entries stream=codec_name,width -of csv=p=0 \"{cachedMp4}\"", out string probeOut, out _, null);
                        string codecInfo = (probeOut ?? string.Empty).Trim().ToLowerInvariant();
                        bool isNativeHardwareFriendly = codecInfo.StartsWith("h264") || codecInfo.StartsWith("hevc");
                        if (!isNativeHardwareFriendly && !string.IsNullOrEmpty(codecInfo))
                        {
                            string[] cparts = codecInfo.Split(',');
                            int parsedWidth = 0;
                            if (cparts.Length >= 2) int.TryParse(cparts[1].Trim(), out parsedWidth);
                            UpdateProgress($"检测到 {cparts[0].ToUpperInvariant()} ({parsedWidth}w)，启动 RTX 4070S 纯显存 NVDEC→NVENC 极速硬编...", 0.91f);
                            string transOut = Path.Combine(_cacheDir, key + "_nvenc.mp4");
                            bool useHevc = parsedWidth >= 2560;
                            // 4K/8K 采用 p4 极速高质量档 + 纯 CUDA 显存直通（零 GPU->CPU->GPU 搬运，提速 3x！）
                            string encoderFlags = useHevc
                                ? "hevc_nvenc -preset p4 -tune hq -rc vbr -cq 17 -spatial-aq 1 -temporal-aq 1"
                                : "h264_nvenc -preset p4 -tune hq -rc vbr -cq 17 -spatial-aq 1 -temporal-aq 1";
                            string ffCudaArgs = $"-y -hwaccel cuda -hwaccel_output_format cuda -i \"{cachedMp4}\" -c:v {encoderFlags} -c:a aac -b:a 256k -movflags +faststart \"{transOut}\"";
                            int encExit = RunToolCapture(ffmpeg, ffCudaArgs, out _, out _, null);
                            if (encExit != 0 || !File.Exists(transOut) || new FileInfo(transOut).Length <= 100 * 1024)
                            {
                                // Fallback for 10-bit/unusual pixel formats needing software surface conversion
                                string ffFallbackArgs = $"-y -hwaccel cuda -i \"{cachedMp4}\" -c:v {encoderFlags} -pix_fmt yuv420p -c:a aac -b:a 256k -movflags +faststart \"{transOut}\"";
                                encExit = RunToolCapture(ffmpeg, ffFallbackArgs, out _, out _, null);
                            }
                            if (encExit == 0 && File.Exists(transOut) && new FileInfo(transOut).Length > 100 * 1024)
                            {
                                File.Delete(cachedMp4);
                                File.Move(transOut, cachedMp4);
                            }
                            else if (File.Exists(transOut))
                            {
                                File.Delete(transOut);
                            }
                        }
                    }
                }

                // 6. 归一化外挂字幕文件名（匹配 key.srt，确保 VrSubtitleEngine 自动载入）
                NormalizeDownloadedSubtitle(key);

                // 7. 写入元数据并裁剪超额缓存
                var result = new VrOnlineResolvedMedia
                {
                    OriginalUrl = url,
                    LocalMediaPath = cachedMp4,
                    DisplayTitle = title,
                    SourceSite = site,
                    HasProjectionHint = hasVrHint,
                    SuggestedProjection = hintedProj,
                    SuggestedStereo = hintedStereo,
                    WasFromCache = false
                };

                try
                {
                    File.WriteAllText(metaPath, JsonUtility.ToJson(result, true), new UTF8Encoding(false));
                }
                catch { }

                PruneCacheIfNeeded(cachedMp4);
                CompleteSuccess(result);
            }
            catch (Exception ex)
            {
                CompleteError($"在线解析异常：{ex.Message}");
            }
        }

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
