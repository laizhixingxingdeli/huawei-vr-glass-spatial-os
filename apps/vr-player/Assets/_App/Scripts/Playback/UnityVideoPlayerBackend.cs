using System;
using System.IO;
using UnityEngine;
using UnityEngine.Video;

namespace HvrApps.VrPlayer.Playback
{
    /// <summary>
    /// MVP 默认视频解码实现：基于 Unity 原生 VideoPlayer（Windows Media Foundation 硬解）输出至 sRGB RenderTexture。
    /// 针对华为 VR Glass 90Hz PCVR 环境调优：
    /// - 开启 skipOnDrop 避免高码率解码偶发卡顿拖慢 90Hz 头显渲染帧率；
    /// - sRGB RenderTexture 配合 Linear 色彩空间保障准确影院灰阶；
    /// - 通过独立 AudioSource 输出音频，完整支持音量、静音、倍速与异步 Seek 防抖。
    /// </summary>
    public sealed class UnityVideoPlayerBackend : IVrVideoBackend
    {
        private readonly GameObject _hostObject;
        private readonly VideoPlayer _videoPlayer;
        private readonly AudioSource _audioSource;

        private RenderTexture _renderTexture;
        private VrVideoPlaybackState _state = VrVideoPlaybackState.Idle;
        private VrVideoOpenOptions _currentOptions = new VrVideoOpenOptions();

        private string _sourceUri = string.Empty;
        private string _displayTitle = string.Empty;
        private float _volume = 0.85f;
        private bool _isMuted;
        private float _playbackSpeed = 1.0f;
        private bool _isLooping;
        private bool _isSeeking;
        private bool _firstFrameSignaled;
        private bool _disposed;
        private long _lastFrameIndex = -1;
        private double _pendingSeekTarget = -1.0;

        public VrVideoBackendKind BackendKind => VrVideoBackendKind.UnityNative;
        public string BackendDisplayName => "Unity Native VideoPlayer (WMF)";

        public VrVideoPlaybackState State => _state;
        public string SourceUri => _sourceUri;
        public string DisplayTitle => _displayTitle;

        public bool IsPlaying => !_disposed && _videoPlayer != null && _videoPlayer.isPlaying;
        public bool IsPrepared => !_disposed && _videoPlayer != null && _videoPlayer.isPrepared;
        public bool IsSeeking => _isSeeking;

        public double DurationSeconds
        {
            get
            {
                if (_disposed || _videoPlayer == null || !_videoPlayer.isPrepared)
                {
                    return 0.0;
                }

                double length = _videoPlayer.length;
                if (double.IsNaN(length) || double.IsInfinity(length) || length < 0.0)
                {
                    return 0.0;
                }
                return length;
            }
        }

        public double CurrentTimeSeconds
        {
            get
            {
                if (_disposed || _videoPlayer == null || !_videoPlayer.isPrepared)
                {
                    return 0.0;
                }

                if (_isSeeking && _pendingSeekTarget >= 0.0)
                {
                    return _pendingSeekTarget;
                }

                double t = _videoPlayer.time;
                if (double.IsNaN(t) || double.IsInfinity(t) || t < 0.0)
                {
                    return 0.0;
                }
                return t;
            }
        }

        public float NormalizedProgress
        {
            get
            {
                double duration = DurationSeconds;
                if (duration <= 0.001)
                {
                    return 0f;
                }

                return Mathf.Clamp01((float)(CurrentTimeSeconds / duration));
            }
        }

        public int VideoWidth => _videoPlayer != null ? (int)_videoPlayer.width : 0;
        public int VideoHeight => _videoPlayer != null ? (int)_videoPlayer.height : 0;

        public float AspectRatio
        {
            get
            {
                int w = VideoWidth;
                int h = VideoHeight;
                if (w > 0 && h > 0)
                {
                    float pixelAspect = 1f;
                    if (_videoPlayer != null && _videoPlayer.pixelAspectRatioDenominator > 0)
                    {
                        pixelAspect = (float)_videoPlayer.pixelAspectRatioNumerator / _videoPlayer.pixelAspectRatioDenominator;
                    }
                    return ((float)w / h) * Mathf.Clamp(pixelAspect, 0.5f, 2.0f);
                }

                return 16f / 9f;
            }
        }

