using System;
using System.Runtime.InteropServices;

namespace HvrGlass.Input
{
    [Flags]
    public enum HvrRemoteActionFlags : uint
    {
        None        = 0,
        Voice       = 1u << 0, // 小米蓝牙遥控器语音键 / 搜索键 / F2
        Passthrough = 1u << 1, // Pause 透视切换键
        Back        = 1u << 2, // 遥控器返回键 (AC Back)
        HomeMenu    = 1u << 3, // 遥控器主页/菜单键
        PlayPause   = 1u << 4, // 媒体播放/暂停键
        Up          = 1u << 5, // 遥控器方向上
        Down        = 1u << 6, // 遥控器方向下
        Left        = 1u << 7, // 遥控器方向左
        Right       = 1u << 8, // 遥控器方向右
        Ok          = 1u << 9  // 遥控器确认键 (OK / Enter)
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HvrRawMouseDelta
    {
        public int dx;
        public int dy;
        public int wheel;
        public uint buttons_held;        // bit0=Left, bit1=Right, bit2=Middle, bit3=Side4(Voice), bit4=Side5(Passthrough)
        public uint buttons_down;
        public uint buttons_up;
        public uint remote_actions_down; // HvrRemoteActionFlags
        public uint reserved_pad;
        public ulong packet_count;
    }

    /// <summary>
    /// 全局 Win32 WM_INPUT Raw Mouse + 小米蓝牙语音遥控器 (Consumer Control / HOGP) P/Invoke 封装：
    /// 即使嵌入式 WebView2 获得键盘焦点（中文打字）或窗口不在前台，也能持续以硬件原始精度读取
    /// 鼠标位移、滚轮、侧键以及小米蓝牙遥控器按键。
    /// </summary>
    internal static class HvrRawMouseNative
    {
        private const string DllName = "hvr_raw_mouse";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr hvr_raw_mouse_create();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void hvr_raw_mouse_destroy(IntPtr handle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int hvr_raw_mouse_poll(IntPtr handle, out HvrRawMouseDelta outDelta);

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [StructLayout(LayoutKind.Sequential)]
        internal struct WinRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        internal static extern IntPtr GetActiveWindow();

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetWindowRect(IntPtr hWnd, out WinRect lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetCursorPos(int X, int Y);
#endif
    }
}
