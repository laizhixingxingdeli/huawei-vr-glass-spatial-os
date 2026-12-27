using System;
using System.Runtime.InteropServices;
using System.Text;

namespace HvrApps.VrPlayer.Playback
{
    public enum HvrDxvaNativeState
    {
        Idle      = 0,
        Opening   = 1,
        Ready     = 2,
        Playing   = 3,
        Paused    = 4,
        Completed = 5,
        Error     = 6
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HvrDxvaNativeInfo
    {
        public int state;
        public uint width;
        public uint height;
        public double duration_sec;
        public double current_time_sec;
        public double fps;
        public int has_audio;
        public uint audio_sample_rate;
        public uint audio_channels;
        public int is_seeking;
        public int is_hardware_zero_copy;
        public ulong decoded_frames;
        public ulong presented_frames;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HvrDxvaBufferStats
    {
        public uint buffered_video_frames;
        public uint buffered_audio_ms;
        public ulong dropped_frames;
        public int is_network_stream;
    }

    /// <summary>
    /// 自研零拷贝 D3D11VA 8K 60fps 10-bit 硬件视频解码引擎（hvr_dxva_player.dll）P/Invoke 桥接。
    /// 彻底消除 Unity VideoPlayer 在 8K Main10 HEVC 下的 CPU 软解回退与 4GB+ 内存暴涨问题。
    /// </summary>
    public static class HvrDxvaPlayerNative
    {
        private const string DllName = "hvr_dxva_player";

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_dxva_create_session();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_destroy_session(int sessionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_dxva_open(
            int sessionId,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string pathUtf8,
            uint targetAudioSampleRate,
            double startSec,
            int autoPlay,
            int loop);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_set_unity_target_texture(int sessionId, IntPtr d3d11Tex2dPtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr hvr_dxva_get_render_event_func();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_play(int sessionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_pause(int sessionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_stop(int sessionId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_seek(int sessionId, double seconds);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_set_speed(int sessionId, float speed);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_dxva_set_loop(int sessionId, int loop);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_dxva_get_info(int sessionId, out HvrDxvaNativeInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_dxva_get_buffer_stats(int sessionId, out HvrDxvaBufferStats outStats);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int hvr_dxva_get_error(int sessionId, byte[] dstUtf8, uint dstBytes);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint hvr_dxva_read_audio_pcm(
            int sessionId,
            [Out] float[] dstInterleaved,
            uint framesRequested,
            uint dstChannels);

        public static string GetErrorString(int sessionId)
        {
            var buf = new byte[512];
            int len = hvr_dxva_get_error(sessionId, buf, (uint)buf.Length);
            return len > 0 ? Encoding.UTF8.GetString(buf, 0, len) : "未知硬件解码错误";
        }
#else
        public static int hvr_dxva_create_session() => 0;
        public static void hvr_dxva_destroy_session(int sessionId) { }
        public static int hvr_dxva_open(int sessionId, string pathUtf8, uint targetAudioSampleRate, double startSec, int autoPlay, int loop) => 0;
        public static void hvr_dxva_set_unity_target_texture(int sessionId, IntPtr d3d11Tex2dPtr) { }
        public static IntPtr hvr_dxva_get_render_event_func() => IntPtr.Zero;
        public static void hvr_dxva_play(int sessionId) { }
        public static void hvr_dxva_pause(int sessionId) { }
        public static void hvr_dxva_stop(int sessionId) { }
        public static void hvr_dxva_seek(int sessionId, double seconds) { }
        public static void hvr_dxva_set_speed(int sessionId, float speed) { }
        public static void hvr_dxva_set_loop(int sessionId, int loop) { }
        public static int hvr_dxva_get_info(int sessionId, out HvrDxvaNativeInfo outInfo) { outInfo = default; return 0; }
        public static int hvr_dxva_get_buffer_stats(int sessionId, out HvrDxvaBufferStats outStats) { outStats = default; return 0; }
        public static uint hvr_dxva_read_audio_pcm(int sessionId, float[] dstInterleaved, uint framesRequested, uint dstChannels) => 0;
        public static string GetErrorString(int sessionId) => "不支持当前平台";
#endif
    }
}
