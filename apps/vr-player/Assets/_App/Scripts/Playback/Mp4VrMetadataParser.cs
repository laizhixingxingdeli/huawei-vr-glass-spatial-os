using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace HvrApps.VrPlayer.Playback
{
    public readonly struct Mp4VrMetadataResult
    {
        public readonly bool HasProjection;
        public readonly VrProjectionMode Projection;
        public readonly bool HasStereo;
        public readonly VrStereoMode Stereo;
        public readonly string SourceTag;

        public Mp4VrMetadataResult(
            bool hasProjection,
            VrProjectionMode projection,
            bool hasStereo,
            VrStereoMode stereo,
            string sourceTag)
        {
            HasProjection = hasProjection;
            Projection = projection;
            HasStereo = hasStereo;
            Stereo = stereo;
            SourceTag = sourceTag ?? string.Empty;
        }
    }

    /// <summary>
    /// 零外部依赖的纯 C# MP4 / MOV 容器 VR 元数据流式解析器（对标 SKYBOX / HereSphere / YouTube Spatial Media V1 & V2）：
    /// - 仅流式跳读 MP4 Box 头部（直接跳过 GB 级 mdat 媒体体），单文件解析耗时 < 2ms；
    /// - 支持解析 Google Spherical Video V2 二进制盒：moov -> trak -> mdia -> minf -> stbl -> stsd -> VisualSampleEntry -> st3d / sv3d (equi / cbmp / mshp)；
    /// - 支持解析 Spherical Video V1 XMP XML 盒（uuid 内嵌 GSpherical:Spherical / StereoMode / ProjectionType / CroppedArea）。
    /// </summary>
    public static class Mp4VrMetadataParser
    {
        private const int MaxRecursionDepth = 12;
        private const int MaxXmpScanBytes = 65536;

        private sealed class ParseAccumulator
        {
            public bool HasV2Projection;
            public VrProjectionMode V2Projection;
            public bool HasV2Stereo;
            public VrStereoMode V2Stereo;
            public string V2Tag = string.Empty;

            public bool HasV1Projection;
            public VrProjectionMode V1Projection;
            public bool HasV1Stereo;
            public VrStereoMode V1Stereo;
            public string V1Tag = string.Empty;
        }

        public static bool TryParse(string localFilePath, out Mp4VrMetadataResult result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            {
                return false;
            }

            string ext = Path.GetExtension(localFilePath).ToLowerInvariant();
            if (ext != ".mp4" && ext != ".m4v" && ext != ".mov" && ext != ".3gp")
            {
                return false;
            }

            try
            {
                var acc = new ParseAccumulator();
                using (var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    ParseContainerBoxes(fs, 0, fs.Length, 0, acc);
                }

                // 遵循规范：Spherical V2 (sv3d/st3d) 优先级高于 V1 (XMP)
                bool hasProj = acc.HasV2Projection || acc.HasV1Projection;
                VrProjectionMode proj = acc.HasV2Projection ? acc.V2Projection : acc.V1Projection;

                bool hasStereo = acc.HasV2Stereo || acc.HasV1Stereo;
                VrStereoMode stereo = acc.HasV2Stereo ? acc.V2Stereo : acc.V1Stereo;

                if (!hasProj && !hasStereo)
                {
                    return false;
                }

                string tag = !string.IsNullOrEmpty(acc.V2Tag)
                    ? acc.V2Tag
                    : (!string.IsNullOrEmpty(acc.V1Tag) ? acc.V1Tag : "MP4元数据");

                result = new Mp4VrMetadataResult(hasProj, proj, hasStereo, stereo, tag);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void ParseContainerBoxes(
            FileStream fs,
            long startPos,
            long endPos,
            int depth,
            ParseAccumulator acc)
        {
            if (depth > MaxRecursionDepth || startPos >= endPos)
            {
                return;
            }

            long pos = startPos;
            byte[] header = new byte[8];
            byte[] extSizeBuf = new byte[8];

            while (pos + 8 <= endPos)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                if (fs.Read(header, 0, 8) < 8)
                {
                    break;
                }

                long boxSize = ReadUInt32BE(header, 0);
                string boxType = Encoding.ASCII.GetString(header, 4, 4);
                long headerLen = 8;

                if (boxSize == 1)
                {
                    if (pos + 16 > endPos || fs.Read(extSizeBuf, 0, 8) < 8)
                    {
                        break;
                    }
                    boxSize = (long)ReadUInt64BE(extSizeBuf, 0);
                    headerLen = 16;
                }
                else if (boxSize == 0)
                {
                    boxSize = endPos - pos;
                }

                if (boxSize < headerLen || pos + boxSize > endPos)
                {
                    break;
                }

                long contentStart = pos + headerLen;
                long contentEnd = pos + boxSize;

                switch (boxType)
                {
                    // 跳过巨型媒体体与无关索引盒，保持毫秒级解析
                    case "mdat":
                    case "free":
                    case "skip":
                    case "stco":
                    case "co64":
                    case "stsz":
                    case "stts":
                    case "ctts":
                    case "stsc":
                        break;

                    // 标准容器盒递归进入
                    case "moov":
                    case "trak":
                    case "mdia":
                    case "minf":
                    case "stbl":
                    case "sv3d":
                    case "proj":
                    case "udta":
                        ParseContainerBoxes(fs, contentStart, contentEnd, depth + 1, acc);
                        break;

                    // Sample Description FullBox: 4B version/flags + 4B entry_count + child SampleEntries
                    case "stsd":
                        if (contentStart + 8 <= contentEnd)
                        {
                            ParseContainerBoxes(fs, contentStart + 8, contentEnd, depth + 1, acc);
                        }
                        break;

                    // VisualSampleEntry: 固定 78 字节视觉头后紧跟子盒 (avcC / hvcC / st3d / sv3d)
                    case "avc1":
                    case "avc3":
                    case "hev1":
                    case "hvc1":
                    case "vp09":
                    case "av01":
                    case "mp4v":
                        if (contentStart + 78 <= contentEnd)
                        {
                            ParseContainerBoxes(fs, contentStart + 78, contentEnd, depth + 1, acc);
                        }
                        break;

                    case "st3d":
                        ParseSt3dBox(fs, contentStart, contentEnd, acc);
                        break;

                    case "equi":
                        ParseEquiBox(fs, contentStart, contentEnd, acc);
                        break;

                    case "cbmp":
                        acc.HasV2Projection = true;
                        acc.V2Projection = VrProjectionMode.Eac360;
                        AppendTag(ref acc.V2Tag, "MP4:cbmp(EAC)");
                        break;

                    case "mshp":
                        acc.HasV2Projection = true;
                        acc.V2Projection = VrProjectionMode.Fisheye180;
                        AppendTag(ref acc.V2Tag, "MP4:mshp(VR180)");
                        break;

                    case "uuid":
                        ParseUuidXmpBox(fs, contentStart, contentEnd, acc);
                        break;
                }

                pos = contentEnd;
            }
        }

        private static void ParseSt3dBox(FileStream fs, long contentStart, long contentEnd, ParseAccumulator acc)
        {
            // FullBox: 4 bytes version+flags, 1 byte stereo_mode
            if (contentEnd - contentStart < 5)
            {
                return;
            }

            fs.Seek(contentStart + 4, SeekOrigin.Begin);
            int mode = fs.ReadByte();
            if (mode == 0)
            {
                acc.HasV2Stereo = true;
                acc.V2Stereo = VrStereoMode.Mono;
                AppendTag(ref acc.V2Tag, "MP4:st3d(Mono)");
            }
            else if (mode == 1)
            {
                acc.HasV2Stereo = true;
                acc.V2Stereo = VrStereoMode.TopBottom;
                AppendTag(ref acc.V2Tag, "MP4:st3d(TB)");
            }
            else if (mode == 2)
            {
                acc.HasV2Stereo = true;
                acc.V2Stereo = VrStereoMode.SideBySide;
                AppendTag(ref acc.V2Tag, "MP4:st3d(SBS)");
            }
        }

        private static void ParseEquiBox(FileStream fs, long contentStart, long contentEnd, ParseAccumulator acc)
        {
            // FullBox: 4B version/flags + 4B top + 4B bottom + 4B left + 4B right (0.32 unsigned fixed point)
            if (contentEnd - contentStart < 20)
            {
                acc.HasV2Projection = true;
                acc.V2Projection = VrProjectionMode.Sphere360;
                AppendTag(ref acc.V2Tag, "MP4:equi(360°)");
                return;
            }

            byte[] buf = new byte[20];
            fs.Seek(contentStart, SeekOrigin.Begin);
            if (fs.Read(buf, 0, 20) < 20)
            {
                return;
            }

            double left = ReadUInt32BE(buf, 12) / 4294967296.0;
            double right = ReadUInt32BE(buf, 16) / 4294967296.0;
            double horizontalCoverage = 1.0 - left - right;

            acc.HasV2Projection = true;
            if (horizontalCoverage > 0.15 && horizontalCoverage <= 0.65)
            {
                acc.V2Projection = VrProjectionMode.Hemisphere180;
                AppendTag(ref acc.V2Tag, "MP4:equi(180°)");
            }
            else
            {
                acc.V2Projection = VrProjectionMode.Sphere360;
                AppendTag(ref acc.V2Tag, "MP4:equi(360°)");
            }
        }

        private static void ParseUuidXmpBox(FileStream fs, long contentStart, long contentEnd, ParseAccumulator acc)
        {
            long payloadLen = contentEnd - contentStart;
            if (payloadLen < 32 || payloadLen > MaxXmpScanBytes)
            {
                return;
            }

            byte[] buf = new byte[payloadLen];
            fs.Seek(contentStart, SeekOrigin.Begin);
            int read = fs.Read(buf, 0, buf.Length);
            if (read < 32)
            {
                return;
            }

            string text = Encoding.UTF8.GetString(buf, 0, read);
            if (text.IndexOf("GSpherical", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return;
            }

            bool isSpherical = Regex.IsMatch(text, @"GSpherical:Spherical[^>]*>\s*true\s*<", RegexOptions.IgnoreCase);
            if (isSpherical)
            {
                // 判断是否为裁剪的 180° 半球（CroppedAreaImageWidthPixels <= 0.6 * FullPanoWidthPixels）
                Match mCropW = Regex.Match(text, @"GSpherical:CroppedAreaImageWidthPixels[^>]*>\s*(\d+)\s*<", RegexOptions.IgnoreCase);
                Match mFullW = Regex.Match(text, @"GSpherical:FullPanoWidthPixels[^>]*>\s*(\d+)\s*<", RegexOptions.IgnoreCase);

                bool is180 = false;
                if (mCropW.Success && mFullW.Success &&
                    double.TryParse(mCropW.Groups[1].Value, out double cw) &&
                    double.TryParse(mFullW.Groups[1].Value, out double fw) &&
                    fw > 0 && (cw / fw) <= 0.62)
                {
                    is180 = true;
                }

                acc.HasV1Projection = true;
                acc.V1Projection = is180 ? VrProjectionMode.Hemisphere180 : VrProjectionMode.Sphere360;
                AppendTag(ref acc.V1Tag, is180 ? "XMP:180°" : "XMP:360°");
            }

            Match mStereo = Regex.Match(text, @"GSpherical:StereoMode[^>]*>\s*([a-zA-Z0-9\-_]+)\s*<", RegexOptions.IgnoreCase);
            if (mStereo.Success)
            {
                string mode = mStereo.Groups[1].Value.Trim().ToLowerInvariant();
                if (mode == "left-right" || mode == "sbs")
                {
                    acc.HasV1Stereo = true;
                    acc.V1Stereo = VrStereoMode.SideBySide;
                    AppendTag(ref acc.V1Tag, "XMP:SBS");
                }
                else if (mode == "top-bottom" || mode == "over-under")
                {
                    acc.HasV1Stereo = true;
                    acc.V1Stereo = VrStereoMode.TopBottom;
                    AppendTag(ref acc.V1Tag, "XMP:TB");
                }
                else if (mode == "mono")
                {
                    acc.HasV1Stereo = true;
                    acc.V1Stereo = VrStereoMode.Mono;
                    AppendTag(ref acc.V1Tag, "XMP:Mono");
                }
            }
        }

        private static uint ReadUInt32BE(byte[] b, int offset)
        {
            return ((uint)b[offset] << 24)
                   | ((uint)b[offset + 1] << 16)
                   | ((uint)b[offset + 2] << 8)
                   | b[offset + 3];
        }

        private static ulong ReadUInt64BE(byte[] b, int offset)
        {
            return ((ulong)ReadUInt32BE(b, offset) << 32) | ReadUInt32BE(b, offset + 4);
        }

        private static void AppendTag(ref string current, string addition)
        {
            if (string.IsNullOrEmpty(current))
            {
                current = addition;
            }
            else if (current.IndexOf(addition, StringComparison.OrdinalIgnoreCase) < 0)
            {
                current += "+" + addition;
            }
        }
    }
}
