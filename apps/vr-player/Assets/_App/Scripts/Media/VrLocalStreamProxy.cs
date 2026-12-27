using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

namespace HvrApps.VrPlayer.Media
{
    /// <summary>
    /// 本地 16MB 并发预读缓冲 HTTP Range 流媒体中继代理（专为 D3D11VA / Unity 秒开 4K/8K 在线视频设计）：
    /// - 将上游 CDN 直链映射为 http://127.0.0.1:<port>/stream.mp4，自动注入 B 站 Referer / User-Agent / 系统代理；
    /// - 内置 16×1MB 滑动窗口内存块缓存 + 后台 3MB 并发预读（Prefetch），吸收网络抖动并实现 0ms 缓存命中与极速拖拽 Seek；
    /// - 完整透传 HTTP Range 字节范围请求（206 Partial Content），并自动兼容不支持 Range 的上游直链。
    /// </summary>
    public sealed class VrLocalStreamProxy : IDisposable
    {
        public const int BlockSizeBytes = 1024 * 1024; // 1 MB aligned prefetch block
        private const int MaxCachedBlocks = 16;        // 16 MB sliding window RAM cache
        private const int ReadAheadBlocks = 3;         // Always prefetch next 3 MB ahead asynchronously

        private sealed class CachedBlock
        {
            public byte[] Data;
            public long LastUsedTick;
        }

        private HttpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        private readonly object _routeLock = new object();
        private string _upstreamUrl = string.Empty;
        private string _referer = string.Empty;
        private string _userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        private string _proxyUrl = string.Empty;
        private int _port;
        private int _routeVersion;

        // Sliding-window prefetch block cache (reset cleanly whenever upstream route switches)
        private readonly object _cacheLock = new object();
        private readonly Dictionary<long, CachedBlock> _blocks = new Dictionary<long, CachedBlock>(MaxCachedBlocks + 4);
        private readonly HashSet<long> _inFlightBlocks = new HashSet<long>();
        private long _upstreamTotalLength = -1;
        private string _upstreamContentType = "video/mp4";
        private bool _upstreamRangeSupported;
        private long _cacheAccessCounter;
        private long _cacheHits;
        private long _cacheMisses;

        public string ActiveLocalUrl => _port > 0 ? $"http://127.0.0.1:{_port}/stream_{_routeVersion}.mp4" : string.Empty;
        public long CacheHitCount => Interlocked.Read(ref _cacheHits);
        public long CacheMissCount => Interlocked.Read(ref _cacheMisses);
        public int CachedBlockCount { get { lock (_cacheLock) return _blocks.Count; } }

        public string StartOrUpdateRoute(string upstreamUrl, string referer, string userAgent, string proxyUrl)
        {
            if (string.IsNullOrWhiteSpace(upstreamUrl))
            {
                return string.Empty;
            }

            try
            {
                ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 24);
                ServicePointManager.Expect100Continue = false;
            }
            catch { }

            EnsureListenerStarted();
            if (!_running || _port <= 0)
            {
                return string.Empty;
            }

            int ver;
            lock (_routeLock)
            {
                _upstreamUrl = upstreamUrl;
                _referer = referer ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(userAgent))
                {
                    _userAgent = userAgent;
                }
                _proxyUrl = proxyUrl ?? string.Empty;
                _routeVersion++;
                ver = _routeVersion;
            }

            lock (_cacheLock)
            {
                _blocks.Clear();
                _inFlightBlocks.Clear();
                _upstreamTotalLength = -1;
                _upstreamContentType = "video/mp4";
                _upstreamRangeSupported = false;
            }
            Interlocked.Exchange(ref _cacheHits, 0);
            Interlocked.Exchange(ref _cacheMisses, 0);

