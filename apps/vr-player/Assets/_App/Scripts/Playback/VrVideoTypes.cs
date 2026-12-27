using System;
using UnityEngine;

namespace HvrApps.VrPlayer.Playback
{
    /// <summary>
    /// 播放器解码内核统一状态机（屏蔽底层 Unity VideoPlayer / libVLC / FFmpeg 的实现差异）。
    /// </summary>
    public enum VrVideoPlaybackState
    {
        Idle = 0,
        Preparing = 1,
        Ready = 2,
        Playing = 3,
        Paused = 4,
        Buffering = 5,
        Completed = 6,
        Error = 7
    }

    /// <summary>
    /// 支持的视频投影几何模式（2D 巨幕 / 180° 半球 / 360° 全景 / 180° 双鱼眼 / YouTube EAC 360°）。
    /// </summary>
    public enum VrProjectionMode
    {
        Flat2D = 0,
        Hemisphere180 = 1,
        Sphere360 = 2,
        Fisheye180 = 3,
        Eac360 = 4
    }

    /// <summary>
    /// 立体分屏格式（单目 / 左右分屏 SBS / 上下分屏 TB）。
    /// </summary>
    public enum VrStereoMode
    {
        Mono = 0,
        SideBySide = 1,
        TopBottom = 2
    }

    /// <summary>
    /// 立体渲染眼别策略：Auto 遵循 OpenXR 双眼索引；ForceLeftEye 兼作「3D→单眼防晕模式」与桌面单屏预览。
    /// </summary>
    public enum VrStereoEyeOverride
    {
        AutoXrStereo = 0,
        ForceLeftEye = 1,
        ForceRightEye = 2
    }

    /// <summary>
    /// 后端解码内核类型标识（MVP 默认为 UnityNative，预留 libVLC / FFmpeg 扩展槽位）。
    /// </summary>
    public enum VrVideoBackendKind
    {
        UnityNative = 0,
        LibVlc = 1,
        Ffmpeg = 2,
        Custom = 3
    }

    /// <summary>
    /// 标准化视频解码错误负载。
    /// </summary>
    public readonly struct VrVideoError
    {
        public readonly string Code;
        public readonly string Message;
        public readonly string SourceUri;
        public readonly bool IsFatal;

        public VrVideoError(string code, string message, string sourceUri, bool isFatal = true)
        {
            Code = string.IsNullOrEmpty(code) ? "VIDEO_ERROR" : code;
            Message = string.IsNullOrEmpty(message) ? "未知视频播放错误" : message;
            SourceUri = sourceUri ?? string.Empty;
            IsFatal = isFatal;
        }

        public override string ToString()
        {
            return $"[{Code}] {Message}";
        }
    }

    /// <summary>
    /// 打开视频时的可选配置（预留外挂字幕、硬件解码、网络缓冲等跨后端参数）。
    /// </summary>
    [Serializable]
    public sealed class VrVideoOpenOptions
    {
        public bool AutoPlay = true;
        public bool Loop = false;
        public float InitialPlaybackSpeed = 1.0f;
        public float InitialVolume = 0.85f;
        public double ResumePositionSeconds = 0.0;
        public string ExternalSubtitlePath = string.Empty;
        public bool PreferHardwareDecoding = true;
    }

    /// <summary>
    /// 容器元数据 / 文件名关键词自动识别结果。
    /// </summary>
    public readonly struct VrVideoFormatGuess
    {
        public readonly VrProjectionMode Projection;
        public readonly VrStereoMode Stereo;
        public readonly bool SwapEyes;
        public readonly bool WasDetected;
        public readonly string MatchedRule;
        public readonly float SuggestedFisheyeFovDeg;

        public VrVideoFormatGuess(
            VrProjectionMode projection,
            VrStereoMode stereo,
            bool swapEyes,
            bool wasDetected,
            string matchedRule,
            float suggestedFisheyeFovDeg = 180f)
        {
            Projection = projection;
            Stereo = stereo;
            SwapEyes = swapEyes;
            WasDetected = wasDetected;
            MatchedRule = matchedRule ?? string.Empty;
            SuggestedFisheyeFovDeg = suggestedFisheyeFovDeg > 60f ? suggestedFisheyeFovDeg : 180f;
        }

        public string BuildBadgeText()
        {
            string projText = FormatProjectionShort(Projection);
            string stereoText = FormatStereoShort(Stereo);
            string swapText = SwapEyes && Stereo != VrStereoMode.Mono ? " RL互换" : string.Empty;
            return $"{projText} · {stereoText}{swapText}";
        }

        public static string FormatProjectionShort(VrProjectionMode mode)
        {
            switch (mode)
            {
                case VrProjectionMode.Flat2D: return "2D巨幕";
                case VrProjectionMode.Hemisphere180: return "180°";
                case VrProjectionMode.Sphere360: return "360°";
                case VrProjectionMode.Fisheye180: return "鱼眼180°";
                case VrProjectionMode.Eac360: return "EAC 360°";
                default: return mode.ToString();
            }
        }

        public static string FormatStereoShort(VrStereoMode mode)
        {
            switch (mode)
            {
                case VrStereoMode.Mono: return "单目";
                case VrStereoMode.SideBySide: return "SBS左右";
                case VrStereoMode.TopBottom: return "TB上下";
                default: return mode.ToString();
            }
        }
    }

