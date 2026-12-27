using System;
using System.Runtime.InteropServices;

namespace HvrApps.VrHome.Desktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct HvrMonitorDesc
    {
        public int index;
        public int left;
        public int top;
        public int width;
        public int height;
        public int is_primary;
        public int is_hmd_display;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string device_name;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HvrDesktopFrameInfo
    {
        public uint width;
        public uint height;
        public uint stride_bytes;
        public ulong frame_sequence;
        public int cursor_x;
        public int cursor_y;
        public int cursor_visible;
        public int monitor_left;
        public int monitor_top;
    }

    /// <summary>
    /// 自研 90Hz DXGI Desktop Duplication 原生插件 P/Invoke 封装（hvr_desktop_capture.dll）。
    /// </summary>
    public static class HvrDesktopCaptureNative
    {
        private const string DllName = "hvr_desktop_capture";

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_cap_enumerate_monitors([Out] HvrMonitorDesc[] outMonitors, int maxCount);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr hvr_cap_create(int monitorIndex);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_cap_destroy(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_cap_select_monitor(IntPtr handle, int monitorIndex);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_cap_get_info(IntPtr handle, out HvrDesktopFrameInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_cap_copy_latest_bgra(
            IntPtr handle,
            IntPtr dstBgra,
            uint dstCapacityBytes,
            ulong lastSeenSequence,
            out HvrDesktopFrameInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_cap_inject_mouse_move(IntPtr handle, float normU, float normV);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_cap_inject_mouse_button(int button, int isDown);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_cap_inject_mouse_wheel(int delta);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int hvr_cap_open_url([MarshalAs(UnmanagedType.LPUTF8Str)] string utf8Url);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_cap_get_session_id(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void hvr_cap_set_unity_target_texture(IntPtr handle, IntPtr d3d11TexPtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr hvr_cap_get_render_event_func();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hvr_cap_is_zero_copy_active(IntPtr handle);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
#else
        public static int hvr_cap_enumerate_monitors(HvrMonitorDesc[] outMonitors, int maxCount) => 0;
        public static IntPtr hvr_cap_create(int monitorIndex) => IntPtr.Zero;
        public static void hvr_cap_destroy(IntPtr handle) { }
        public static int hvr_cap_select_monitor(IntPtr handle, int monitorIndex) => 0;
        public static int hvr_cap_get_info(IntPtr handle, out HvrDesktopFrameInfo outInfo) { outInfo = default; return 0; }
        public static int hvr_cap_copy_latest_bgra(IntPtr handle, IntPtr dstBgra, uint dstCapacityBytes, ulong lastSeenSequence, out HvrDesktopFrameInfo outInfo) { outInfo = default; return -1; }
        public static void hvr_cap_inject_mouse_move(IntPtr handle, float normU, float normV) { }
        public static void hvr_cap_inject_mouse_button(int button, int isDown) { }
        public static void hvr_cap_inject_mouse_wheel(int delta) { }
        public static int hvr_cap_open_url(string utf8Url) => 0;
        public static int hvr_cap_get_session_id(IntPtr handle) => 0;
        public static void hvr_cap_set_unity_target_texture(IntPtr handle, IntPtr d3d11TexPtr) { }
        public static IntPtr hvr_cap_get_render_event_func() => IntPtr.Zero;
        public static int hvr_cap_is_zero_copy_active(IntPtr handle) => 0;
        public static short GetAsyncKeyState(int vKey) => 0;
#endif
    }
}
