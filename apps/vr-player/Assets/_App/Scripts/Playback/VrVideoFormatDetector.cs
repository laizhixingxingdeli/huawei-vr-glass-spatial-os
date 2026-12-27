using System;
using System.IO;
using System.Text.RegularExpressions;

namespace HvrApps.VrPlayer.Playback
{
    /// <summary>
    /// 四级智能格式识别器（对标 SKYBOX / HereSphere）：
    /// 1. 优先读取 MP4 容器内嵌的 Spherical Video V2 (sv3d/st3d) 与 V1 XMP 元数据；
    /// 2. 结合文件名与上级目录关键词（_180_SBS / _360_TB / _EAC / _MKX200 / _RF52 / _VRCA220 / _LR / _RL / _OU 等）；
    /// 3. 备选结合视频宽高比 + VR 路径线索智能补全（如 2:1 VR -> 180° SBS，1:1 VR -> 360° TB）；
    /// 4. 用户随时可手动覆盖，并由 VrVideoMemoryStore 自动记忆单片设置。
    /// </summary>
    public static class VrVideoFormatDetector
    {
        private static readonly Regex RxEac = new Regex(
            @"(?:^|[\s._\-\[\(])(eac|eac360|eac[\s._\-]?(?:sbs|tb|mono)|cubemap|equiangular)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxFisheye = new Regex(
            @"(?:^|[\s._\-\[\(])(fisheye|mkx200|mkx220|vrca220|vr200|rf52|dual[\s._\-]?fisheye|f180|f190|f200|f220)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Rx180 = new Regex(
            @"(?:^|[\s._\-\[\(])(180|vr180|180x180|180deg|half[\s._\-]?sphere|dome180|180[\s._\-]?(?:sbs|lr|rl|tb|ou|3dh|3dv|mono))(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Rx360 = new Regex(
            @"(?:^|[\s._\-\[\(])(360|vr360|360x180|360deg|equirect|equirectangular|pano|panorama|360[\s._\-]?(?:sbs|lr|rl|tb|ou|3dh|3dv|mono))(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Rx2DFlat = new Regex(
            @"(?:^|[\s._\-\[\(])(2d|flat|cinema|screen)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxSbsLeftRight = new Regex(
            @"(?:^|[\s._\-\[\(])(sbs|hsbs|half[\s._\-]?sbs|full[\s._\-]?sbs|lr|l[\-_]r|3dh|3d[\s._\-]?h|side[\s._\-]?by[\s._\-]?side|180[\s._\-]?sbs|360[\s._\-]?sbs|180[\s._\-]?lr|360[\s._\-]?lr)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxSbsRightLeft = new Regex(
            @"(?:^|[\s._\-\[\(])(rl|r[\-_]l|sbs[\s._\-]?rl|180[\s._\-]?rl|360[\s._\-]?rl)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxTbTopBottom = new Regex(
            @"(?:^|[\s._\-\[\(])(tb|htb|ou|hou|ab|3dv|3d[\s._\-]?v|top[\s._\-]?bottom|over[\s._\-]?under|above[\s._\-]?below|180[\s._\-]?tb|360[\s._\-]?tb|180[\s._\-]?ou|360[\s._\-]?ou)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxTbBottomTop = new Regex(
            @"(?:^|[\s._\-\[\(])(bt|uo|ba|bottom[\s._\-]?top|under[\s._\-]?over)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxMono = new Regex(
            @"(?:^|[\s._\-\[\(])(mono|2dmono)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 仅基于文件名/父目录的轻量快速识别（适合目录浏览列表批量打徽章，零磁盘 I/O）。
        /// </summary>
        public static VrVideoFormatGuess DetectFromPath(string filePathOrUrl)
        {
            return DetectInternal(filePathOrUrl, inspectContainerMetadata: false);
        }

        /// <summary>
        /// 完整识别（打开播放前调用）：优先读取 MP4 sv3d/st3d/XMP 容器元数据，再以文件名关键词补全。
        /// </summary>
        public static VrVideoFormatGuess DetectWithContainerMetadata(string filePathOrUrl)
        {
            return DetectInternal(filePathOrUrl, inspectContainerMetadata: true);
        }

        private static VrVideoFormatGuess DetectInternal(string filePathOrUrl, bool inspectContainerMetadata)
        {
            if (string.IsNullOrWhiteSpace(filePathOrUrl))
            {
                return new VrVideoFormatGuess(VrProjectionMode.Flat2D, VrStereoMode.Mono, false, false, "默认 2D 单目");
            }

            VrProjectionMode projection = VrProjectionMode.Flat2D;
            VrStereoMode stereo = VrStereoMode.Mono;
            bool swapEyes = false;
            bool detectedProj = false;
            bool detectedStereo = false;
            float suggestedFisheyeFov = 180f;
            string projRule = string.Empty;
            string stereoRule = string.Empty;

            // 1. 优先尝试解析 MP4 内嵌的 sv3d / st3d / XMP 元数据
            if (inspectContainerMetadata && Mp4VrMetadataParser.TryParse(filePathOrUrl, out Mp4VrMetadataResult mp4Meta))
            {
                if (mp4Meta.HasProjection)
                {
                    projection = mp4Meta.Projection;
                    detectedProj = true;
                    projRule = mp4Meta.SourceTag;
                }

                if (mp4Meta.HasStereo)
                {
                    stereo = mp4Meta.Stereo;
                    detectedStereo = true;
                    stereoRule = mp4Meta.SourceTag;
                }
            }

            string targetName = ExtractSearchTokenString(filePathOrUrl);

            // 2. 文件名/目录关键词匹配（补全容器未写入的标签或专用鱼眼镜头型号）
            Match mEac = RxEac.Match(targetName);
            Match mFisheye = RxFisheye.Match(targetName);
            Match m180 = Rx180.Match(targetName);
            Match m360 = Rx360.Match(targetName);
            Match mFlat = Rx2DFlat.Match(targetName);

            if (!detectedProj)
            {
                if (mEac.Success)
                {
                    projection = VrProjectionMode.Eac360;
                    detectedProj = true;
                    projRule = mEac.Groups[1].Value;
                }
                else if (mFisheye.Success)
                {
                    projection = VrProjectionMode.Fisheye180;
                    detectedProj = true;
                    projRule = mFisheye.Groups[1].Value;
                }
                else if (m180.Success)
                {
                    projection = VrProjectionMode.Hemisphere180;
                    detectedProj = true;
                    projRule = m180.Groups[1].Value;
                }
                else if (m360.Success)
                {
                    projection = VrProjectionMode.Sphere360;
                    detectedProj = true;
                    projRule = m360.Groups[1].Value;
                }
                else if (mFlat.Success)
                {
                    projection = VrProjectionMode.Flat2D;
                    detectedProj = true;
                    projRule = mFlat.Groups[1].Value;
                }
            }

            // 根据专用鱼眼镜头型号自动匹配精确 FOV（对标 HereSphere）
            if (mFisheye.Success)
            {
                string fTag = mFisheye.Groups[1].Value.ToLowerInvariant();
                if (fTag.Contains("220")) suggestedFisheyeFov = 220f;
                else if (fTag.Contains("200")) suggestedFisheyeFov = 200f;
                else if (fTag.Contains("rf52") || fTag.Contains("190")) suggestedFisheyeFov = 190f;
                else suggestedFisheyeFov = 180f;
            }

            if (!detectedStereo)
            {
                Match mSbsRl = RxSbsRightLeft.Match(targetName);
                Match mSbsLr = RxSbsLeftRight.Match(targetName);
                Match mTbBt = RxTbBottomTop.Match(targetName);
                Match mTb = RxTbTopBottom.Match(targetName);
                Match mMono = RxMono.Match(targetName);

                if (mSbsRl.Success)
                {
                    stereo = VrStereoMode.SideBySide;
                    swapEyes = true;
                    detectedStereo = true;
                    stereoRule = mSbsRl.Groups[1].Value;
                }
                else if (mSbsLr.Success)
                {
                    stereo = VrStereoMode.SideBySide;
                    detectedStereo = true;
                    stereoRule = mSbsLr.Groups[1].Value;
                }
                else if (mTbBt.Success)
                {
                    stereo = VrStereoMode.TopBottom;
                    swapEyes = true;
                    detectedStereo = true;
                    stereoRule = mTbBt.Groups[1].Value;
                }
                else if (mTb.Success)
                {
                    stereo = VrStereoMode.TopBottom;
                    detectedStereo = true;
                    stereoRule = mTb.Groups[1].Value;
                }
                else if (mMono.Success)
                {
                    stereo = VrStereoMode.Mono;
                    detectedStereo = true;
                    stereoRule = mMono.Groups[1].Value;
                }
                else if (projection == VrProjectionMode.Fisheye180 ||
                         targetName.IndexOf("vr180", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    stereo = VrStereoMode.SideBySide;
                    detectedStereo = true;
                    stereoRule = "VR180默认SBS";
                }
            }

            bool anyDetected = detectedProj || detectedStereo;
            string ruleSummary;
            if (detectedProj && detectedStereo)
            {
                ruleSummary = string.Equals(projRule, stereoRule, StringComparison.OrdinalIgnoreCase)
                    ? projRule
                    : $"{projRule} + {stereoRule}";
            }
            else if (detectedProj)
            {
                ruleSummary = projRule;
            }
            else if (detectedStereo)
            {
                ruleSummary = stereoRule;
            }
            else
            {
                ruleSummary = "默认 2D 单目";
            }

            return new VrVideoFormatGuess(
                projection,
                stereo,
                swapEyes,
                anyDetected,
                ruleSummary,
                suggestedFisheyeFov);
        }

        /// <summary>
        /// 当容器与文件名均无显式标签时，结合路径 VR 关键词与视频宽高比进行智能补全：
        /// - 含 VR 关键词且比例为 2:1（如 4096x2048、3840x1920、1920x960）-> 自动推断为 180° SBS；
        /// - 含 VR 关键词且比例为 1:1（如 3840x3840、4096x4096）-> 自动推断为 360° TB。
        /// </summary>
        public static VrVideoFormatGuess RefineWithVideoDimensions(
            VrVideoFormatGuess initialGuess,
            string filePathOrUrl,
            int width,
            int height)
        {
            if (width <= 0 || height <= 0 || initialGuess.WasDetected)
            {
                return initialGuess;
            }

            string tokenStr = ExtractSearchTokenString(filePathOrUrl ?? string.Empty);
            bool hasVrHint = tokenStr.IndexOf("vr", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!hasVrHint)
            {
                return initialGuess;
            }

            float aspect = (float)width / height;
            if (aspect >= 1.90f && aspect <= 2.10f)
            {
                return new VrVideoFormatGuess(
                    VrProjectionMode.Hemisphere180,
                    VrStereoMode.SideBySide,
                    false,
                    true,
                    "2:1 VR180自动识别");
            }

            if (aspect >= 0.95f && aspect <= 1.05f)
            {
                return new VrVideoFormatGuess(
                    VrProjectionMode.Sphere360,
                    VrStereoMode.TopBottom,
                    false,
                    true,
                    "1:1 VR360 TB自动识别");
            }

            return initialGuess;
        }

        private static string ExtractSearchTokenString(string pathOrUrl)
        {
            string cleaned = pathOrUrl.Trim().Trim('"');
            try
            {
                string fileName = Path.GetFileNameWithoutExtension(cleaned);
                string parentDir = string.Empty;
                string dirPath = Path.GetDirectoryName(cleaned);
                if (!string.IsNullOrEmpty(dirPath))
                {
                    parentDir = Path.GetFileName(dirPath);
                }

                return string.IsNullOrEmpty(parentDir) ? fileName : $"{parentDir}_{fileName}";
            }
            catch
            {
                return cleaned;
            }
        }
    }
}