    /// <summary>
    /// 自定义 HLSL Shader 实时画面调节参数（含 AMD CAS 对比度自适应锐化）。
    /// </summary>
    [Serializable]
    public struct VrImageSettings
    {
        [Range(-0.5f, 0.5f)] public float Brightness;
        [Range(0.5f, 2.0f)] public float Contrast;
        [Range(0.0f, 2.0f)] public float Saturation;
        [Range(0.5f, 2.0f)] public float Gamma;
        [Range(0.0f, 1.0f)] public float Sharpness;

        public static VrImageSettings Default => new VrImageSettings
        {
            Brightness = 0.0f,
            Contrast = 1.0f,
            Saturation = 1.0f,
            Gamma = 1.0f,
            Sharpness = 0.30f
        };
    }

    /// <summary>
    /// 2D 巨幕与全景穹顶空间几何与立体舒适度参数。
    /// </summary>
    [Serializable]
    public struct VrScreenSettings
    {
        /// <summary>2D 巨幕距人眼距离（米），建议保持在 2.1m ~ 8.0m（UI 面板位于 1.8m 甜区）。</summary>
        [Range(2.1f, 8.0f)] public float ScreenDistanceMeters;

        /// <summary>2D 巨幕水平宽度（米），高度根据视频宽高比自动匹配。</summary>
        [Range(1.6f, 8.0f)] public float ScreenWidthMeters;

        /// <summary>2D 巨幕水平弯曲弧度（度），0° 为纯平面，最大 110° 曲面 IMAX 巨幕。</summary>
        [Range(0f, 110f)] public float ScreenCurvatureDeg;

        /// <summary>画面水平基准偏移（度）。</summary>
        [Range(-180f, 180f)] public float DomeYawOffsetDeg;

        /// <summary>画面高低 / 俯仰基准倾角（度，-60°~+60°；正值把画面下半部分抬高到平视眼前，无需低头，也适合半躺观影）。</summary>
        [Range(-60f, 60f)] public float DomePitchOffsetDeg;

        /// <summary>画面水平滚转校正（度，-15°~+15°；修正部分手持/三脚架倾斜拍摄的地平线歪斜）。</summary>
        [Range(-15f, 15f)] public float DomeRollOffsetDeg;

        /// <summary>双鱼眼镜头视场角（度），常用预设：180° / 190°(RF5.2) / 200°(MKX200) / 220°(VRCA220)。</summary>
        [Range(140f, 230f)] public float FisheyeFovDeg;

        /// <summary>
        /// 立体汇聚 / 防斗鸡眼微调（度）：
        /// 正值将近景光学推远、放松双眼内聚（显著缓解 VR180 近距离特写斗鸡眼与聚焦疲劳）；负值拉近景深。
        /// </summary>
        [Range(-12f, 12f)] public float StereoConvergenceDeg;

        /// <summary>立体垂直眼高微调（度），修正部分双摄片源左右镜头轻微上下错位导致的重影。</summary>
        [Range(-4f, 4f)] public float StereoVerticalDeg;

        /// <summary>180°/360°/鱼眼视野缩放倍率（0.70x 缩小/拉远主体缓解近景压迫感，1.40x 放大细节）。</summary>
        [Range(0.70f, 1.40f)] public float DomeZoom;

        public static VrScreenSettings Default => new VrScreenSettings
        {
            ScreenDistanceMeters = 3.2f,
            ScreenWidthMeters = 3.6f,
            ScreenCurvatureDeg = 25f,
            DomeYawOffsetDeg = 0f,
            DomePitchOffsetDeg = 0f,
            DomeRollOffsetDeg = 0f,
            FisheyeFovDeg = 180f,
            StereoConvergenceDeg = 0f,
            StereoVerticalDeg = 0f,
            DomeZoom = 1.0f
        };
    }
}
