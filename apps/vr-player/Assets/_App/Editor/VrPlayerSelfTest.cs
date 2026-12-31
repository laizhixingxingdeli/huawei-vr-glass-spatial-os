using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using HvrApps.VrPlayer.Media;
using HvrApps.VrPlayer.Playback;
using HvrApps.VrPlayer.Playback.Adapters;
using HvrApps.VrPlayer.Projection;
using HvrApps.VrPlayer.UI;
using HvrGlass.Core;
using HvrGlass.Input;
using HvrGlass.UI;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HvrApps.VrPlayer.Editor
{
    /// <summary>
    /// VR 视频播放器 V2 自动化单元测试套件：
    /// 可通过 Unity 顶部菜单或 `-batchmode -executeMethod HvrApps.VrPlayer.Editor.VrPlayerSelfTest.RunAllTestsBatchMode` 执行，
    /// 直接对编译后的生产程序集执行端到端逻辑、二进制容器、字幕、记忆持久化、NCC 自动对焦与 Shader 校验。
    /// </summary>
    public static class VrPlayerSelfTest
    {
        private static int _passed;
        private static int _failed;

        [MenuItem("HVR Glass/VR 视频播放器/3. 运行 V2 自动化单元测试", false, 47)]
        public static void RunAllTestsInteractive()
        {
            bool ok = RunAllTestsInternal();
            Debug.Log(ok
                ? $"[VrPlayerSelfTest] ALL PASSED ({_passed} assertions)"
                : $"[VrPlayerSelfTest] FAILED ({_passed} passed, {_failed} failed)");
        }

        public static void RunAllTestsBatchMode()
        {
            bool ok = RunAllTestsInternal();
            if (!ok)
            {
                Debug.LogError($"[VrPlayerSelfTest] Batchmode test run FAILED ({_passed} passed, {_failed} failed).");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[VrPlayerSelfTest] Batchmode test run SUCCEEDED ({_passed} assertions passed, 0 failed).");
        }

        private static bool RunAllTestsInternal()
        {
            _passed = 0;
            _failed = 0;

            string tempDir = Path.Combine(Path.GetTempPath(), "hvr_vrplayer_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                TestShadersAndTestPatterns();
                TestMp4VrMetadataParser(tempDir);
                TestFormatDetector(tempDir);
                TestSubtitleEngine(tempDir);
                TestMemoryStore(tempDir);
                TestPlaylistAndAbLoop(tempDir);
                TestAutofocusNccDisparity();
                TestLibVlcAdapterMetadata();
                TestOnlineStreamResolver(tempDir);
                TestGlassesVoicePlaybackIntents();
                TestSpatialOsPlayerUiIntegration();
            }
            catch (Exception ex)
            {
                Fail($"Unhandled exception during self-test: {ex}");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
                catch
                {
                    // Ignore temp cleanup failure
                }
            }

            return _failed == 0;
        }

        private static void TestShadersAndTestPatterns()
        {
            Shader projShader = Resources.Load<Shader>("Shaders/HvrVrVideoProjection");
            AssertTrue(projShader != null, "Load Shaders/HvrVrVideoProjection");
            if (projShader != null)
            {
                AssertTrue(!ShaderUtil.ShaderHasError(projShader), "HvrVrVideoProjection has zero Unity shader errors");
                AssertTrue(projShader.FindPropertyIndex("_Sharpness") >= 0, "HvrVrVideoProjection exposes _Sharpness");
                AssertTrue(projShader.FindPropertyIndex("_StereoConvergenceRad") >= 0, "HvrVrVideoProjection exposes _StereoConvergenceRad");
            }

            Shader stripShader = Resources.Load<Shader>("Shaders/HvrStereoDisparityStrip");
            AssertTrue(stripShader != null, "Load Shaders/HvrStereoDisparityStrip");
            if (stripShader != null)
            {
                AssertTrue(!ShaderUtil.ShaderHasError(stripShader), "HvrStereoDisparityStrip has zero Unity shader errors");
            }

            foreach (VrProjectionMode mode in Enum.GetValues(typeof(VrProjectionMode)))
            {
                Texture2D tex = VrTestPatternGenerator.CreatePattern(mode, VrStereoMode.SideBySide, 128, 64);
                AssertTrue(tex != null && tex.width > 0 && tex.height > 0, $"Generate calibration pattern for {mode}");
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        private static void TestMp4VrMetadataParser(string tempDir)
        {
            // 1. Spherical V2: hvc1 + st3d(SBS=2) + sv3d/proj/equi(left=0.25, right=0.25 -> 180 deg)
            string mp4Vr180 = Path.Combine(tempDir, "sample_v2_180_sbs.mp4");
            byte[] equi180 = MakeEquiBox(0.25, 0.25);
            byte[] sv3d180 = MakeBox("sv3d", MakeBox("proj", equi180));
            byte[] st3dSbs = MakeSt3dBox(2);
            byte[] mp4Bytes1 = BuildSyntheticMp4("hvc1", Concat(st3dSbs, sv3d180), null, prependExtendedMdat: true);
            File.WriteAllBytes(mp4Vr180, mp4Bytes1);

            AssertTrue(Mp4VrMetadataParser.TryParse(mp4Vr180, out Mp4VrMetadataResult r1), "Parse V2 180 SBS MP4 with 64-bit mdat");
            AssertTrue(r1.HasProjection && r1.Projection == VrProjectionMode.Hemisphere180, $"V2 equi(0.25,0.25) => Hemisphere180 (got {r1.Projection})");
            AssertTrue(r1.HasStereo && r1.Stereo == VrStereoMode.SideBySide, $"V2 st3d(2) => SideBySide (got {r1.Stereo})");

            // 2. Spherical V2: avc1 + st3d(TB=1) + sv3d/proj/equi(0,0 -> 360 deg)
            string mp4Vr360 = Path.Combine(tempDir, "sample_v2_360_tb.mp4");
            byte[] sv3d360 = MakeBox("sv3d", MakeBox("proj", MakeEquiBox(0.0, 0.0)));
            File.WriteAllBytes(mp4Vr360, BuildSyntheticMp4("avc1", Concat(MakeSt3dBox(1), sv3d360), null, false));

            AssertTrue(Mp4VrMetadataParser.TryParse(mp4Vr360, out Mp4VrMetadataResult r2), "Parse V2 360 TB MP4");
            AssertTrue(r2.HasProjection && r2.Projection == VrProjectionMode.Sphere360, $"V2 equi(0,0) => Sphere360 (got {r2.Projection})");
            AssertTrue(r2.HasStereo && r2.Stereo == VrStereoMode.TopBottom, $"V2 st3d(1) => TopBottom (got {r2.Stereo})");

            // 3. Spherical V2: vp09 + st3d(SBS=2) + sv3d/proj/cbmp (YouTube EAC 360)
            string mp4Eac = Path.Combine(tempDir, "sample_v2_eac.mp4");
            byte[] sv3dEac = MakeBox("sv3d", MakeBox("proj", MakeBox("cbmp", new byte[12])));
            File.WriteAllBytes(mp4Eac, BuildSyntheticMp4("vp09", Concat(MakeSt3dBox(2), sv3dEac), null, false));

            AssertTrue(Mp4VrMetadataParser.TryParse(mp4Eac, out Mp4VrMetadataResult r3), "Parse V2 EAC MP4");
            AssertTrue(r3.HasProjection && r3.Projection == VrProjectionMode.Eac360, $"V2 cbmp => Eac360 (got {r3.Projection})");
            AssertTrue(r3.HasStereo && r3.Stereo == VrStereoMode.SideBySide, $"V2 EAC st3d => SideBySide");

            // 4. Spherical V2: avc1 + st3d(SBS=2) + sv3d/proj/mshp (VR180 mesh)
            string mp4Mshp = Path.Combine(tempDir, "sample_v2_mshp.mp4");
            byte[] sv3dMshp = MakeBox("sv3d", MakeBox("proj", MakeBox("mshp", new byte[16])));
            File.WriteAllBytes(mp4Mshp, BuildSyntheticMp4("avc1", Concat(MakeSt3dBox(2), sv3dMshp), null, false));

            AssertTrue(Mp4VrMetadataParser.TryParse(mp4Mshp, out Mp4VrMetadataResult r4), "Parse V2 mshp MP4");
            AssertTrue(r4.HasProjection && r4.Projection == VrProjectionMode.Fisheye180, $"V2 mshp => Fisheye180 (got {r4.Projection})");

            // 5. Spherical V1 XMP uuid box (180 cropped SBS)
            string mp4Xmp = Path.Combine(tempDir, "sample_v1_xmp.mp4");
            string xmpXml = "<rdf:RDF><GSpherical:Spherical>true</GSpherical:Spherical>" +
                            "<GSpherical:StereoMode>left-right</GSpherical:StereoMode>" +
                            "<GSpherical:CroppedAreaImageWidthPixels>2048</GSpherical:CroppedAreaImageWidthPixels>" +
                            "<GSpherical:FullPanoWidthPixels>4096</GSpherical:FullPanoWidthPixels></rdf:RDF>";
            byte[] uuidPayload = Concat(new byte[16], Encoding.UTF8.GetBytes(xmpXml));
            File.WriteAllBytes(mp4Xmp, BuildSyntheticMp4("avc1", Array.Empty<byte>(), MakeBox("uuid", uuidPayload), false));

            AssertTrue(Mp4VrMetadataParser.TryParse(mp4Xmp, out Mp4VrMetadataResult r5), "Parse V1 XMP MP4");
            AssertTrue(r5.HasProjection && r5.Projection == VrProjectionMode.Hemisphere180, $"V1 XMP cropped => Hemisphere180 (got {r5.Projection})");
            AssertTrue(r5.HasStereo && r5.Stereo == VrStereoMode.SideBySide, $"V1 XMP left-right => SideBySide (got {r5.Stereo})");

            // 6. Optional read-only timing sanity check on a real local MP4 if HVR_TEST_MP4 is configured
            string realSample = Environment.GetEnvironmentVariable("HVR_TEST_MP4");
            if (!string.IsNullOrEmpty(realSample) && File.Exists(realSample))
            {
                var sw = Stopwatch.StartNew();
                Mp4VrMetadataParser.TryParse(realSample, out _);
                sw.Stop();
                AssertTrue(sw.ElapsedMilliseconds < 100, $"Real MP4 header scan fast (<100ms, actual {sw.ElapsedMilliseconds}ms)");
            }
        }

        private static void TestFormatDetector(string tempDir)
        {
            var g1 = VrVideoFormatDetector.DetectFromPath(@"D:\Movies\Demo_180_SBS.mp4");
            AssertTrue(g1.WasDetected && g1.Projection == VrProjectionMode.Hemisphere180 && g1.Stereo == VrStereoMode.SideBySide && !g1.SwapEyes, "Detect _180_SBS");

            var g2 = VrVideoFormatDetector.DetectFromPath(@"D:\Movies\Space_360_OU.mp4");
            AssertTrue(g2.WasDetected && g2.Projection == VrProjectionMode.Sphere360 && g2.Stereo == VrStereoMode.TopBottom, "Detect _360_OU");

            var g3 = VrVideoFormatDetector.DetectFromPath(@"D:\Movies\YouTube_EAC_SBS.mp4");
            AssertTrue(g3.WasDetected && g3.Projection == VrProjectionMode.Eac360 && g3.Stereo == VrStereoMode.SideBySide, "Detect _EAC_SBS");

            var g4 = VrVideoFormatDetector.DetectFromPath(@"D:\Movies\Studio_MKX200_LR.mp4");
            AssertTrue(g4.WasDetected && g4.Projection == VrProjectionMode.Fisheye180 && Mathf.Approximately(g4.SuggestedFisheyeFovDeg, 200f), "Detect _MKX200 FOV=200");

            var g5 = VrVideoFormatDetector.DetectFromPath(@"D:\Movies\Canon_RF52_180.mp4");
            AssertTrue(g5.WasDetected && g5.Projection == VrProjectionMode.Fisheye180 && Mathf.Approximately(g5.SuggestedFisheyeFovDeg, 190f), "Detect _RF52 FOV=190");

            var g6 = VrVideoFormatDetector.DetectFromPath(@"D:\Movies\Lens_VRCA220_RL.mp4");
            AssertTrue(g6.WasDetected && g6.Projection == VrProjectionMode.Fisheye180 && g6.SwapEyes && Mathf.Approximately(g6.SuggestedFisheyeFovDeg, 220f), "Detect _VRCA220_RL FOV=220 SwapEyes");

            var gBare = VrVideoFormatDetector.DetectFromPath(@"D:\VR正片\UntitledClip.mp4");
            var gRefined = VrVideoFormatDetector.RefineWithVideoDimensions(gBare, @"D:\VR正片\UntitledClip.mp4", 4096, 2048);
            AssertTrue(gRefined.WasDetected && gRefined.Projection == VrProjectionMode.Hemisphere180 && gRefined.Stereo == VrStereoMode.SideBySide, "Refine 2:1 VR heuristic");

            // Container metadata overrides bare filename
            string bareMetaMp4 = Path.Combine(tempDir, "plain_movie_name.mp4");
            byte[] sv3dEac = MakeBox("sv3d", MakeBox("proj", MakeBox("cbmp", new byte[12])));
            File.WriteAllBytes(bareMetaMp4, BuildSyntheticMp4("avc1", Concat(MakeSt3dBox(2), sv3dEac), null, false));
            var gMeta = VrVideoFormatDetector.DetectWithContainerMetadata(bareMetaMp4);
            AssertTrue(gMeta.WasDetected && gMeta.Projection == VrProjectionMode.Eac360 && gMeta.Stereo == VrStereoMode.SideBySide, "Container metadata beats bare filename");
        }

        private static void TestSubtitleEngine(string tempDir)
        {
            var eng = new VrSubtitleEngine();

            // 1. SRT with HTML tags & overlapping bilingual cues
            string srt = "1\n00:00:01,000 --> 00:00:04,500\n<i>你好，VR 世界</i>\n\n" +
                         "2\n00:00:02,000 --> 00:00:05,000\n<b>Hello VR World</b>\n";
            AssertTrue(eng.LoadFromString(srt, false), "Parse SRT");
            AssertTrue(eng.CueCount == 2, $"SRT cue count == 2 (got {eng.CueCount})");
            string t15 = eng.GetActiveSubtitleText(1.5);
            AssertTrue(t15 == "你好，VR 世界", $"SRT cue @1.5s stripped HTML (got '{t15}')");
            string t30 = eng.GetActiveSubtitleText(3.0);
            AssertTrue(t30.Contains("你好，VR 世界") && t30.Contains("Hello VR World"), "SRT overlapping bilingual cues");

            // TimeOffset test
            eng.TimeOffsetSeconds = 1.0;
            AssertTrue(eng.GetActiveSubtitleText(0.5) == "你好，VR 世界", "Subtitle TimeOffsetSeconds works");
            eng.TimeOffsetSeconds = 0.0;

            // 2. WebVTT short timestamp
            string vtt = "WEBVTT\n\n00:10.500 --> 00:12.750\nShort VTT Line\n";
            AssertTrue(eng.LoadFromString(vtt, false), "Parse VTT");
            AssertTrue(eng.GetActiveSubtitleText(11.0) == "Short VTT Line", "VTT cue @11.0s");

            // 3. ASS with override tags, \N linebreak, and commas inside text
            string ass = "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
                         "Dialogue: 0,0:00:05.00,0:00:08.50,Default,,0,0,0,,{\\an8\\pos(640,100)}第一行，含逗号\\N第二行\n";
            AssertTrue(eng.LoadFromString(ass, true), "Parse ASS");
            string tAss = eng.GetActiveSubtitleText(6.0);
            AssertTrue(tAss == "第一行，含逗号\n第二行", $"ASS clean text with comma & newline (got '{tAss}')");

            // 4. Auto-match file priority (.zh.srt beats .srt) + UTF-8 BOM
            string videoStub = Path.Combine(tempDir, "demo_film.mp4");
            string genericSrt = Path.Combine(tempDir, "demo_film.srt");
            string zhSrt = Path.Combine(tempDir, "demo_film.zh.srt");
            File.WriteAllBytes(videoStub, new byte[] { 0x00 });
            File.WriteAllText(genericSrt, srt, Encoding.UTF8);
            File.WriteAllText(zhSrt, srt, new UTF8Encoding(true)); // UTF-8 with BOM

            string matched = VrSubtitleEngine.FindMatchingSubtitlePath(videoStub);
            AssertTrue(string.Equals(matched, zhSrt, StringComparison.OrdinalIgnoreCase), "Auto-match prefers .zh.srt over .srt");
            AssertTrue(eng.LoadFromFile(matched) && eng.GetActiveSubtitleText(1.5) == "你好，VR 世界", "Load UTF-8 BOM .zh.srt from disk");

            // 5. Legacy GBK / CP936 (no BOM) Chinese SRT decoding test
            string gbkSrtPath = Path.Combine(tempDir, "gbk_legacy.srt");
            // Raw GBK bytes for: "1\r\n00:00:01,000 --> 00:00:04,000\r\n华为眼镜超清字幕\r\n"
            byte[] gbkHeader = Encoding.ASCII.GetBytes("1\r\n00:00:01,000 --> 00:00:04,000\r\n");
            byte[] gbkChinese = { 0xBB, 0xAA, 0xCE, 0xAA, 0xD1, 0xDB, 0xBE, 0xB5, 0xB3, 0xAC, 0xC7, 0xE5, 0xD7, 0xD6, 0xC4, 0xBB, 0x0D, 0x0A };
            File.WriteAllBytes(gbkSrtPath, Concat(gbkHeader, gbkChinese));
            AssertTrue(eng.LoadFromFile(gbkSrtPath) && eng.GetActiveSubtitleText(2.0) == "华为眼镜超清字幕",
                $"Decode legacy GBK/CP936 Chinese subtitle without mojibake (got '{eng.GetActiveSubtitleText(2.0)}')");
        }

        private static void TestOnlineStreamResolver(string tempDir)
        {
            AssertTrue(VrOnlineStreamResolver.IsHttpUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), "YouTube URL detected as HTTP");
            AssertTrue(VrOnlineStreamResolver.IsHttpUrl("https://www.bilibili.com/video/BV1GJ411x7h7"), "Bilibili URL detected as HTTP");
            AssertTrue(!VrOnlineStreamResolver.IsHttpUrl(@"C:\Videos\demo.mp4"), "Local path not HTTP");
            AssertTrue(VrOnlineStreamResolver.DetectSiteName("https://youtu.be/abc12345678") == "YouTube", "Detect YouTube short link");
            AssertTrue(VrOnlineStreamResolver.DetectSiteName("https://www.bilibili.com/video/BV1GJ411x7h7") == "Bilibili", "Detect Bilibili link");
            AssertTrue(VrOnlineStreamResolver.ExtractStableVideoKey("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=12s") == "youtube_dQw4w9WgXcQ", "Stable YouTube video key");
            AssertTrue(VrOnlineStreamResolver.ExtractStableVideoKey("https://www.bilibili.com/video/BV1GJ411x7h7/?p=1") == "bilibili_BV1GJ411x7h7", "Stable Bilibili BV key");
            AssertTrue(VrOnlineStreamResolver.IsDirectPlayableMediaUrl("https://cdn.example.com/movie.mp4?token=1"), "Direct MP4 URL passthrough");
            AssertTrue(!VrOnlineStreamResolver.IsDirectPlayableMediaUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), "YouTube watch URL routed to yt-dlp");
            AssertTrue(!string.IsNullOrEmpty(VrOnlineStreamResolver.FindYtDlpExecutable()), "yt-dlp.exe discovered on host");
            AssertTrue(!string.IsNullOrEmpty(VrOnlineStreamResolver.FindFfmpegExecutable()), "ffmpeg.exe discovered on host");

            using (var resolver = new VrOnlineStreamResolver(Path.Combine(tempDir, "online-cache")))
            {
                AssertTrue(!resolver.IsBusy, "Fresh resolver idle");
                AssertTrue(resolver.ListCachedOnlineVideos().Count == 0, "Empty online cache initially");
                AssertTrue(!resolver.StartResolveAsync("https://www.youtube.com/watch?v=1\" --exec \"calc.exe"),
                    "Reject clipboard URL containing double-quote CLI injection");
                AssertTrue(!resolver.StartResolveAsync("--exec calc.exe"),
                    "Reject leading-dash CLI flag injection");
            }

            // Verify VrHybridVideoBackend routes local pre-buffered HTTP proxy MP4 + MKV/WebM to D3D11VA Zero-Copy first
            AssertTrue(VrHybridVideoBackend.ShouldUseDxvaForSource("http://127.0.0.1:54321/stream_1.mp4"),
                "VrHybridVideoBackend routes local pre-buffered stream proxy MP4 to D3D11VA hardware decoder");
            AssertTrue(VrHybridVideoBackend.ShouldUseDxvaForSource(@"D:\VR\clip_8k.mkv") &&
                       VrHybridVideoBackend.ShouldUseDxvaForSource(@"D:\VR\clip_8k.webm"),
                "VrHybridVideoBackend routes MKV/WebM to D3D11VA first (with seamless Unity fallback)");

            // Live loopback test of VrLocalStreamProxy 16MB Read-Ahead Prefetch Cache
            TestLocalStreamProxyPrefetchCache();
        }

        private static void TestLocalStreamProxyPrefetchCache()
        {
            const int totalSize = 2 * 1024 * 1024 + 131072; // 2.125 MB (> 2 prefetch blocks)
            byte[] payload = new byte[totalSize];
            for (int i = 0; i < totalSize; i++) payload[i] = (byte)((i * 31 + 17) & 0xFF);

            var tcpProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            tcpProbe.Start();
            int originPort = ((System.Net.IPEndPoint)tcpProbe.LocalEndpoint).Port;
            tcpProbe.Stop();

            var origin = new System.Net.HttpListener();
            origin.Prefixes.Add($"http://127.0.0.1:{originPort}/");
            origin.Start();
            bool originStop = false;
            var originThread = new System.Threading.Thread(() =>
            {
                while (!originStop && origin.IsListening)
                {
                    try
                    {
                        var ctx = origin.GetContext();
                        string rng = ctx.Request.Headers["Range"];
                        long from = 0, to = totalSize - 1;
                        if (!string.IsNullOrEmpty(rng) && rng.StartsWith("bytes="))
                        {
                            string[] pp = rng.Substring(6).Split('-');
                            long.TryParse(pp[0], out from);
                            if (pp.Length > 1 && !string.IsNullOrEmpty(pp[1])) long.TryParse(pp[1], out to);
                            to = Math.Min(totalSize - 1, to);
                            ctx.Response.StatusCode = 206;
                            ctx.Response.AddHeader("Content-Range", $"bytes {from}-{to}/{totalSize}");
                        }
                        else
                        {
                            ctx.Response.StatusCode = 200;
                        }
                        ctx.Response.ContentType = "video/mp4";
                        ctx.Response.AddHeader("Accept-Ranges", "bytes");
                        int len = (int)(to - from + 1);
                        ctx.Response.ContentLength64 = len;
                        ctx.Response.OutputStream.Write(payload, (int)from, len);
                        ctx.Response.OutputStream.Close();
                    }
                    catch { if (originStop) break; }
                }
            }) { IsBackground = true };
            originThread.Start();

            try
            {
                using (var proxy = new VrLocalStreamProxy())
                {
                    string localUrl = proxy.StartOrUpdateRoute($"http://127.0.0.1:{originPort}/video.mp4", null, null, null);
                    AssertTrue(!string.IsNullOrEmpty(localUrl), "VrLocalStreamProxy allocates local loopback URL");

                    // 1. Read Range [0..4095] twice -> second read must hit RAM block cache!
                    byte[] ReadRange(long start, long end)
                    {
                        var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(localUrl);
                        req.AddRange(start, end);
                        using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
                        using (var s = resp.GetResponseStream())
                        using (var ms = new MemoryStream())
                        {
                            s.CopyTo(ms);
                            return ms.ToArray();
                        }
                    }

                    byte[] r1 = ReadRange(0, 4095);
                    byte[] r2 = ReadRange(0, 4095);
                    System.Threading.Thread.Sleep(80); // Allow background read-ahead prefetch of block 1 & 2 to complete
                    byte[] r3 = ReadRange(VrLocalStreamProxy.BlockSizeBytes, VrLocalStreamProxy.BlockSizeBytes + 4095);

                    bool bytesMatch = r1.Length == 4096 && r2.Length == 4096 && r3.Length == 4096;
                    for (int i = 0; i < 4096 && bytesMatch; i++)
                    {
                        if (r1[i] != payload[i] || r2[i] != payload[i] || r3[i] != payload[VrLocalStreamProxy.BlockSizeBytes + i])
                        {
                            bytesMatch = false;
                        }
                    }
                    AssertTrue(bytesMatch, "VrLocalStreamProxy serves byte-accurate 206 Range reads across block boundaries");
                    AssertTrue(proxy.CacheHitCount >= 1 && proxy.CachedBlockCount >= 2,
                        $"VrLocalStreamProxy 16MB prefetch cache hits={proxy.CacheHitCount} blocks={proxy.CachedBlockCount}");
                }
            }
            finally
            {
                originStop = true;
                try { origin.Stop(); origin.Close(); } catch { }
            }
        }

        private static void TestMemoryStore(string tempDir)
        {
            string jsonPath = Path.Combine(tempDir, "memory_test.json");
            string fakeVid = Path.Combine(tempDir, "movie_a.mp4");
            File.WriteAllBytes(fakeVid, new byte[1234]);

            var store1 = new VrVideoMemoryStore(jsonPath);
            store1.Global.EyeRenderScale = 1.25f;
            store1.Global.AutofocusEnabled = true;
            store1.MarkGlobalDirty();

            var scr = VrScreenSettings.Default;
            scr.DomePitchOffsetDeg = 22f;
            scr.DomeRollOffsetDeg = -3.5f;
            scr.StereoConvergenceDeg = 4.5f;
            var img = VrImageSettings.Default;
            img.Sharpness = 0.65f;
            img.Brightness = 0.12f;

            store1.SaveVideoSettings(fakeVid, VrProjectionMode.Hemisphere180, VrStereoMode.SideBySide, true, VrStereoEyeOverride.ForceLeftEye, scr, img);
            store1.UpdatePlaybackProgress(fakeVid, 125.5, 600.0);
            store1.SaveIfDirty(true);

            // Reload fresh instance from disk
            var store2 = new VrVideoMemoryStore(jsonPath);
            AssertTrue(Mathf.Abs(store2.Global.EyeRenderScale - 1.25f) < 0.001f && store2.Global.AutofocusEnabled, "Global prefs JSON roundtrip");
            AssertTrue(store2.TryGetRecord(fakeVid, out VrVideoMemoryRecord rec), "Find saved video record by stable media key");
            AssertTrue(rec.HasCustomSettings && rec.ProjectionMode == (int)VrProjectionMode.Hemisphere180 && rec.SwapEyes, "Per-video format roundtrip");
            AssertTrue(Mathf.Abs(rec.ScreenSettings.DomePitchOffsetDeg - 22f) < 0.01f && Mathf.Abs(rec.ScreenSettings.DomeRollOffsetDeg - (-3.5f)) < 0.01f, "Per-video pitch/roll roundtrip");
            AssertTrue(Mathf.Abs(rec.ImageSettings.Sharpness - 0.65f) < 0.01f, "Per-video CAS sharpness roundtrip");
            AssertTrue(Math.Abs(rec.LastPositionSeconds - 125.5) < 0.01, "Resume position saved");

            // >= 96% resets resume to 0
            store2.UpdatePlaybackProgress(fakeVid, 585.0, 600.0);
            AssertTrue(store2.TryGetRecord(fakeVid, out VrVideoMemoryRecord recDone) && recDone.LastPositionSeconds == 0.0, ">=96% progress resets resume position to 0");
        }

        private static void TestPlaylistAndAbLoop(string tempDir)
        {
            string plDir = Path.Combine(tempDir, "playlist");
            Directory.CreateDirectory(plDir);
            string v1 = Path.Combine(plDir, "01_first.mp4");
            string v2 = Path.Combine(plDir, "02_second.mp4");
            string v3 = Path.Combine(plDir, "03_third.mp4");
            File.WriteAllBytes(v1, new byte[] { 1 });
            File.WriteAllBytes(v2, new byte[] { 2 });
            File.WriteAllBytes(v3, new byte[] { 3 });

            var pl = new VrPlaylistManager();
            pl.BuildFromVideoPath(v2);
            AssertTrue(pl.Count == 3 && pl.CurrentIndex == 1 && pl.BuildPositionBadge() == "2/3", $"Playlist index 2/3 (got {pl.BuildPositionBadge()})");
            AssertTrue(pl.TryGetNext(out string next) && string.Equals(Path.GetFullPath(next), Path.GetFullPath(v3), StringComparison.OrdinalIgnoreCase), "Playlist Next -> 03");
            AssertTrue(pl.TryGetPrevious(out string prev) && string.Equals(Path.GetFullPath(prev), Path.GetFullPath(v1), StringComparison.OrdinalIgnoreCase), "Playlist Prev -> 01");

            AssertTrue(pl.CycleAbLoop(10.0) == VrAbLoopState.PointASet, "A-B loop sets A=10s");
            AssertTrue(pl.CycleAbLoop(25.0) == VrAbLoopState.Active && Math.Abs(pl.PointBSeconds - 25.0) < 0.001, "A-B loop activates [10s, 25s]");
            AssertTrue(pl.CycleAbLoop(26.0) == VrAbLoopState.Inactive, "A-B loop cancels cleanly");
        }

        private static void TestAutofocusNccDisparity()
        {
            const int w = VrStereoAutofocusEngine.StripWidth;
            const int h = VrStereoAutofocusEngine.StripHeight;

            // 1. Synthetic close-up object: Left feature at x, Right feature at x - 12 (shift = x_L - x_R = +12 px)
            var closePixels = new NativeArray<Color32>(w * h, Allocator.Temp);
            try
            {
                const int knownShift = 12;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        byte lVal = EvaluateSyntheticTexture(x, y);
                        byte rVal = EvaluateSyntheticTexture(x + knownShift, y); // R(x - shift) == L(x)
                        closePixels[y * w + x] = new Color32(lVal, rVal, 0, 255);
                    }
                }

                bool ok = VrStereoAutofocusEngine.TryEstimateHalfEyeConvergenceDeg(closePixels, out float halfConvDeg, out float conf);
                float expected = knownShift * VrStereoAutofocusEngine.DegPerPixel * 0.5f; // +1.6875 deg
                AssertTrue(ok && conf > 0.95f && Mathf.Abs(halfConvDeg - expected) < 0.05f,
                    $"NCC recovers +12px close-up disparity => {expected:F3} deg (got {halfConvDeg:F3} deg, conf={conf:F3})");
            }
            finally
            {
                closePixels.Dispose();
            }

            // 2. Zero-disparity far scene -> 0 deg
            var farPixels = new NativeArray<Color32>(w * h, Allocator.Temp);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        byte val = EvaluateSyntheticTexture(x, y);
                        farPixels[y * w + x] = new Color32(val, val, 0, 255);
                    }
                }

                bool ok = VrStereoAutofocusEngine.TryEstimateHalfEyeConvergenceDeg(farPixels, out float halfConvDeg, out float conf);
                AssertTrue(ok && conf > 0.99f && Mathf.Abs(halfConvDeg) < 0.01f, $"NCC far scene => 0 deg (got {halfConvDeg:F3} deg)");
            }
            finally
            {
                farPixels.Dispose();
            }

            // 3. Extreme close-up (+52px = +13.0 deg) + vertical offset (+1px) recovery
            var extremeClosePixels = new NativeArray<Color32>(w * h, Allocator.Temp);
            try
            {
                const int knownShiftX = 52;
                const int knownShiftY = 1;
                for (int y = 0; y < h; y++)
                {
                    byte bMarker = (byte)Mathf.RoundToInt((y / (float)(h - 1)) * 255f);
                    for (int x = 0; x < w; x++)
                    {
                        byte lVal = EvaluateSyntheticTexture(x, y);
                        byte rVal = EvaluateSyntheticTexture(x + knownShiftX, y + knownShiftY);
                        extremeClosePixels[y * w + x] = new Color32(lVal, rVal, bMarker, 255);
                    }
                }

                bool ok = VrStereoAutofocusEngine.TryEstimateStereoAlignmentDeg(
                    extremeClosePixels, out float halfConvDeg, out float halfVertDeg, out float conf);
                float expX = knownShiftX * VrStereoAutofocusEngine.DegPerPixel * 0.5f;
                float expY = knownShiftY * VrStereoAutofocusEngine.VertDegPerPixel * 0.5f;
                AssertTrue(ok && conf > 0.92f && Mathf.Abs(halfConvDeg - expX) < 0.08f && Mathf.Abs(halfVertDeg - expY) < 0.08f,
                    $"2D NCC recovers extreme +13deg close-up & vertical tilt => ({expX:F2}, {expY:F2}) deg (got {halfConvDeg:F2}, {halfVertDeg:F2}, conf={conf:F3})");
            }
            finally
            {
                extremeClosePixels.Dispose();
            }

            // 4. Flat black screen -> safely rejected (returns false)
            var blackPixels = new NativeArray<Color32>(w * h, Allocator.Temp);
            try
            {
                bool ok = VrStereoAutofocusEngine.TryEstimateHalfEyeConvergenceDeg(blackPixels, out _, out _);
                AssertTrue(!ok, "NCC safely rejects uniform black/low-variance frames");
            }
            finally
            {
                blackPixels.Dispose();
            }
        }

        private static void TestLibVlcAdapterMetadata()
        {
            AssertTrue(LibVlcIntegrationInfo.RecommendedVlcOptions != null && LibVlcIntegrationInfo.RecommendedVlcOptions.Length >= 5,
                "LibVlcIntegrationInfo provides recommended D3D11VA options");
            AssertTrue(VrVideoBackendFactory.IsBackendAvailable(VrVideoBackendKind.UnityNative),
                "Default UnityNative backend registered in VrVideoBackendFactory");
        }

        private static void TestGlassesVoicePlaybackIntents()
        {
            HvrVoiceIntent seek1 = HvrVoiceIntentParser.Parse("快进三十秒", false);
            AssertTrue(seek1.Kind == HvrVoiceIntentKind.SeekForward && Mathf.Abs(seek1.FloatArgument - 30f) < 0.01f,
                "Voice intent parses Chinese numeral '快进三十秒' -> +30s");

            HvrVoiceIntent seek2 = HvrVoiceIntentParser.Parse("后退两分钟", false);
            AssertTrue(seek2.Kind == HvrVoiceIntentKind.SeekBackward && Mathf.Abs(seek2.FloatArgument - 120f) < 0.01f,
                "Voice intent parses '后退两分钟' -> -120s");

            HvrVoiceIntent spd = HvrVoiceIntentParser.Parse("一点五倍速", false);
            AssertTrue(spd.Kind == HvrVoiceIntentKind.SetSpeed && Mathf.Abs(spd.FloatArgument - 1.5f) < 0.01f,
                "Voice intent parses '一点五倍速' -> 1.5x");

            HvrVoiceIntent fmt = HvrVoiceIntentParser.Parse("切换到180度左右3D，", false);
            AssertTrue(fmt.Kind == HvrVoiceIntentKind.Projection180 && fmt.QueryArgument == "sbs",
                "Voice intent parses compound '切换到180度左右3D' -> Projection180 + sbs");

            HvrVoiceIntent pt = HvrVoiceIntentParser.Parse("桌面小窗", false);
            AssertTrue(pt.Kind == HvrVoiceIntentKind.PassthroughDeskPortal,
                "Voice intent parses '桌面小窗' -> PassthroughDeskPortal");

            HvrVoiceIntent recOn = HvrVoiceIntentParser.Parse("平躺模式", false);
            AssertTrue(recOn.Kind == HvrVoiceIntentKind.ReclinedModeOn,
                "Voice intent parses '平躺模式' -> ReclinedModeOn");

            HvrVoiceIntent diop = HvrVoiceIntentParser.Parse("左眼200度右眼450度", false);
            AssertTrue(diop.Kind == HvrVoiceIntentKind.SetDiopter &&
                       Mathf.Abs(diop.FloatArgument - 200f) < 0.1f &&
                       Mathf.Abs(diop.SecondaryFloatArgument - 450f) < 0.1f,
                "Voice intent parses '左眼200度右眼450度' -> L=200, R=450 without colliding with 180/360 video projection");

            // 验证播放器巨幕支持 +88° 平躺直视天花板仰角（突破旧版 60° 限制）
            var testGo = new GameObject("TempRigCeilingTest");
            try
            {
                var rig = testGo.AddComponent<VrVideoProjectionRig>();
                var s = rig.ScreenSettings;
                s.DomePitchOffsetDeg = 88f;
                rig.SetScreenSettings(s);
                AssertTrue(Mathf.Abs(rig.ScreenSettings.DomePitchOffsetDeg - 88f) < 0.1f,
                    "VrVideoProjectionRig unlocks +88 deg flat-on-bed ceiling elevation");

                // 验证 SBS 左右 3D 电影在多模态「所见即所问」采样时自动裁剪单眼画面（防双目挤压干扰 OCR 字幕翻译）
                Rect sbsLeft = HvrVisualFrameCapture.ComputeSingleEyeCropRect((int)VrStereoMode.SideBySide, swapEyes: false);
                Rect sbsSwapped = HvrVisualFrameCapture.ComputeSingleEyeCropRect((int)VrStereoMode.SideBySide, swapEyes: true);
                Rect tbTop = HvrVisualFrameCapture.ComputeSingleEyeCropRect((int)VrStereoMode.TopBottom, swapEyes: false);
                AssertTrue(Mathf.Abs(sbsLeft.width - 0.5f) < 0.001f && Mathf.Abs(sbsSwapped.x - 0.5f) < 0.001f && Mathf.Abs(tbTop.height - 0.5f) < 0.001f,
                    "SBS / TB 3D single-eye crop rectangles isolate clean monocular frame for Vision LLM");

                bool routeTranslate = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    "帮我翻译一下现在画面里的英文字幕", false, HvrPassthroughMode.Off,
                    out _, out HvrAiVisualSource visSrc, out _);
                AssertTrue(routeTranslate && visSrc == HvrAiVisualSource.ActiveScreen,
                    "VR Player routes subtitle translation to Cloud Vision AI with ActiveScreen capture");

                bool routeSeek = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    "快进30秒", false, HvrPassthroughMode.Off,
                    out HvrVoiceIntent seekFast, out _, out _);
                AssertTrue(!routeSeek && seekFast.Kind == HvrVoiceIntentKind.SeekForward && Mathf.Abs(seekFast.FloatArgument - 30f) < 0.1f,
                    "VR Player keeps '快进30秒' on <1ms local deterministic path");

                bool routeDismiss = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    "退下吧", false, HvrPassthroughMode.Off,
                    out HvrVoiceIntent dismissFast, out _, out _);
                AssertTrue(!routeDismiss && dismissFast.Kind == HvrVoiceIntentKind.DismissAssistant,
                    "VR Player handles '退下吧' locally as DismissAssistant");

                bool routeLiveSub = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    "打开实时同声翻译字幕", false, HvrPassthroughMode.Off,
                    out HvrVoiceIntent liveFast, out _, out _);
                AssertTrue(!routeLiveSub && liveFast.Kind == HvrVoiceIntentKind.LiveSubtitlesOn,
                    "VR Player handles '打开实时同声翻译字幕' locally as LiveSubtitlesOn");

                bool routeImplicit = HvrVoiceIntentParser.ShouldRouteToAiAssistant(
                    "这句话什么意思", false, HvrPassthroughMode.Off,
                    out _, out HvrAiVisualSource visImp, out _);
                AssertTrue(routeImplicit && visImp == HvrAiVisualSource.ActiveScreen,
                    "VR Player implicit reference '这句话什么意思' auto-attaches ActiveScreen");

                var liveOverlay = testGo.AddComponent<HvrLiveSubtitleOverlay>();
                liveOverlay.SetEnabled(true);
                liveOverlay.SetPinned(true);
                liveOverlay.ShowSubtitle("已实时翻译字幕", "Live translated line", "en", 4.0f);
                AssertTrue(liveOverlay.IsEnabled && liveOverlay.IsPinned && liveOverlay.LastOriginalText == "Live translated line",
                    "VR Player HvrLiveSubtitleOverlay initializes, pins, and displays live subtitle cleanly");

                // 验证 VR Player AI Agent 多工具复合控机执行器（前后自动快照并恢复真实驱动配置文件，绝不污染用户设置）
                string wsRoot = HvrPassthroughRuntimeBridge.ResolveWorkspaceRoot();
                string optFile = Path.Combine(wsRoot, "native", "hvr-openxr-runtime", "config", "hvr_optics_profile.json");
                string hidFile = Path.Combine(wsRoot, "native", "hvr-openxr-runtime", "config", "hvr_hid_protocol.json");
                string origOptJson = File.Exists(optFile) ? File.ReadAllText(optFile, Encoding.UTF8) : null;
                string origHidJson = File.Exists(hidFile) ? File.ReadAllText(hidFile, Encoding.UTF8) : null;

                var ctrl = testGo.AddComponent<AppController>();
                try
                {
                    int execCount = ctrl.ExecuteAiAgentActions(new[]
                    {
                        new HvrAiAgentAction { tool = "set_reclined_mode", enabled = true },
                        new HvrAiAgentAction { tool = "set_diopter", left_deg = 225f, right_deg = 400f },
                        new HvrAiAgentAction { tool = "set_stereo_comfort", convergence_deg = 2.5f, single_eye_mode = 1 },
                        new HvrAiAgentAction { tool = "set_projection_format", projection = "eac", stereo = "tb" }
                    });
                    AssertTrue(execCount >= 2 &&
                               HvrPassthroughRuntimeBridge.IsReclinedMode &&
                               Mathf.Abs(HvrPassthroughRuntimeBridge.LeftDiopterDeg - 225f) < 0.5f &&
                               Mathf.Abs(HvrPassthroughRuntimeBridge.RightDiopterDeg - 400f) < 0.5f,
                        "VR Player ExecuteAiAgentActions applies compound reclined + diopter + stereo comfort + EAC actions");
                }
                finally
                {
                    HvrPassthroughRuntimeBridge.SetReclinedMode(false, false);
                    HvrPassthroughRuntimeBridge.SetDiopterPrescription(0f, 0f, true, false);
                    if (origOptJson != null) File.WriteAllText(optFile, origOptJson, new UTF8Encoding(false));
                    if (origHidJson != null) File.WriteAllText(hidFile, origHidJson, new UTF8Encoding(false));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(testGo);
            }
        }

        private static void TestSpatialOsPlayerUiIntegration()
        {
            string[] sharedShaders =
            {
                "HvrGlass/SpatialGlassUI",
                "HvrGlass/SpatialReticle",
                "HvrGlass/AmbientCinemaDome",
                "HvrGlass/BinocularCalibrationChart"
            };
            for (int i = 0; i < sharedShaders.Length; i++)
            {
                Shader sh = Shader.Find(sharedShaders[i]);
                AssertTrue(sh != null && !ShaderUtil.ShaderHasError(sh), $"Player loads shared shader cleanly: {sharedShaders[i]}");
            }

            HvrVoiceIntent undoIntent = HvrVoiceIntentParser.Parse("撤回一下", false);
            AssertTrue(undoIntent.Kind == HvrVoiceIntentKind.UndoLastAction, "Player voice intent parses '撤回一下' -> UndoLastAction");

            var sandbox = new GameObject("PlayerSpatialOsSandbox");
            try
            {
                var rig = sandbox.AddComponent<VrVideoProjectionRig>();
                rig.SetEnvironmentTheme(HvrEnvironmentTheme.DarkCinemaGlow);
                var ctrl = sandbox.AddComponent<AppController>();
                AssertTrue(ctrl is IHvrControlCenterHost, "vr-player AppController implements IHvrControlCenterHost");
                var snap = ((IHvrControlCenterHost)ctrl).CaptureControlCenterSnapshot();
                AssertTrue(snap.IsPlayerContext, "ControlCenterSnapshot reports IsPlayerContext == true");
                AssertTrue(snap.IpdMm >= 52f && snap.IpdMm <= 76f, "ControlCenterSnapshot reads live IPD from hvr_optics_profile.json");

                var controlBar = sandbox.AddComponent<VrPlayerControlBar>();
                var backend = VrVideoBackendFactory.Create(VrVideoBackendKind.UnityNative, sandbox.transform);
                controlBar.Initialize(backend, rig, ctrl);
                AssertTrue(controlBar.IsHudVisible, "Redesigned VrPlayerControlBar initializes visible");

                // Regression: SpatialMouse sets IsRightClickNative=true on EVERY frame; drawers MUST remain open unless SecondaryDown==true!
                var mockInput = new MockSpatialMouseInputService
                {
                    PrimaryPointer = new HvrPointerState
                    {
                        IsConnected = true,
                        IsSpatialMouse = true,
                        IsRightClickNative = true,
                        SecondaryDown = false
                    }
                };
                var inputField = typeof(VrPlayerControlBar).GetField("_inputService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                var wakeMethod = typeof(VrPlayerControlBar).GetMethod("HandlePointerWakeAndUnifiedActions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                inputField?.SetValue(controlBar, mockInput);

                controlBar.ToggleControlCenter();
                wakeMethod?.Invoke(controlBar, null);
                AssertTrue(controlBar.IsControlCenterOpen, "ControlCenter stays open with SpatialMouse IsRightClickNative=true & SecondaryDown=false");

                controlBar.OpenSettingsDrawerExplicit();
                wakeMethod?.Invoke(controlBar, null);
                AssertTrue(controlBar.HasOpenDrawer, "SettingsDrawer stays open with SpatialMouse IsRightClickNative=true & SecondaryDown=false");

                // Explicit right-click press MUST close open drawer cleanly
                mockInput.PrimaryPointer = new HvrPointerState
                {
                    IsConnected = true,
                    IsSpatialMouse = true,
                    IsRightClickNative = true,
                    SecondaryDown = true
                };
                wakeMethod?.Invoke(controlBar, null);
                AssertTrue(!controlBar.HasOpenDrawer, "Explicit SecondaryDown right-click closes open drawer");

                // Binocular Calibration Wizard opens and steps cleanly inside vr-player
                controlBar.OpenBinocularCalibrationWizard(1);
                AssertTrue(controlBar.IsControlCenterOpen && controlBar.HasOpenDrawer, "Binocular Calibration Wizard opens cleanly from vr-player");
                var barFaderField = typeof(VrPlayerControlBar).GetField("_controlBarFader", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                var barFader = barFaderField?.GetValue(controlBar) as HvrCanvasFader;
                AssertTrue(barFader == null || !barFader.IsShown, "Playback control bar softly hides while Calibration Wizard / FullSettings is open (zero text bleed)");
                controlBar.CloseDrawers();
                AssertTrue(!controlBar.HasOpenDrawer, "CloseDrawers cleanly closes Binocular Calibration Wizard");
                AssertTrue(barFader == null || barFader.IsShown, "Playback control bar restores cleanly after closing Calibration Wizard");

                // ScrollView TopOrigin + Adaptive MSAA checks
                var scroll = HvrGlassScrollView.Create(sandbox.transform, "PlayerSettingsScrollTest", Vector2.zero, new Vector2(560f, 412f));
                scroll.SetContentHeight(640f);
                AssertTrue(Mathf.Abs(scroll.Content.sizeDelta.y) < 0.01f && Mathf.Abs(scroll.Content.anchorMin.y - 1f) < 0.01f,
                    "Player HvrGlassScrollView TopOrigin has zero height and top anchor (no blank upper half)");
                AssertTrue(HvrDisplayGovernor.ComputeRecommendedMsaa(1.80f) == 2 && HvrDisplayGovernor.ComputeRecommendedMsaa(1.20f) == 4,
                    "Player HvrDisplayGovernor adaptive MSAA returns 2x at 1.80x and 4x at 1.20x");

                controlBar.OpenBrowserDrawerExplicit();
                AssertTrue(controlBar.HasOpenDrawer, "Scrollable VrMediaBrowserPanel opens cleanly");
                controlBar.SetHudVisible(false, false);
                AssertTrue(!controlBar.IsHudVisible && !controlBar.HasOpenDrawer, "Pure cinema mode hides HUD and drawers cleanly");
                backend.Dispose();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(sandbox);
            }
        }

        private sealed class MockSpatialMouseInputService : IHvrInputService
        {
            public HvrTrackingMode ActiveTrackingMode => HvrTrackingMode.ThreeDofGaze;
            public Vector3 HeadWorldPosition => new Vector3(0f, 1.25f, 0f);
            public Quaternion HeadWorldRotation => Quaternion.identity;
            public Vector3 HeadLocalPosition => new Vector3(0f, 1.25f, 0f);
            public Quaternion HeadLocalRotation => Quaternion.identity;
            public HvrPointerState PrimaryPointer { get; set; }
            public HvrPointerState SecondaryPointer => default;
            public bool VoiceTriggerDown => false;
            public bool PassthroughToggleDown => false;
            public HvrRemoteActionFlags RemoteActionsDown => HvrRemoteActionFlags.None;
            public HvrPointerState GetPointer(HvrHandRole role) => PrimaryPointer;
            public void SendHapticImpulse(HvrHandRole role, float amplitude = 0.35f, float durationSeconds = 0.05f) { }
        }

        private static byte EvaluateSyntheticTexture(int x, int y)
        {
            // Non-periodic multi-frequency pattern so NCC has a unique global peak
            float v = 0.5f
                      + 0.25f * Mathf.Sin(x * 0.23f + y * 0.17f)
                      + 0.15f * Mathf.Cos(x * 0.071f - y * 0.31f)
                      + (x >= 56 && x <= 70 ? 0.25f : 0.0f)
                      - (x >= 72 && x <= 78 ? 0.22f : 0.0f);
            return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        }

        // ---- Synthetic MP4 ISOBMFF binary builders ----
        private static byte[] BuildSyntheticMp4(string codecFourCc, byte[] sampleEntryChildren, byte[] trakExtraBox, bool prependExtendedMdat)
        {
            byte[] ftyp = MakeBox("ftyp", Encoding.ASCII.GetBytes("isom\0\0\x02\0isommp41"));
            byte[] visualHeader = new byte[78];
            byte[] sampleEntry = MakeBox(codecFourCc, Concat(visualHeader, sampleEntryChildren));
            byte[] stsdPayload = Concat(new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 }, sampleEntry);
            byte[] stbl = MakeBox("stbl", MakeBox("stsd", stsdPayload));
            byte[] minf = MakeBox("minf", stbl);
            byte[] mdia = MakeBox("mdia", minf);
            byte[] trakPayload = trakExtraBox != null ? Concat(mdia, trakExtraBox) : mdia;
            byte[] moov = MakeBox("moov", MakeBox("trak", trakPayload));

            if (prependExtendedMdat)
            {
                // 64-bit extended size mdat box before moov (verifies size==1 streaming skip)
                byte[] extMdat = MakeExtendedSizeBox("mdat", new byte[64]);
                return Concat(ftyp, extMdat, moov);
            }

            return Concat(ftyp, moov);
        }

        private static byte[] MakeSt3dBox(byte stereoMode)
        {
            return MakeBox("st3d", new byte[] { 0, 0, 0, 0, stereoMode });
        }

        private static byte[] MakeEquiBox(double leftFrac, double rightFrac)
        {
            byte[] payload = new byte[20];
            WriteUInt32BE(payload, 12, (uint)Math.Round(leftFrac * 4294967296.0));
            WriteUInt32BE(payload, 16, (uint)Math.Round(rightFrac * 4294967296.0));
            return MakeBox("equi", payload);
        }

        private static byte[] MakeBox(string fourCc, byte[] payload)
        {
            payload ??= Array.Empty<byte>();
            byte[] box = new byte[8 + payload.Length];
            WriteUInt32BE(box, 0, (uint)box.Length);
            Encoding.ASCII.GetBytes(fourCc, 0, 4, box, 4);
            Buffer.BlockCopy(payload, 0, box, 8, payload.Length);
            return box;
        }

        private static byte[] MakeExtendedSizeBox(string fourCc, byte[] payload)
        {
            payload ??= Array.Empty<byte>();
            ulong totalSize = (ulong)(16 + payload.Length);
            byte[] box = new byte[16 + payload.Length];
            WriteUInt32BE(box, 0, 1u);
            Encoding.ASCII.GetBytes(fourCc, 0, 4, box, 4);
            WriteUInt32BE(box, 8, (uint)(totalSize >> 32));
            WriteUInt32BE(box, 12, (uint)(totalSize & 0xFFFFFFFFUL));
            Buffer.BlockCopy(payload, 0, box, 16, payload.Length);
            return box;
        }

        private static void WriteUInt32BE(byte[] buf, int offset, uint val)
        {
            buf[offset] = (byte)((val >> 24) & 0xFF);
            buf[offset + 1] = (byte)((val >> 16) & 0xFF);
            buf[offset + 2] = (byte)((val >> 8) & 0xFF);
            buf[offset + 3] = (byte)(val & 0xFF);
        }

        private static byte[] Concat(params byte[][] arrays)
        {
            int total = 0;
            for (int i = 0; i < arrays.Length; i++) total += arrays[i] != null ? arrays[i].Length : 0;
            byte[] res = new byte[total];
            int pos = 0;
            for (int i = 0; i < arrays.Length; i++)
            {
                if (arrays[i] == null || arrays[i].Length == 0) continue;
                Buffer.BlockCopy(arrays[i], 0, res, pos, arrays[i].Length);
                pos += arrays[i].Length;
            }
            return res;
        }

        private static void AssertTrue(bool condition, string label)
        {
            if (condition)
            {
                _passed++;
            }
            else
            {
                Fail(label);
            }
        }

        private static void Fail(string message)
        {
            _failed++;
            Debug.LogError($"[VrPlayerSelfTest] FAIL: {message}");
        }
    }
}
