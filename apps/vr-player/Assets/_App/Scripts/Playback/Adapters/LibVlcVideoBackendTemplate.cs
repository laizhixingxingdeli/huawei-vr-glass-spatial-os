using System;
using System.IO;
using UnityEngine;
#if HVR_ENABLE_LIBVLC
using LibVLCSharp;
#endif

namespace HvrApps.VrPlayer.Playback.Adapters
{
    /// <summary>
    /// libVLC (VLC-Unity / LibVLCSharp) 8K/MKV/SMB/ASS 后端扩展适配状态与推荐启动参数。
    ///
    /// 【如何无痛启用 libVLC 解码内核（零修改 UI / Shader / 投影代码）】
    /// 1. 在 Unity Asset Store 或 VideoLAN 官方仓库获取 VLC for Unity (Windows x64) 并导入 Assets/VLCUnity/；
    /// 2. 在 Project Settings -> Player -> Scripting Define Symbols 中添加 `HVR_ENABLE_LIBVLC`；
    /// 3. 本文件中的 LibVlcBackendAutoRegistrar 将在运行时自动向 VrVideoBackendFactory 注册 LibVlcBackendProvider；
    /// 4. 将场景中 [VR_VideoPlayer] 上 AppController 的 `_preferredBackend` 设为 `VrVideoBackendKind.LibVlc` 即可生效。
    /// </summary>
    public static class LibVlcIntegrationInfo
    {
#if HVR_ENABLE_LIBVLC
        public const bool IsCompiledIn = true;
#else
        public const bool IsCompiledIn = false;
#endif

