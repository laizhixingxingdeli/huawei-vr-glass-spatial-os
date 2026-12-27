using System;
using UnityEngine;

namespace HvrApps.VrPlayer.Playback
{
    /// <summary>
    /// VR 视频播放器统一解码后端接口（核心解耦边界）：
    /// 上层投影渲染器 (VrVideoProjectionRig) 与甜区播控 UI (VrPlayerControlBar) 仅依赖此接口。
    ///
    /// - MVP 默认实现：UnityVideoPlayerBackend（基于 UnityEngine.Video.VideoPlayer -> RenderTexture）
    /// - 未来无痛扩展：实现本接口并向 VrVideoBackendFactory 注册即可切换至 libVLC (VLC-Unity) 或 FFmpeg，
    ///   以支持 8K 软硬解、MKV/TS 封装、SMB/HTTP 局域网串流与 .srt/.ass 外挂字幕，无需修改任何 UI 与 VR 交互代码。
    /// </summary>
    public interface IVrVideoBackend : IDisposable
    {
        VrVideoBackendKind BackendKind { get; }
        string BackendDisplayName { get; }

        VrVideoPlaybackState State { get; }
        string SourceUri { get; }
        string DisplayTitle { get; }

        bool IsPlaying { get; }
        bool IsPrepared { get; }
        bool IsSeeking { get; }

        double DurationSeconds { get; }
        double CurrentTimeSeconds { get; }
        float NormalizedProgress { get; }

        int VideoWidth { get; }
        int VideoHeight { get; }
        float AspectRatio { get; }

        float Volume { get; set; }
        bool IsMuted { get; set; }
        float PlaybackSpeed { get; set; }
        bool IsLooping { get; set; }

        bool SupportsPlaybackSpeed { get; }
        bool SupportsExternalSubtitles { get; }
        bool SupportsNetworkStreams { get; }

        /// <summary>
        /// 当前解码输出的最新视频帧纹理（RenderTexture 或 Texture2D），供投影 Shader 直接绑定。
        /// </summary>
        Texture FrameTexture { get; }

        /// <summary>视频准备完成（时长、分辨率、FrameTexture 已就绪）</summary>
        event Action<IVrVideoBackend> OnPrepared;

        /// <summary>首帧已解码上传到 GPU 纹理</summary>
        event Action<IVrVideoBackend> OnFirstFrameReady;

        /// <summary>当前视频播放到结尾（非循环模式下）</summary>
        event Action<IVrVideoBackend> OnCompleted;

        /// <summary>播放状态发生变化</summary>
        event Action<IVrVideoBackend, VrVideoPlaybackState> OnStateChanged;

        /// <summary>视频纹理尺寸或纹理引用发生变化（如切片或动态码率切换）</summary>
        event Action<IVrVideoBackend, Texture, int, int> OnTextureReady;

        /// <summary>解码或 IO 异常回调</summary>
        event Action<IVrVideoBackend, VrVideoError> OnError;

        /// <summary>打开本地文件路径或媒体 URL</summary>
        void Open(string sourceUri, VrVideoOpenOptions options = null);

        void Play();
        void Pause();
        void TogglePlayPause();
        void Stop();

        /// <summary>按秒跳转到指定播放位置</summary>
        void SeekSeconds(double seconds);

        /// <summary>按归一化进度 [0..1] 跳转</summary>
        void SeekNormalized(float normalized01);

        /// <summary>相对当前时间快进/快退指定秒数</summary>
        void SeekRelative(double deltaSeconds);

        /// <summary>
        /// 预留：加载外挂字幕文件（.srt / .ass）。MVP 原生后端返回 false，供 libVLC/FFmpeg 后端实现。
        /// </summary>
        bool TryLoadExternalSubtitle(string subtitlePath);

        /// <summary>每帧由主控制器驱动的轻量轮询钩子（用于监控缓冲、首帧或原生插件帧同步）。</summary>
        void Tick(float unscaledDeltaTime);
    }
}
