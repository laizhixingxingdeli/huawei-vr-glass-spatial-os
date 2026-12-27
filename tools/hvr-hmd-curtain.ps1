<#
.SYNOPSIS
    Zero-flicker OLED-black HMD Transition Curtain for HUAWEI VR Glass (CV10, 3200x1600).
    Sits quietly underneath the OpenXR topmost compositor window on the CV10 display so that
    switching between vr-home.exe and vr-player.exe NEVER exposes the raw rotated Windows desktop!
#>
param(
    [int]$ParentPid = 0
)

$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public static class HvrCurtainNative {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll")]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint MONITORINFOF_PRIMARY = 0x00000001;

    public static void EnablePerMonitorDpi() {
        try {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) {
                SetProcessDPIAware();
            }
        } catch {
            try { SetProcessDPIAware(); } catch { }
        }
    }

    public static Rectangle FindCv10PhysicalBounds() {
        Rectangle best = Rectangle.Empty;
        int bestScore = -1;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) => {
            MONITORINFO mi = new MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (!GetMonitorInfo(hMon, ref mi)) return true;
            if ((mi.dwFlags & MONITORINFOF_PRIMARY) != 0) return true;

            int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
            int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            int score = -1;
            if (w == 3200 && h == 1600) score = 100;
            else if (w >= 3000 && h >= 1400) score = 50;

            if (score > bestScore) {
                bestScore = score;
                best = new Rectangle(mi.rcMonitor.Left, mi.rcMonitor.Top, w, h);
            }
            return true;
        }, IntPtr.Zero);
        return best;
    }
}

public sealed class HvrHmdCurtainForm : Form {
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private readonly Rectangle _targetBounds;

    public HvrHmdCurtainForm(Rectangle bounds) {
        _targetBounds = bounds;
        this.FormBorderStyle = FormBorderStyle.None;
        this.StartPosition = FormStartPosition.Manual;
        this.AutoScaleMode = AutoScaleMode.None;
        this.MinimumSize = new Size(0, 0);
        this.MaximumSize = new Size(0, 0);
        this.BackColor = Color.FromArgb(6, 8, 14);
        this.ShowInTaskbar = false;
        this.TopMost = false;
        this.DoubleBuffered = true;
        this.Bounds = bounds;
    }

    protected override bool ShowWithoutActivation {
        get { return true; }
    }

    protected override CreateParams CreateParams {
        get {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            cp.X = _targetBounds.X;
            cp.Y = _targetBounds.Y;
            cp.Width = _targetBounds.Width;
            cp.Height = _targetBounds.Height;
            return cp;
        }
    }

    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        // Pin strictly to exact physical CV10 monitor rect (supports negative Y and >primary width!)
        HvrCurtainNative.SetWindowPos(
            this.Handle,
            HvrCurtainNative.HWND_NOTOPMOST,
            _targetBounds.X,
            _targetBounds.Y,
            _targetBounds.Width,
            _targetBounds.Height,
            HvrCurtainNative.SWP_NOACTIVATE | HvrCurtainNative.SWP_SHOWWINDOW);
    }

    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        // Subtle dark slate transition text rotated to match CV10 split-eye orientation (Left=270 CCW / Right=90 CW)
        int halfW = this.Width / 2;
        int h = this.Height;
        using (Font f = new Font("Microsoft YaHei UI", 22f, FontStyle.Regular))
        using (SolidBrush br = new SolidBrush(Color.FromArgb(118, 156, 194)))
        using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
            string msg = "正在切换空间视图...";

            // Left eye panel (x: 0..halfW, mounted +90 CW -> pre-rotate -90 / 270 deg)
            GraphicsState stL = g.Save();
            g.TranslateTransform(halfW * 0.5f, h * 0.5f);
            g.RotateTransform(-90f);
            g.DrawString(msg, f, br, 0f, 0f, sf);
            g.Restore(stL);

            // Right eye panel (x: halfW..Width, mounted -90 CCW -> pre-rotate +90 deg)
            GraphicsState stR = g.Save();
            g.TranslateTransform(halfW * 1.5f, h * 0.5f);
            g.RotateTransform(90f);
            g.DrawString(msg, f, br, 0f, 0f, sf);
            g.Restore(stR);
        }
    }
}
"@ -ReferencedAssemblies System.Windows.Forms, System.Drawing

[HvrCurtainNative]::EnablePerMonitorDpi()
$targetBounds = [HvrCurtainNative]::FindCv10PhysicalBounds()
if ($targetBounds.Width -lt 3000 -or $targetBounds.Height -lt 1400) {
    # No CV10 extended display attached (desktop preview mode) — exit silently without touching primary monitor
    exit 0
}

$form = New-Object HvrHmdCurtainForm($targetBounds)

if ($ParentPid -gt 0) {
    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 500
    $timer.Add_Tick({
        try {
            $p = [System.Diagnostics.Process]::GetProcessById($ParentPid)
            if ($p.HasExited) {
                $timer.Stop()
                $form.Close()
            }
        } catch {
            $timer.Stop()
            $form.Close()
        }
    })
    $timer.Start()
}

[System.Windows.Forms.Application]::Run($form)