        /// <summary>
        /// 面向 RTX 4070 SUPER + 华为 VR Glass 90Hz PCVR 观影调优的 libVLC 实例初始化参数：
        /// - 启用 D3D11VA GPU 零拷贝硬解（支持 8K 60fps HEVC/AV1）；
        /// - 关闭 libVLC 默认视频标题叠加，交由 VrPlayerControlBar 甜区 UI 渲染；
        /// - 支持 SMBv2/v3 局域网共享与 1.5 秒网络缓冲防抖。
        /// </summary>
        public static readonly string[] RecommendedVlcOptions =
        {
            "--no-osd",
            "--no-video-title-show",
            "--avcodec-hw=d3d11va",
            "--network-caching=1500",
            "--file-caching=600",
            "--drop-late-frames",
            "--skip-frames"
        };
    }

#if HVR_ENABLE_LIBVLC
    /// <summary>
    /// 启动时自动向 VrVideoBackendFactory 注册 libVLC 解码后端提供者。
    /// </summary>
    internal static class LibVlcBackendAutoRegistrar
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            VrVideoBackendFactory.RegisterProvider(new LibVlcBackendProvider());
        }
    }

    public sealed class LibVlcBackendProvider : IVrVideoBackendProvider
    {
        public VrVideoBackendKind Kind => VrVideoBackendKind.LibVlc;
        public string DisplayName => "libVLC 4.0 (D3D11VA 8K / MKV / SMB)";
        public bool IsAvailable => true;

        public IVrVideoBackend Create(Transform hostParent)
        {
            return new LibVlcVideoBackend();
        }
    }

    /// <summary>
    /// 基于 LibVLCSharp + VLC-Unity 的 IVrVideoBackend 实现模板：
    /// 直接将 D3D11 外部纹理绑定到 FrameTexture，供 HvrVrVideoProjection.shader 零拷贝渲染。
    /// </summary>
    public sealed class LibVlcVideoBackend : IVrVideoBackend
    {
        private LibVLC _libVlc;
        private MediaPlayer _mediaPlayer;
        private Texture2D _externalTexture;
        private RenderTexture _srgbBlitTarget;

        private VrVideoPlaybackState _state = VrVideoPlaybackState.Idle;
        private string _sourceUri = string.Empty;
        private string _displayTitle = string.Empty;
        private float _volume = 0.85f;
        private bool _isMuted;
        private float _playbackSpeed = 1.0f;
        private bool _isLooping;
        private int _videoWidth;
        private int _videoHeight;
        private bool _hasFiredPrepared;
        private bool _hasFiredFirstFrame;
        private bool _disposed;

        public VrVideoBackendKind BackendKind => VrVideoBackendKind.LibVlc;
        public string BackendDisplayName => "libVLC (D3D11VA / 8K / SMB)";
        public VrVideoPlaybackState State => _state;
        public string SourceUri => _sourceUri;
        public string DisplayTitle => _displayTitle;

        public bool IsPlaying => _mediaPlayer != null && _mediaPlayer.IsPlaying;
        public bool IsPrepared => _hasFiredPrepared;
        public bool IsSeeking => false;

        public double DurationSeconds => _mediaPlayer != null && _mediaPlayer.Length > 0 ? _mediaPlayer.Length / 1000.0 : 0.0;
        public double CurrentTimeSeconds => _mediaPlayer != null && _mediaPlayer.Time >= 0 ? _mediaPlayer.Time / 1000.0 : 0.0;
        public float NormalizedProgress => DurationSeconds > 0.001 ? Mathf.Clamp01((float)(CurrentTimeSeconds / DurationSeconds)) : 0f;

        public int VideoWidth => _videoWidth;
        public int VideoHeight => _videoHeight;
        public float AspectRatio => _videoHeight > 0 ? (float)_videoWidth / _videoHeight : 16f / 9f;

        public float Volume
        {
            get => _volume;
            set
            {
                _volume = Mathf.Clamp01(value);
                if (_mediaPlayer != null && !_isMuted)
                {
                    _mediaPlayer.SetVolume(Mathf.RoundToInt(_volume * 100f));
                }
            }
        }

        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                _isMuted = value;
                if (_mediaPlayer != null)
                {
                    _mediaPlayer.Mute = _isMuted;
                }
            }
        }

        public float PlaybackSpeed
        {
            get => _playbackSpeed;
            set
            {
                _playbackSpeed = Mathf.Clamp(value, 0.25f, 4.0f);
                _mediaPlayer?.SetRate(_playbackSpeed);
            }
        }

        public bool IsLooping
        {
            get => _isLooping;
            set => _isLooping = value;
        }

        public bool SupportsPlaybackSpeed => true;
        public bool SupportsExternalSubtitles => true;
        public bool SupportsNetworkStreams => true;
        public Texture FrameTexture => _srgbBlitTarget != null ? (Texture)_srgbBlitTarget : _externalTexture;

        public event Action<IVrVideoBackend> OnPrepared;
        public event Action<IVrVideoBackend> OnFirstFrameReady;
        public event Action<IVrVideoBackend> OnCompleted;
        public event Action<IVrVideoBackend, VrVideoPlaybackState> OnStateChanged;
        public event Action<IVrVideoBackend, Texture, int, int> OnTextureReady;
        public event Action<IVrVideoBackend, VrVideoError> OnError;

        public LibVlcVideoBackend()
        {
            Core.Initialize(Application.dataPath);
            _libVlc = new LibVLC(enableDebugLogs: false, LibVlcIntegrationInfo.RecommendedVlcOptions);
            _mediaPlayer = new MediaPlayer(_libVlc);
        }

        public void Open(string sourceUri, VrVideoOpenOptions options = null)
        {
            if (_disposed || string.IsNullOrWhiteSpace(sourceUri))
            {
                return;
            }

            options ??= new VrVideoOpenOptions();
            _sourceUri = sourceUri;
            _displayTitle = Path.GetFileName(sourceUri);
            _isLooping = options.Loop;
            _hasFiredPrepared = false;
            _hasFiredFirstFrame = false;

            SetState(VrVideoPlaybackState.Preparing);

            FromType fromType = Uri.TryCreate(sourceUri, UriKind.Absolute, out Uri parsed) &&
                                !parsed.IsFile
                ? FromType.FromLocation
                : FromType.FromPath;

            using var media = new Media(new Uri(sourceUri));
            if (fromType == FromType.FromPath && File.Exists(sourceUri))
            {
                using var localMedia = new Media(sourceUri, FromType.FromPath);
                _mediaPlayer.Media = localMedia;
            }
            else
            {
                _mediaPlayer.Media = media;
            }

            Volume = options.InitialVolume;
            PlaybackSpeed = options.InitialPlaybackSpeed;

            if (options.AutoPlay)
            {
                _mediaPlayer.Play();
                SetState(VrVideoPlaybackState.Playing);
            }
            else
            {
                SetState(VrVideoPlaybackState.Ready);
            }

            if (options.ResumePositionSeconds >= 1.0)
            {
                SeekSeconds(options.ResumePositionSeconds);
            }

            if (!string.IsNullOrEmpty(options.ExternalSubtitlePath))
            {
                TryLoadExternalSubtitle(options.ExternalSubtitlePath);
            }
        }

        public void Play()
        {
            if (_mediaPlayer == null) return;
            _mediaPlayer.Play();
            SetState(VrVideoPlaybackState.Playing);
        }

        public void Pause()
        {
            if (_mediaPlayer == null) return;
            _mediaPlayer.SetPause(true);
            SetState(VrVideoPlaybackState.Paused);
        }

        public void TogglePlayPause()
        {
            if (IsPlaying) Pause();
            else Play();
        }

        public void Stop()
        {
            if (_mediaPlayer == null) return;
            _mediaPlayer.Stop();
            SetState(VrVideoPlaybackState.Idle);
        }

        public void SeekSeconds(double seconds)
        {
            if (_mediaPlayer == null) return;
            long targetMs = (long)Math.Max(0.0, seconds * 1000.0);
            _mediaPlayer.SetTime(targetMs);
        }

        public void SeekNormalized(float normalized01)
        {
            if (_mediaPlayer == null) return;
            _mediaPlayer.SetPosition(Mathf.Clamp01(normalized01));
        }

        public void SeekRelative(double deltaSeconds)
        {
            SeekSeconds(CurrentTimeSeconds + deltaSeconds);
        }

        public bool TryLoadExternalSubtitle(string subtitlePath)
        {
            if (_mediaPlayer == null || string.IsNullOrWhiteSpace(subtitlePath) || !File.Exists(subtitlePath))
            {
                return false;
            }

            return _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, new Uri(subtitlePath).AbsoluteUri, true);
        }

        public void Tick(float unscaledDeltaTime)
        {
            if (_disposed || _mediaPlayer == null)
            {
                return;
            }

            // 轮询原生 D3D11 纹理指针并同步给 Unity Texture2D（VLC-Unity 标准零拷贝路径）
            IntPtr texPtr = _mediaPlayer.GetTexture(0, 0, out bool updated);
            if (texPtr != IntPtr.Zero)
            {
                uint w = 0, h = 0;
                _mediaPlayer.Size(0, ref w, ref h);
                if (w > 0 && h > 0)
                {
                    if (_externalTexture == null || _videoWidth != (int)w || _videoHeight != (int)h)
                    {
                        _videoWidth = (int)w;
                        _videoHeight = (int)h;
                        _externalTexture = Texture2D.CreateExternalTexture(
                            _videoWidth,
                            _videoHeight,
                            TextureFormat.RGBA32,
                            false,
                            true,
                            texPtr);
                        EnsureSrgbBlitTarget(_videoWidth, _videoHeight);
                        OnTextureReady?.Invoke(this, FrameTexture, _videoWidth, _videoHeight);
                    }
                    else if (updated)
                    {
                        _externalTexture.UpdateExternalTexture(texPtr);
                    }

                    if (_srgbBlitTarget != null && _externalTexture != null)
                    {
                        Graphics.Blit(_externalTexture, _srgbBlitTarget);
                    }

                    if (!_hasFiredPrepared)
                    {
                        _hasFiredPrepared = true;
                        OnPrepared?.Invoke(this);
                    }

                    if (!_hasFiredFirstFrame)
                    {
                        _hasFiredFirstFrame = true;
                        OnFirstFrameReady?.Invoke(this);
                    }
                }
            }

            if (_mediaPlayer.State == VLCState.Ended)
            {
                if (_isLooping)
                {
                    _mediaPlayer.Stop();
                    _mediaPlayer.Play();
                }
                else if (_state != VrVideoPlaybackState.Completed)
                {
                    SetState(VrVideoPlaybackState.Completed);
                    OnCompleted?.Invoke(this);
                }
            }
            else if (_mediaPlayer.State == VLCState.Error && _state != VrVideoPlaybackState.Error)
            {
                SetState(VrVideoPlaybackState.Error);
                OnError?.Invoke(this, new VrVideoError("LIBVLC_ERROR", "libVLC 解码失败，请检查文件编码或网络地址", _sourceUri, true));
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _mediaPlayer?.Stop();
            _mediaPlayer?.Dispose();
            _mediaPlayer = null;

            _libVlc?.Dispose();
            _libVlc = null;

            if (_srgbBlitTarget != null)
            {
                _srgbBlitTarget.Release();
                UnityEngine.Object.Destroy(_srgbBlitTarget);
                _srgbBlitTarget = null;
            }

            if (_externalTexture != null)
            {
                UnityEngine.Object.Destroy(_externalTexture);
                _externalTexture = null;
            }
        }

        private void EnsureSrgbBlitTarget(int width, int height)
        {
            if (_srgbBlitTarget != null && _srgbBlitTarget.width == width && _srgbBlitTarget.height == height)
            {
                return;
            }

            if (_srgbBlitTarget != null)
            {
                _srgbBlitTarget.Release();
                UnityEngine.Object.Destroy(_srgbBlitTarget);
            }

            _srgbBlitTarget = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "HvrLibVlcFrameRT",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            _srgbBlitTarget.Create();
        }

        private void SetState(VrVideoPlaybackState next)
        {
            if (_state == next) return;
            _state = next;
            OnStateChanged?.Invoke(this, next);
        }
    }
#endif
}
