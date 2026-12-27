using System;
using System.Runtime.InteropServices;
using System.Text;

namespace HvrApps.VrHome.Browser
{
    [StructLayout(LayoutKind.Sequential)]
    public struct HvrBrowserFrameInfo
    {
        public uint width;
        public uint height;
        public ulong frame_sequence;
        public int is_ready;
        public int is_loading;
        public int can_go_back;
        public int can_go_forward;
        public int input_focused;
        public int is_muted;
    }

    public static class HvrVrBrowserNative
    {
        private const string DllName = "hvr_vr_browser";

        public const int MouseMove       = 0;
        public const int MouseLeftDown   = 1;
        public const int MouseLeftUp     = 2;
        public const int MouseRightDown  = 3;
        public const int MouseRightUp    = 4;
        public const int MouseMiddleDown = 5;
        public const int MouseMiddleUp   = 6;
        public const int MouseWheel      = 7;
        public const int MouseLeave      = 8;

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr hvr_browser_create(
            uint width,
            uint height,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string initialUrlUtf8,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string userDataDirUtf8);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_destroy(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_browser_get_info(IntPtr handle, out HvrBrowserFrameInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_browser_copy_latest_bgra(
            IntPtr handle,
            IntPtr dstBgra,
            uint dstBytes,
            ulong lastSeq,
            out HvrBrowserFrameInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int hvr_browser_get_url(IntPtr handle, byte[] dstUtf8, uint dstBytes);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int hvr_browser_get_title(IntPtr handle, byte[] dstUtf8, uint dstBytes);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_navigate(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string urlUtf8);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_go_back(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_go_forward(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_reload(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_set_muted(IntPtr handle, int muted);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_set_zoom(IntPtr handle, double zoomFactor);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_eval_js(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string scriptUtf8);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_send_mouse(
            IntPtr handle,
            int eventKind,
            float normX,
            float normY,
            int wheelDelta,
            int leftHeld);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_set_keyboard_focus(IntPtr handle, int focused);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_export_cookies(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputPathUtf8);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_set_capture_paused(IntPtr handle, int paused);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_browser_get_session_id(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_browser_set_unity_target_texture(IntPtr handle, IntPtr d3d11TexPtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr hvr_browser_get_render_event_func();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_browser_is_zero_copy_active(IntPtr handle);

        public static string GetUrl(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return string.Empty;
            var buf = new byte[2048];
            int len = hvr_browser_get_url(handle, buf, (uint)buf.Length);
            return len > 0 ? Encoding.UTF8.GetString(buf, 0, len) : string.Empty;
        }

        public static string GetTitle(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return string.Empty;
            var buf = new byte[1024];
            int len = hvr_browser_get_title(handle, buf, (uint)buf.Length);
            return len > 0 ? Encoding.UTF8.GetString(buf, 0, len) : string.Empty;
        }
    }
}