        public float Volume
        {
            get => _volume;
            set
            {
                _volume = Mathf.Clamp01(value);
                ApplyAudioState();
            }
        }

        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                _isMuted = value;
                ApplyAudioState();
            }
        }

        public float PlaybackSpeed
        {
            get => _playbackSpeed;
            set
            {
                _playbackSpeed = Mathf.Clamp(value, 0.25f, 4.0f);
                if (!_disposed && _videoPlayer != null && _videoPlayer.canSetPlaybackSpeed)
                {
                    _videoPlayer.playbackSpeed = _playbackSpeed;
                }
            }
        }

        public bool IsLooping
        {
            get => _isLooping;
            set
            {
                _isLooping = value;
                if (!_disposed && _videoPlayer != null)
                {
                    _videoPlayer.isLooping = _isLooping;
                }
            }
        }

        public bool SupportsPlaybackSpeed => _videoPlayer == null || _videoPlayer.canSetPlaybackSpeed;
        public bool SupportsExternalSubtitles => false;
        public bool SupportsNetworkStreams => true;

        public Texture FrameTexture => _renderTexture;

        public event Action<IVrVideoBackend> OnPrepared;
        public event Action<IVrVideoBackend> OnFirstFrameReady;
        public event Action<IVrVideoBackend> OnCompleted;
        public event Action<IVrVideoBackend, VrVideoPlaybackState> OnStateChanged;
        public event Action<IVrVideoBackend, Texture, int, int> OnTextureReady;
        public event Action<IVrVideoBackend, VrVideoError> OnError;

        public UnityVideoPlayerBackend(Transform hostParent = null)
        {
            _hostObject = new GameObject("UnityVideoPlayerBackend_Host");
            if (hostParent != null)
            {
                _hostObject.transform.SetParent(hostParent, false);
            }

            _audioSource = _hostObject.AddComponent<AudioSource>();
            _audioSource.playOnAwake = false;
            _audioSource.spatialBlend = 0f; // 影院双声道直出，避免转头导致声像衰减
            _audioSource.dopplerLevel = 0f;

            _videoPlayer = _hostObject.AddComponent<VideoPlayer>();
            _videoPlayer.playOnAwake = false;
            _videoPlayer.source = VideoSource.Url;
            _videoPlayer.renderMode = VideoRenderMode.RenderTexture;
            _videoPlayer.aspectRatio = VideoAspectRatio.Stretch;
            _videoPlayer.audioOutputMode = VideoAudioOutputMode.AudioSource;
            _videoPlayer.controlledAudioTrackCount = 1;
            _videoPlayer.EnableAudioTrack(0, true);
            _videoPlayer.SetTargetAudioSource(0, _audioSource);
            _videoPlayer.skipOnDrop = true;
            _videoPlayer.waitForFirstFrame = true;
            _videoPlayer.sendFrameReadyEvents = false;

            _videoPlayer.prepareCompleted += HandlePrepareCompleted;
            _videoPlayer.loopPointReached += HandleLoopPointReached;
            _videoPlayer.errorReceived += HandleErrorReceived;
            _videoPlayer.seekCompleted += HandleSeekCompleted;

            ApplyAudioState();
        }

        public void Open(string sourceUri, VrVideoOpenOptions options = null)
        {
            ThrowIfDisposed();

            if (string.IsNullOrWhiteSpace(sourceUri))
            {
                RaiseError("EMPTY_URI", "视频路径或地址为空。", sourceUri);
                return;
            }

            _currentOptions = options ?? new VrVideoOpenOptions();
            _isLooping = _currentOptions.Loop;
            _volume = Mathf.Clamp01(_currentOptions.InitialVolume);
            _playbackSpeed = Mathf.Clamp(_currentOptions.InitialPlaybackSpeed, 0.25f, 4.0f);

            string resolvedUrl = NormalizeSourceUri(sourceUri, out bool isLocalFile, out string localPath);
            if (isLocalFile && !File.Exists(localPath))
            {
                RaiseError("FILE_NOT_FOUND", $"找不到视频文件：{localPath}", sourceUri);
                return;
            }

            _videoPlayer.Stop();
            _isSeeking = false;
            _pendingSeekTarget = -1.0;
            _firstFrameSignaled = false;
            _lastFrameIndex = -1;

            _sourceUri = resolvedUrl;
            _displayTitle = ExtractDisplayTitle(sourceUri);

            _videoPlayer.isLooping = _isLooping;
            _videoPlayer.url = resolvedUrl;
            ApplyAudioState();

            SetState(VrVideoPlaybackState.Preparing);
            _videoPlayer.Prepare();
        }

        public void Play()
        {
            if (_disposed || _videoPlayer == null)
            {
                return;
            }

            if (!_videoPlayer.isPrepared)
            {
                if (!string.IsNullOrEmpty(_sourceUri) && _state != VrVideoPlaybackState.Preparing)
                {
                    _currentOptions.AutoPlay = true;
                    SetState(VrVideoPlaybackState.Preparing);
                    _videoPlayer.Prepare();
                }
                return;
            }

            if (_state == VrVideoPlaybackState.Completed)
            {
                _videoPlayer.time = 0.0;
            }

            if (_videoPlayer.canSetPlaybackSpeed)
            {
                _videoPlayer.playbackSpeed = _playbackSpeed;
            }

            _videoPlayer.Play();
            SetState(VrVideoPlaybackState.Playing);
        }

        public void Pause()
        {
            if (_disposed || _videoPlayer == null || !_videoPlayer.isPrepared)
            {
                return;
            }

            _videoPlayer.Pause();
            SetState(VrVideoPlaybackState.Paused);
        }

        public void TogglePlayPause()
        {
            if (IsPlaying)
            {
                Pause();
            }
            else
            {
                Play();
            }
        }

        public void Stop()
        {
            if (_disposed || _videoPlayer == null)
            {
                return;
            }

            _isSeeking = false;
            _pendingSeekTarget = -1.0;
            _firstFrameSignaled = false;
            _videoPlayer.Stop();
            SetState(VrVideoPlaybackState.Idle);
        }

        public void SeekSeconds(double seconds)
        {
            if (_disposed || _videoPlayer == null || !_videoPlayer.isPrepared || !_videoPlayer.canSetTime)
            {
                return;
            }

            double duration = DurationSeconds;
            double clamped = duration > 0.0 ? Math.Max(0.0, Math.Min(seconds, duration - 0.05)) : Math.Max(0.0, seconds);

            _isSeeking = true;
            _pendingSeekTarget = clamped;
            _videoPlayer.time = clamped;

            if (_state == VrVideoPlaybackState.Completed)
            {
                SetState(VrVideoPlaybackState.Paused);
            }
        }

        public void SeekNormalized(float normalized01)
        {
            double duration = DurationSeconds;
            if (duration <= 0.001)
            {
                return;
            }

            SeekSeconds(Mathf.Clamp01(normalized01) * duration);
        }

        public void SeekRelative(double deltaSeconds)
        {
            SeekSeconds(CurrentTimeSeconds + deltaSeconds);
        }

        public bool TryLoadExternalSubtitle(string subtitlePath)
        {
            // MVP 原生 Unity VideoPlayer 不支持外挂 .srt/.ass 字幕；未来 libVLC / FFmpeg 后端将接管此处。
            Debug.LogWarning("[VrPlayer] 当前 UnityVideoPlayerBackend 暂不支持外挂字幕，后续切换至 libVLC / FFmpeg 后端后将自动启用。");
            return false;
        }

        public void Tick(float unscaledDeltaTime)
        {
            if (_disposed || _videoPlayer == null || !_videoPlayer.isPrepared)
            {
                return;
            }

            if (!_firstFrameSignaled && _videoPlayer.frame >= 0 && _videoPlayer.frame != _lastFrameIndex)
            {
                _lastFrameIndex = _videoPlayer.frame;
                _firstFrameSignaled = true;
                OnFirstFrameReady?.Invoke(this);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_videoPlayer != null)
            {
                _videoPlayer.prepareCompleted -= HandlePrepareCompleted;
                _videoPlayer.loopPointReached -= HandleLoopPointReached;
                _videoPlayer.errorReceived -= HandleErrorReceived;
                _videoPlayer.seekCompleted -= HandleSeekCompleted;
                _videoPlayer.Stop();
                _videoPlayer.targetTexture = null;
            }

            ReleaseRenderTexture();

            if (_hostObject != null)
            {
                UnityEngine.Object.Destroy(_hostObject);
            }
        }

        private void HandlePrepareCompleted(VideoPlayer source)
        {
            if (_disposed)
            {
                return;
            }

            int width = source.width > 0 ? (int)source.width : 1920;
            int height = source.height > 0 ? (int)source.height : 1080;

            EnsureRenderTexture(width, height);
            source.targetTexture = _renderTexture;

            if (source.audioTrackCount > 0)
            {
                source.EnableAudioTrack(0, true);
                source.SetTargetAudioSource(0, _audioSource);
            }

            if (source.canSetPlaybackSpeed)
            {
                source.playbackSpeed = _playbackSpeed;
            }

            ApplyAudioState();
            SetState(VrVideoPlaybackState.Ready);

            OnTextureReady?.Invoke(this, _renderTexture, width, height);
            OnPrepared?.Invoke(this);

            if (_currentOptions != null && _currentOptions.AutoPlay)
            {
                Play();
            }
            else
            {
                // 停在首帧以显示画面预览
                source.Play();
                source.Pause();
                SetState(VrVideoPlaybackState.Paused);
            }
        }

        private void HandleLoopPointReached(VideoPlayer source)
        {
            if (_disposed || _isLooping)
            {
                return;
            }

            SetState(VrVideoPlaybackState.Completed);
            OnCompleted?.Invoke(this);
        }

        private void HandleSeekCompleted(VideoPlayer source)
        {
            _isSeeking = false;
            _pendingSeekTarget = -1.0;
        }

        private void HandleErrorReceived(VideoPlayer source, string message)
        {
            if (_disposed)
            {
                return;
            }

            string hint = string.Empty;
            string ext = Path.GetExtension(_sourceUri).ToLowerInvariant();
            if (ext == ".mkv" || ext == ".ts" || ext == ".flv" || ext == ".rmvb")
            {
                hint = $"（提示：Unity 原生解码器对 {ext} 容器支持有限，建议转为 MP4/H.264/HEVC 或后续接入 libVLC/FFmpeg 后端）";
            }
            else if (message.IndexOf("HEVC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     message.IndexOf("codec", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                hint = "（提示：若为 H.265/HEVC 4K/8K 视频，请确认 Windows 已安装 HEVC 视频扩展，或后续切换至 libVLC/FFmpeg 后端）";
            }

            RaiseError("UNITY_VIDEO_ERROR", $"{message}{hint}", _sourceUri);
        }

        private void EnsureRenderTexture(int width, int height)
        {
            int safeW = Mathf.Clamp(width, 64, 8192);
            int safeH = Mathf.Clamp(height, 64, 8192);

            if (_renderTexture != null && _renderTexture.width == safeW && _renderTexture.height == safeH)
            {
                return;
            }

            if (_videoPlayer != null && _videoPlayer.targetTexture == _renderTexture)
            {
                _videoPlayer.targetTexture = null;
            }
            ReleaseRenderTexture();

            // 关闭 VideoPlayer RT 的自动 Mipmap：
            // 1) 避免 Unity D3D11 VideoPlayer 写 mip-0 时 mip-1+ 过期/黑边或三线性盒式滤波糊化 4K/8K 细节；
            // 2) 配合 HvrVrVideoProjection.shader 的 Mip-0 Catmull-Rom 放大 + 4-Tap RGSS 超采样缩小，
            //    画质更锐利，同时为 8K (8192x4096) 视频省下 ~43MB 显存与 60Hz Mipmap 生成开销。
            var desc = new RenderTextureDescriptor(safeW, safeH, RenderTextureFormat.ARGB32, 0)
            {
                sRGB = true,
                useMipMap = false,
                autoGenerateMips = false,
                msaaSamples = 1
            };

            _renderTexture = new RenderTexture(desc)
            {
                name = $"VrVideoRT_{safeW}x{safeH}_Mip0Pure",
                filterMode = FilterMode.Bilinear,
                anisoLevel = 1,
                wrapMode = TextureWrapMode.Clamp
            };
            _renderTexture.Create();

            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = _renderTexture;
            GL.Clear(false, true, Color.black);
            RenderTexture.active = prev;
        }

        private void ReleaseRenderTexture()
        {
            if (_renderTexture != null)
            {
                if (RenderTexture.active == _renderTexture)
                {
                    RenderTexture.active = null;
                }
                _renderTexture.Release();
                UnityEngine.Object.Destroy(_renderTexture);
                _renderTexture = null;
            }
        }

        private void ApplyAudioState()
        {
            if (_audioSource != null)
            {
                _audioSource.volume = _isMuted ? 0f : _volume;
                _audioSource.mute = _isMuted;
            }
        }

        private void SetState(VrVideoPlaybackState next)
        {
            if (_state != next)
            {
                _state = next;
                OnStateChanged?.Invoke(this, next);
            }
        }

        private void RaiseError(string code, string message, string uri)
        {
            SetState(VrVideoPlaybackState.Error);
            var err = new VrVideoError(code, message, uri, true);
            Debug.LogError($"[VrPlayer][UnityVideoPlayerBackend] {err}");
            OnError?.Invoke(this, err);
        }

        private static string NormalizeSourceUri(string raw, out bool isLocalFile, out string localPath)
        {
            string trimmed = raw.Trim().Trim('"');
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
            {
                isLocalFile = false;
                localPath = string.Empty;
                return trimmed;
            }

            if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                isLocalFile = true;
                try
                {
                    localPath = new Uri(trimmed).LocalPath;
                    return localPath;
                }
                catch
                {
                    localPath = trimmed.Substring("file://".Length);
                    return localPath;
                }
            }

            isLocalFile = true;
            localPath = Path.GetFullPath(trimmed);
            return localPath;
        }

        private static string ExtractDisplayTitle(string sourceUri)
        {
            if (string.IsNullOrWhiteSpace(sourceUri))
            {
                return "未加载视频";
            }

            try
            {
                string name = Path.GetFileName(sourceUri.Trim().Trim('"'));
                return string.IsNullOrEmpty(name) ? sourceUri : name;
            }
            catch
            {
                return sourceUri;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(UnityVideoPlayerBackend));
            }
        }
    }
}