            // Kick off immediate background probe + block-0 prefetch so first frame opens faster!
            ThreadPool.QueueUserWorkItem(_ => ProbeAndWarmRoute(ver));
            return ActiveLocalUrl;
        }

        public void Dispose()
        {
            _running = false;
            try
            {
                if (_listener != null)
                {
                    _listener.Stop();
                    _listener.Close();
                    _listener = null;
                }
            }
            catch { }
            lock (_cacheLock)
            {
                _blocks.Clear();
                _inFlightBlocks.Clear();
            }
        }

        private void EnsureListenerStarted()
        {
            if (_running && _listener != null && _listener.IsListening)
            {
                return;
            }

            try
            {
                _port = FindFreeTcpPort();
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
                _listener.Start();
                _running = true;

                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "HvrLocalStreamProxy"
                };
                _acceptThread.Start();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VrLocalStreamProxy] 启动本地 HTTP 中继失败：{ex.Message}");
                _running = false;
                _port = 0;
            }
        }

        private void AcceptLoop()
        {
            while (_running && _listener != null && _listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = _listener.GetContext();
                    ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void GetRouteSnapshot(out int ver, out string upstream, out string referer, out string ua, out string proxyUrl)
        {
            lock (_routeLock)
            {
                ver = _routeVersion;
                upstream = _upstreamUrl;
                referer = _referer;
                ua = _userAgent;
                proxyUrl = _proxyUrl;
            }
        }

        private HttpWebRequest CreateUpstreamRequest(string upstream, string method, string referer, string ua, string proxyUrl)
        {
            var req = (HttpWebRequest)WebRequest.Create(upstream);
            req.Method = method;
            req.UserAgent = ua;
            req.AllowAutoRedirect = true;
            req.KeepAlive = true;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 30000;
            if (!string.IsNullOrEmpty(referer)) req.Referer = referer;
            if (!string.IsNullOrEmpty(proxyUrl)) req.Proxy = new WebProxy(proxyUrl);
            return req;
        }

        private bool EnsureUpstreamMetadata(int expectedVer, out long totalLen, out string contentType, out bool rangeOk)
        {
            lock (_cacheLock)
            {
                if (_upstreamTotalLength > 0)
                {
                    totalLen = _upstreamTotalLength;
                    contentType = _upstreamContentType;
                    rangeOk = _upstreamRangeSupported;
                    return true;
                }
            }

            GetRouteSnapshot(out int curVer, out string upstream, out string referer, out string ua, out string proxyUrl);
            totalLen = -1;
            contentType = "video/mp4";
            rangeOk = false;
            if (curVer != expectedVer || string.IsNullOrEmpty(upstream)) return false;

            try
            {
                var req = CreateUpstreamRequest(upstream, "GET", referer, ua, proxyUrl);
                req.AddRange(0, Math.Min(BlockSizeBytes - 1, 1024 * 1024 - 1));
                using (var upResp = (HttpWebResponse)req.GetResponse())
                {
                    string ct = string.IsNullOrEmpty(upResp.ContentType) ? "video/mp4" : upResp.ContentType;
                    long parsedTotal = -1;
                    bool isPartial = upResp.StatusCode == HttpStatusCode.PartialContent;
                    string cr = upResp.Headers["Content-Range"];
                    if (isPartial && !string.IsNullOrEmpty(cr))
                    {
                        int slash = cr.LastIndexOf('/');
                        if (slash > 0 && long.TryParse(cr.Substring(slash + 1).Trim(), out long tot) && tot > 0)
                        {
                            parsedTotal = tot;
                        }
                    }
                    else if (upResp.ContentLength > 0)
                    {
                        parsedTotal = upResp.ContentLength;
                    }

                    if (isPartial && parsedTotal > 0)
                    {
                        byte[] firstBlock = ReadAllBytes(upResp.GetResponseStream(), BlockSizeBytes);
                        lock (_cacheLock)
                        {
                            if (curVer == _routeVersion)
                            {
                                _upstreamTotalLength = parsedTotal;
                                _upstreamContentType = ct;
                                _upstreamRangeSupported = true;
                                if (firstBlock != null && firstBlock.Length > 0)
                                {
                                    StoreBlockLocked(0, firstBlock);
                                }
                                totalLen = _upstreamTotalLength;
                                contentType = _upstreamContentType;
                                rangeOk = true;
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        private void ProbeAndWarmRoute(int ver)
        {
            if (!_running) return;
            if (EnsureUpstreamMetadata(ver, out long totalLen, out _, out bool rangeOk) && rangeOk && totalLen > BlockSizeBytes)
            {
                SchedulePrefetch(ver, 1, totalLen);
            }
        }

        private void SchedulePrefetch(int ver, long startBlock, long totalLen)
        {
            long maxBlock = (totalLen - 1) / BlockSizeBytes;
            for (int i = 0; i < ReadAheadBlocks; i++)
            {
                long bIdx = startBlock + i;
                if (bIdx < 0 || bIdx > maxBlock) break;
                bool needFetch = false;
                lock (_cacheLock)
                {
                    if (!_blocks.ContainsKey(bIdx) && !_inFlightBlocks.Contains(bIdx))
                    {
                        _inFlightBlocks.Add(bIdx);
                        needFetch = true;
                    }
                }
                if (needFetch)
                {
                    long capturedIdx = bIdx;
                    ThreadPool.QueueUserWorkItem(_ => FetchBlockIntoCache(ver, capturedIdx, totalLen));
                }
            }
        }

        private byte[] FetchBlockIntoCache(int expectedVer, long blockIdx, long totalLen)
        {
            try
            {
                GetRouteSnapshot(out int curVer, out string upstream, out string referer, out string ua, out string proxyUrl);
                if (!_running || curVer != expectedVer || string.IsNullOrEmpty(upstream)) return null;

                long from = blockIdx * BlockSizeBytes;
                if (from >= totalLen) return null;
                long to = Math.Min(totalLen - 1, from + BlockSizeBytes - 1);
                int expectedLen = (int)(to - from + 1);

                var req = CreateUpstreamRequest(upstream, "GET", referer, ua, proxyUrl);
                req.AddRange(from, to);
                using (var upResp = (HttpWebResponse)req.GetResponse())
                {
                    if (upResp.StatusCode != HttpStatusCode.PartialContent && upResp.StatusCode != HttpStatusCode.OK)
                    {
                        return null;
                    }
                    byte[] data = ReadAllBytes(upResp.GetResponseStream(), expectedLen);
                    if (data == null || data.Length == 0) return null;

                    lock (_cacheLock)
                    {
                        if (expectedVer == _routeVersion)
                        {
                            StoreBlockLocked(blockIdx, data);
                        }
                    }
                    return data;
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                lock (_cacheLock)
                {
                    _inFlightBlocks.Remove(blockIdx);
                    Monitor.PulseAll(_cacheLock);
                }
            }
        }

        private byte[] GetOrFetchBlock(int expectedVer, long blockIdx, long totalLen)
        {
            while (_running)
            {
                bool shouldFetch = false;
                lock (_cacheLock)
                {
                    if (_blocks.TryGetValue(blockIdx, out CachedBlock hit))
                    {
                        hit.LastUsedTick = ++_cacheAccessCounter;
                        Interlocked.Increment(ref _cacheHits);
                        return hit.Data;
                    }
                    if (_inFlightBlocks.Contains(blockIdx))
                    {
                        Monitor.Wait(_cacheLock, 250);
                        continue;
                    }
                    _inFlightBlocks.Add(blockIdx);
                    shouldFetch = true;
                }

                if (shouldFetch)
                {
                    Interlocked.Increment(ref _cacheMisses);
                    return FetchBlockIntoCache(expectedVer, blockIdx, totalLen);
                }
            }
            return null;
        }

        private void StoreBlockLocked(long blockIdx, byte[] data)
        {
            _blocks[blockIdx] = new CachedBlock
            {
                Data = data,
                LastUsedTick = ++_cacheAccessCounter
            };
            while (_blocks.Count > MaxCachedBlocks)
            {
                long oldestKey = -1;
                long oldestTick = long.MaxValue;
                foreach (var kv in _blocks)
                {
                    if (kv.Value.LastUsedTick < oldestTick)
                    {
                        oldestTick = kv.Value.LastUsedTick;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey >= 0) _blocks.Remove(oldestKey);
                else break;
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            GetRouteSnapshot(out int curVer, out string upstream, out string referer, out string ua, out string proxyUrl);
            HttpListenerResponse resp = ctx.Response;
            if (string.IsNullOrEmpty(upstream))
            {
                resp.StatusCode = 404;
                try { resp.Close(); } catch { }
                return;
            }

            try
            {
                bool isHead = string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);
                string rangeHeader = ctx.Request.Headers["Range"];

                // Fast path: serve from 16MB read-ahead RAM block cache when upstream supports HTTP Range!
                if (EnsureUpstreamMetadata(curVer, out long totalLen, out string contentType, out bool rangeOk) && rangeOk && totalLen > 0)
                {
                    long reqStart = 0;
                    long reqEnd = totalLen - 1;
                    bool hasRange = TryParseRange(rangeHeader, totalLen, out reqStart, out reqEnd);

                    resp.ContentType = contentType;
                    resp.AddHeader("Accept-Ranges", "bytes");
                    long sendLen = reqEnd - reqStart + 1;
                    if (hasRange)
                    {
                        resp.StatusCode = 206;
                        resp.AddHeader("Content-Range", $"bytes {reqStart}-{reqEnd}/{totalLen}");
                    }
                    else
                    {
                        resp.StatusCode = 200;
                    }
                    resp.ContentLength64 = sendLen;

                    if (!isHead)
                    {
                        long pos = reqStart;
                        while (_running && pos <= reqEnd)
                        {
                            long blockIdx = pos / BlockSizeBytes;
                            int offsetInBlock = (int)(pos % BlockSizeBytes);

                            // Keep 3 MB prefetched ahead of playback position!
                            SchedulePrefetch(curVer, blockIdx + 1, totalLen);

                            byte[] block = GetOrFetchBlock(curVer, blockIdx, totalLen);
                            if (block == null || offsetInBlock >= block.Length) break;

                            int avail = block.Length - offsetInBlock;
                            int toWrite = (int)Math.Min(avail, reqEnd - pos + 1);
                            resp.OutputStream.Write(block, offsetInBlock, toWrite);
                            pos += toWrite;
                        }
                    }
                    return;
                }

                // Fallback direct passthrough for servers without Range / Content-Length
                var req = CreateUpstreamRequest(upstream, ctx.Request.HttpMethod, referer, ua, proxyUrl);
                if (!string.IsNullOrEmpty(rangeHeader))
                {
                    ApplyRangeHeader(req, rangeHeader);
                }

                using (var upResp = (HttpWebResponse)req.GetResponse())
                {
                    resp.StatusCode = (int)upResp.StatusCode;
                    resp.ContentType = string.IsNullOrEmpty(upResp.ContentType) ? "video/mp4" : upResp.ContentType;
                    if (upResp.ContentLength >= 0) resp.ContentLength64 = upResp.ContentLength;
                    string contentRange = upResp.Headers["Content-Range"];
                    if (!string.IsNullOrEmpty(contentRange)) resp.AddHeader("Content-Range", contentRange);
                    resp.AddHeader("Accept-Ranges", "bytes");

                    if (!isHead)
                    {
                        using (Stream inStream = upResp.GetResponseStream())
                        {
                            if (inStream != null)
                            {
                                byte[] buffer = new byte[256 * 1024];
                                int read;
                                while (_running && (read = inStream.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    resp.OutputStream.Write(buffer, 0, read);
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // 客户端拖拽 Seek 中断旧连接属于正常现象
            }
            finally
            {
                try { resp.OutputStream.Close(); } catch { }
                try { resp.Close(); } catch { }
            }
        }

        private static bool TryParseRange(string rangeHeader, long totalLen, out long from, out long to)
        {
            from = 0;
            to = totalLen - 1;
            if (string.IsNullOrWhiteSpace(rangeHeader)) return false;
            string trimmed = rangeHeader.Trim();
            if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
            string spec = trimmed.Substring(6).Split(',')[0].Trim();
            string[] parts = spec.Split('-');
            if (parts.Length != 2) return false;

            if (string.IsNullOrEmpty(parts[0]))
            {
                // Suffix range "bytes=-500"
                if (long.TryParse(parts[1], out long suffix) && suffix > 0)
                {
                    from = Math.Max(0, totalLen - suffix);
                    to = totalLen - 1;
                    return true;
                }
                return false;
            }

            if (long.TryParse(parts[0], out long parsedFrom) && parsedFrom >= 0 && parsedFrom < totalLen)
            {
                from = parsedFrom;
                if (!string.IsNullOrEmpty(parts[1]) && long.TryParse(parts[1], out long parsedTo))
                {
                    to = Math.Min(totalLen - 1, Math.Max(from, parsedTo));
                }
                else
                {
                    to = totalLen - 1;
                }
                return true;
            }
            return false;
        }

        private static byte[] ReadAllBytes(Stream stream, int initialCapacity)
        {
            if (stream == null) return null;
            using (stream)
            using (var ms = new MemoryStream(Math.Max(4096, Math.Min(initialCapacity, BlockSizeBytes))))
            {
                byte[] buf = new byte[128 * 1024];
                int read;
                while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }

        private static void ApplyRangeHeader(HttpWebRequest req, string rangeHeader)
        {
            string trimmed = rangeHeader.Trim();
            if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return;
            string spec = trimmed.Substring(6).Split(',')[0].Trim();
            string[] parts = spec.Split('-');
            if (parts.Length != 2) return;

            if (long.TryParse(parts[0], out long from))
            {
                if (!string.IsNullOrEmpty(parts[1]) && long.TryParse(parts[1], out long to))
                {
                    req.AddRange(from, to);
                }
                else
                {
                    req.AddRange(from);
                }
            }
        }

        private static int FindFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
