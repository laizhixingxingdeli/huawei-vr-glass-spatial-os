using System;
using System.Collections.Generic;
using UnityEngine;

namespace HvrApps.VrPlayer.Playback
{
    /// <summary>
    /// 外部解码后端提供者接口（未来接入 VLC-Unity / FFmpeg 插件时，只需实现本接口并向 VrVideoBackendFactory 注册）。
    /// </summary>
    public interface IVrVideoBackendProvider
    {
        VrVideoBackendKind Kind { get; }
        string DisplayName { get; }
        bool IsAvailable { get; }
        IVrVideoBackend Create(Transform hostParent);
    }

    /// <summary>
    /// 视频解码后端工厂与注册中心：
    /// - MVP 默认提供 UnityNative (UnityVideoPlayerBackend)；
    /// - 未来接入 libVLC (8K/MKV/SMB/ASS字幕) 或 FFmpeg 时，无需改动 AppController、投影 Shader 或任何 UI 脚本，
    ///   只需在启动阶段调用 VrVideoBackendFactory.RegisterProvider(new LibVlcBackendProvider()) 并切换偏好后端即可。
    /// </summary>
    public static class VrVideoBackendFactory
    {
        private static readonly Dictionary<VrVideoBackendKind, IVrVideoBackendProvider> s_Providers =
            new Dictionary<VrVideoBackendKind, IVrVideoBackendProvider>(4);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetProviders()
        {
            s_Providers.Clear();
            RegisterBuiltInProviders();
        }

        static VrVideoBackendFactory()
        {
            RegisterBuiltInProviders();
        }

        public static void RegisterProvider(IVrVideoBackendProvider provider)
        {
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }

            s_Providers[provider.Kind] = provider;
        }

        public static bool IsBackendAvailable(VrVideoBackendKind kind)
        {
            return s_Providers.TryGetValue(kind, out var provider) && provider != null && provider.IsAvailable;
        }

        public static IVrVideoBackend Create(VrVideoBackendKind preferredKind, Transform hostParent = null)
        {
            if (s_Providers.TryGetValue(preferredKind, out var provider) && provider != null && provider.IsAvailable)
            {
                return provider.Create(hostParent);
            }

            if (preferredKind != VrVideoBackendKind.UnityNative)
            {
                Debug.LogWarning(
                    $"[VrPlayer] 请求的解码后端 '{preferredKind}' 尚未安装或不可用，自动回退至默认后端 UnityNative (UnityVideoPlayerBackend)。");
            }

            return new UnityVideoPlayerBackend(hostParent);
        }

        private static void RegisterBuiltInProviders()
        {
            s_Providers[VrVideoBackendKind.UnityNative] = new UnityNativeBackendProvider();
        }

        private sealed class UnityNativeBackendProvider : IVrVideoBackendProvider
        {
            public VrVideoBackendKind Kind => VrVideoBackendKind.UnityNative;
            public string DisplayName => "HVR D3D11VA Zero-Copy 8K + Unity Fallback";
            public bool IsAvailable => true;

            public IVrVideoBackend Create(Transform hostParent)
            {
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
                return new VrHybridVideoBackend(hostParent);
#else
                return new UnityVideoPlayerBackend(hostParent);
#endif
            }
        }
    }
}
