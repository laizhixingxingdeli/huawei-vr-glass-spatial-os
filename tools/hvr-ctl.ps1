<#
.SYNOPSIS
    AI & Developer Verification Driver for HVR Spatial OS (vr-home / vr-player / OpenXR runtime).

.DESCRIPTION
    Drives a running HVR Spatial OS build through real user input paths (keyboard shortcuts,
    short/long middle-mouse presses), captures desktop mirror / compositor preview screenshots,
    and inspects observable state (hvr_app_state.json, hvr_runtime_telemetry.json, logs).

.EXAMPLE
    .\tools\hvr-ctl.ps1 doctor -Strict
    .\tools\hvr-ctl.ps1 launch home -CompositorMode preview
    .\tools\hvr-ctl.ps1 wait-state app=vr-home active_surface=Home
    .\tools\hvr-ctl.ps1 press 2
    .\tools\hvr-ctl.ps1 wait-state active_surface=Browser
    .\tools\hvr-ctl.ps1 screenshot builds\proof-browser.png
    .\tools\hvr-ctl.ps1 stop
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet("doctor", "launch", "stop", "press", "click", "hold", "screenshot", "state", "wait-state", "telemetry", "logs", "help")]
    [string]$Action = "help",

    [Parameter(Position = 1)]
    [string]$Target = "",

    [Parameter(Position = 2)]
    [string]$Extra = "",

    [string]$VideoPath = "",

    [ValidateSet("auto", "dxgi", "preview", "headless")]
    [string]$CompositorMode = "auto",

    [ValidateSet("auto", "unity", "preview")]
    [string]$Window = "auto",

    [int]$TimeoutSeconds = 15,
    [int]$Tail = 40,
    [switch]$Strict,

    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$RemainingArgs
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$RuntimeJson   = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.json"
$TelemetryFile = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_runtime_telemetry.json"
$AppStateFile  = Join-Path $WorkspaceRoot "builds\hvr_app_state.json"
$RuntimeLog    = Join-Path $WorkspaceRoot "builds\hvr_openxr_runtime.log"
$HomeExe       = Join-Path $WorkspaceRoot "builds\vr-home\vr-home.exe"
$PlayerExe     = Join-Path $WorkspaceRoot "builds\vr-player\vr-player.exe"

# Compile Win32 helper for deterministic window enumeration, SendInput & PrintWindow capture
if (-not ("HvrCtlWin32" -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing, System.Windows.Forms -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class HvrCtlWin32
{
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] public static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();

    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;

    static HvrCtlWin32()
    {
        try { SetProcessDPIAware(); } catch { }
    }

    public static List<Tuple<IntPtr, string, string>> GetProcessWindows(int pid)
    {
        var list = new List<Tuple<IntPtr, string, string>>();
        EnumWindows((hWnd, lParam) =>
        {
            uint wpid;
            GetWindowThreadProcessId(hWnd, out wpid);
            if (wpid == (uint)pid && IsWindowVisible(hWnd))
            {
                var cls = new StringBuilder(256);
                GetClassNameW(hWnd, cls, cls.Capacity);
                var txt = new StringBuilder(256);
                GetWindowTextW(hWnd, txt, txt.Capacity);
                RECT rc;
                if (GetWindowRect(hWnd, out rc) && (rc.Right - rc.Left) >= 100 && (rc.Bottom - rc.Top) >= 100)
                {
                    list.Add(Tuple.Create(hWnd, cls.ToString(), txt.ToString()));
                }
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static void FocusWindow(IntPtr hWnd)
    {
        if (IsIconic(hWnd)) ShowWindow(hWnd, 9); // SW_RESTORE
        BringWindowToTop(hWnd);
        SetForegroundWindow(hWnd);
        Thread.Sleep(60);
    }

    private static bool IsExtendedVk(ushort vk)
    {
        return vk == 0x21 || vk == 0x22 || vk == 0x23 || vk == 0x24 ||
               vk == 0x25 || vk == 0x26 || vk == 0x27 || vk == 0x28 ||
               vk == 0x2D || vk == 0x2E;
    }

    public static void SendKeyChord(ushort[] modifiers, ushort mainVk, int holdMs)
    {
        var downList = new List<INPUT>();
        foreach (ushort m in modifiers)
        {
            downList.Add(MakeKeyInput(m, false));
        }
        downList.Add(MakeKeyInput(mainVk, false));
        SendInput((uint)downList.Count, downList.ToArray(), Marshal.SizeOf(typeof(INPUT)));

        Thread.Sleep(Math.Max(35, holdMs));

        var upList = new List<INPUT>();
        upList.Add(MakeKeyInput(mainVk, true));
        for (int i = modifiers.Length - 1; i >= 0; i--)
        {
            upList.Add(MakeKeyInput(modifiers[i], true));
        }
        SendInput((uint)upList.Count, upList.ToArray(), Marshal.SizeOf(typeof(INPUT)));
    }

    private static INPUT MakeKeyInput(ushort vk, bool keyUp)
    {
        uint flags = keyUp ? KEYEVENTF_KEYUP : 0u;
        if (IsExtendedVk(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)MapVirtualKeyW(vk, 0);
        var inp = new INPUT { type = INPUT_KEYBOARD };
        inp.U.ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags };
        return inp;
    }

    public static void SendMouseButtonAtWindowCenter(IntPtr hWnd, uint downFlag, uint upFlag, int holdMs)
    {
        POINT saved;
        GetCursorPos(out saved);

        RECT client;
        GetClientRect(hWnd, out client);
        POINT center = new POINT { X = Math.Max(16, (client.Right - client.Left) / 2), Y = Math.Max(16, (client.Bottom - client.Top) / 2) };
        ClientToScreen(hWnd, ref center);
        SetCursorPos(center.X, center.Y);
        Thread.Sleep(25);

        var down = new INPUT[1];
        down[0].type = INPUT_MOUSE;
        down[0].U.mi.dwFlags = downFlag;
        SendInput(1, down, Marshal.SizeOf(typeof(INPUT)));

        Thread.Sleep(Math.Max(35, holdMs));

        var up = new INPUT[1];
        up[0].type = INPUT_MOUSE;
        up[0].U.mi.dwFlags = upFlag;
        SendInput(1, up, Marshal.SizeOf(typeof(INPUT)));

        Thread.Sleep(20);
        SetCursorPos(saved.X, saved.Y);
    }

    public static string CaptureWindowPng(IntPtr hWnd, string outputPath)
    {
        RECT rc;
        if (!GetWindowRect(hWnd, out rc)) throw new InvalidOperationException("GetWindowRect failed");
        int w = Math.Max(1, rc.Right - rc.Left);
        int h = Math.Max(1, rc.Bottom - rc.Top);

        string method = "PrintWindow";
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                bool ok = PrintWindow(hWnd, hdc, 2); // PW_RENDERFULLCONTENT = 2
                g.ReleaseHdc(hdc);

                if (!ok || IsMostlyBlank(bmp))
                {
                    FocusWindow(hWnd);
                    Thread.Sleep(80);
                    GetWindowRect(hWnd, out rc);
                    g.CopyFromScreen(rc.Left, rc.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                    method = "CopyFromScreen";
                }
            }
            bmp.Save(outputPath, ImageFormat.Png);
        }
        return method;
    }

    private static bool IsMostlyBlank(Bitmap bmp)
    {
        int nonBlack = 0;
        int stepX = Math.Max(1, bmp.Width / 16);
        int stepY = Math.Max(1, bmp.Height / 16);
        for (int y = stepY; y < bmp.Height - stepY; y += stepY)
        {
            for (int x = stepX; x < bmp.Width - stepX; x += stepX)
            {
                Color c = bmp.GetPixel(x, y);
                if (c.R > 4 || c.G > 4 || c.B > 4) nonBlack++;
            }
        }
        return nonBlack == 0;
    }
}
"@
}

function Get-ActiveHvrProcess {
    $procs = Get-Process -Name "vr-player", "vr-home" -ErrorAction SilentlyContinue | Sort-Object StartTime -Descending
    return ($procs | Select-Object -First 1)
}

function Resolve-TargetWindow {
    param(
        [System.Diagnostics.Process]$Proc,
        [string]$Kind = "unity" # unity | preview | auto
    )
    $wins = [HvrCtlWin32]::GetProcessWindows($Proc.Id)
    if (-not $wins -or $wins.Count -eq 0) {
        if ($Proc.MainWindowHandle -ne [IntPtr]::Zero) { return $Proc.MainWindowHandle }
        throw "No visible window found for $($Proc.ProcessName) (PID=$($Proc.Id))."
    }

    $unityWin = $wins | Where-Object { $_.Item2 -eq "UnityWndClass" } | Select-Object -First 1
    $prevWin  = $wins | Where-Object { $_.Item3 -match "Direct Compositor" -or $_.Item2 -ne "UnityWndClass" } | Select-Object -First 1

    switch ($Kind) {
        "unity"   { if ($unityWin) { return $unityWin.Item1 }; return $wins[0].Item1 }
        "preview" { if ($prevWin)  { return $prevWin.Item1 };  if ($unityWin) { return $unityWin.Item1 }; return $wins[0].Item1 }
        default   { if ($prevWin)  { return $prevWin.Item1 };  if ($unityWin) { return $unityWin.Item1 }; return $wins[0].Item1 }
    }
}

function Resolve-VirtualKey {
    param([string]$Token)
    $k = $Token.Trim().ToUpperInvariant()
    if ($k.Length -eq 1) {
        $ch = [int][char]$k[0]
        if (($ch -ge 0x30 -and $ch -le 0x39) -or ($ch -ge 0x41 -and $ch -le 0x5A)) {
            return [uint16]$ch
        }
    }
    $map = @{
        "SPACE" = 0x20; "ENTER" = 0x0D; "RETURN" = 0x0D; "ESC" = 0x1B; "ESCAPE" = 0x1B;
        "TAB" = 0x09; "BACKSPACE" = 0x08; "BACK" = 0x08; "HOME" = 0x24; "END" = 0x23;
        "PGUP" = 0x21; "PAGEUP" = 0x21; "PGDN" = 0x22; "PAGEDOWN" = 0x22;
        "LEFT" = 0x25; "LEFTARROW" = 0x25; "UP" = 0x26; "UPARROW" = 0x26;
        "RIGHT" = 0x27; "RIGHTARROW" = 0x27; "DOWN" = 0x28; "DOWNARROW" = 0x28;
        "PAUSE" = 0x13; "[" = 0xDB; "LEFTBRACKET" = 0xDB; "]" = 0xDD; "RIGHTBRACKET" = 0xDD;
        "=" = 0xBB; "PLUS" = 0xBB; "EQUALS" = 0xBB; "-" = 0xBD; "MINUS" = 0xBD;
        "CTRL" = 0x11; "CONTROL" = 0x11; "SHIFT" = 0x10; "ALT" = 0x12;
        "F1" = 0x70; "F2" = 0x71; "F3" = 0x72; "F4" = 0x73; "F5" = 0x74; "F6" = 0x75;
        "F7" = 0x76; "F8" = 0x77; "F9" = 0x78; "F10" = 0x79; "F11" = 0x7A; "F12" = 0x7B
    }
    if ($map.ContainsKey($k)) { return [uint16]$map[$k] }
    throw "Unsupported key name '$Token'. Examples: 2, U, R, Space, Esc, Home, F12, PgUp, [, Ctrl+Shift+M"
}

function Read-JsonSafe {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return $null }
    for ($i = 0; $i -lt 5; $i++) {
        try {
            $raw = Get-Content -Path $Path -Raw -Encoding UTF8 -ErrorAction Stop
            if (-not [string]::IsNullOrWhiteSpace($raw)) {
                return ($raw | ConvertFrom-Json)
            }
        } catch {
            Start-Sleep -Milliseconds 40
        }
    }
    return $null
}

function Ensure-VoiceDaemon {
    $asrPyW = Join-Path $PSScriptRoot ".asr-venv\Scripts\pythonw.exe"
    $asrPy  = if (Test-Path $asrPyW) { $asrPyW } else { Join-Path $PSScriptRoot ".asr-venv\Scripts\python.exe" }
    $daemon = Join-Path $PSScriptRoot "hvr-voice-daemon.py"
    if ((Test-Path $asrPy) -and (Test-Path $daemon)) {
        $alive = $false
        try {
            $r = Invoke-RestMethod -Uri "http://127.0.0.1:17890/health" -TimeoutSec 1 -ErrorAction Stop
            if ($r.ok) { $alive = $true }
        } catch {}
        if (-not $alive) {
            Start-Process -FilePath $asrPy -ArgumentList @("`"$daemon`"", "--port", "17890", "--ws-port", "17891") -WindowStyle Hidden | Out-Null
        }
    }
}

switch ($Action) {
    "doctor" {
        & (Join-Path $PSScriptRoot "doctor.ps1") -Strict:$Strict
        exit $LASTEXITCODE
    }

    "launch" {
        $appKey = $Target.ToLowerInvariant()
        if ($appKey -ne "home" -and $appKey -ne "player") {
            throw "Usage: .\tools\hvr-ctl.ps1 launch <home|player> [-VideoPath <file>] [-CompositorMode auto|preview]"
        }
        if ([string]::IsNullOrWhiteSpace($VideoPath) -and (-not [string]::IsNullOrWhiteSpace($Extra))) {
            $VideoPath = $Extra
        }

        $exe = if ($appKey -eq "home") { $HomeExe } else { $PlayerExe }
        $expectedApp = if ($appKey -eq "home") { "vr-home" } else { "vr-player" }
        if (-not (Test-Path $exe)) {
            throw "Executable not found: $exe. Build it first!"
        }
        if (-not (Test-Path $RuntimeJson)) {
            throw "OpenXR runtime manifest missing: $RuntimeJson. Run .\tools\build-hvr-runtime.ps1 first!"
        }

        # Clean up any previous HVR app instance & stale state file
        Get-Process -Name "vr-home", "vr-player" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 250
        if (Test-Path $AppStateFile) { Remove-Item $AppStateFile -Force -ErrorAction SilentlyContinue }

        Ensure-VoiceDaemon

        $env:XR_RUNTIME_JSON     = $RuntimeJson
        $env:HVR_COMPOSITOR_MODE = $CompositorMode
        $env:HVR_WORKSPACE_ROOT  = $WorkspaceRoot
        $env:HVR_TELEMETRY_FILE  = $TelemetryFile
        $env:HVR_APP_STATE_FILE  = $AppStateFile
        $env:HVR_LOG_FILE        = $RuntimeLog

        $argList = @("-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720")
        if ($appKey -eq "player" -and (-not [string]::IsNullOrWhiteSpace($VideoPath))) {
            $resolvedVid = if (Test-Path $VideoPath) { (Resolve-Path $VideoPath).Path } else { $VideoPath }
            $argList += "`"$resolvedVid`""
        }

        $proc = Start-Process -FilePath $exe -ArgumentList $argList -WorkingDirectory (Split-Path -Parent $exe) -PassThru
        Write-Host ("[hvr-ctl] Launched {0} (PID={1}, CompositorMode={2}). Waiting for live state..." -f $expectedApp, $proc.Id, $CompositorMode) -ForegroundColor Cyan

        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        $ready = $false
        while ((Get-Date) -lt $deadline) {
            if ($proc.HasExited) {
                throw "$expectedApp exited prematurely with code $($proc.ExitCode)."
            }
            $st = Read-JsonSafe -Path $AppStateFile
            if ($null -ne $st -and $st.pid -eq $proc.Id -and $st.frame_count -ge 5) {
                $ready = $true
                Write-Host ("[hvr-ctl] Ready: app={0} pid={1} surface={2} tracking={3} fps={4}" -f `
                    $st.app, $st.pid, $st.active_surface, $st.tracking_mode, $st.app_fps) -ForegroundColor Green
                break
            }
            Start-Sleep -Milliseconds 200
        }
        if (-not $ready) {
            throw "Timed out after ${TimeoutSeconds}s waiting for $expectedApp to report live state at $AppStateFile."
        }
    }

    "stop" {
        $stopped = @()
        foreach ($name in @("vr-player", "vr-home")) {
            $ps = Get-Process -Name $name -ErrorAction SilentlyContinue
            foreach ($p in $ps) {
                $stopped += "$($p.ProcessName)(PID=$($p.Id))"
                Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            }
        }
        Get-CimInstance Win32_Process -Filter "Name='powershell.exe' AND CommandLine LIKE '%hvr-hmd-curtain.ps1%'" -ErrorAction SilentlyContinue |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

        if ($stopped.Count -gt 0) {
            Write-Host ("[hvr-ctl] Stopped: {0}" -f ($stopped -join ", ")) -ForegroundColor Green
        } else {
            Write-Host "[hvr-ctl] No running vr-home / vr-player processes." -ForegroundColor Gray
        }
    }

    "press" {
        if ([string]::IsNullOrWhiteSpace($Target)) {
            throw "Usage: .\tools\hvr-ctl.ps1 press <key_or_chord>  (e.g. press 2, press U, press Home, press Ctrl+Shift+M)"
        }
        $proc = Get-ActiveHvrProcess
        if (-not $proc) { throw "No running vr-home or vr-player process found." }
        $hwnd = Resolve-TargetWindow -Proc $proc -Kind "unity"

        $parts = $Target -split '\+'
        $mods = New-Object System.Collections.Generic.List[uint16]
        for ($i = 0; $i -lt $parts.Length - 1; $i++) {
            $mods.Add((Resolve-VirtualKey $parts[$i]))
        }
        $mainVk = Resolve-VirtualKey $parts[$parts.Length - 1]

        [HvrCtlWin32]::FocusWindow($hwnd)
        [HvrCtlWin32]::SendKeyChord($mods.ToArray(), $mainVk, 55)
        Write-Host ("[hvr-ctl] Sent key '{0}' to {1} (PID={2})" -f $Target, $proc.ProcessName, $proc.Id) -ForegroundColor Green
    }

    "click" {
        $btn = if ([string]::IsNullOrWhiteSpace($Target)) { "middle" } else { $Target.ToLowerInvariant() }
        $proc = Get-ActiveHvrProcess
        if (-not $proc) { throw "No running vr-home or vr-player process found." }
        $hwnd = Resolve-TargetWindow -Proc $proc -Kind "unity"
        [HvrCtlWin32]::FocusWindow($hwnd)

        switch ($btn) {
            "middle" { [HvrCtlWin32]::SendMouseButtonAtWindowCenter($hwnd, [HvrCtlWin32]::MOUSEEVENTF_MIDDLEDOWN, [HvrCtlWin32]::MOUSEEVENTF_MIDDLEUP, 70) }
            "left"   { [HvrCtlWin32]::SendMouseButtonAtWindowCenter($hwnd, [HvrCtlWin32]::MOUSEEVENTF_LEFTDOWN,   [HvrCtlWin32]::MOUSEEVENTF_LEFTUP,   60) }
            "right"  { [HvrCtlWin32]::SendMouseButtonAtWindowCenter($hwnd, [HvrCtlWin32]::MOUSEEVENTF_RIGHTDOWN,  [HvrCtlWin32]::MOUSEEVENTF_RIGHTUP,  60) }
            default  { throw "Unsupported button '$btn'. Use: middle, left, right" }
        }
        Write-Host ("[hvr-ctl] Clicked '{0}' button on {1} (PID={2})" -f $btn, $proc.ProcessName, $proc.Id) -ForegroundColor Green
    }

    "hold" {
        $btn = if ([string]::IsNullOrWhiteSpace($Target)) { "middle" } else { $Target.ToLowerInvariant() }
        if ($btn -ne "middle") { throw "Usage: .\tools\hvr-ctl.ps1 hold middle [seconds] (default 0.65)" }
        $sec = if ([string]::IsNullOrWhiteSpace($Extra)) { 0.65 } else { [double]$Extra }
        $holdMs = [Math]::Max(480, [int]($sec * 1000))

        $proc = Get-ActiveHvrProcess
        if (-not $proc) { throw "No running vr-home or vr-player process found." }
        $hwnd = Resolve-TargetWindow -Proc $proc -Kind "unity"
        [HvrCtlWin32]::FocusWindow($hwnd)
        [HvrCtlWin32]::SendMouseButtonAtWindowCenter($hwnd, [HvrCtlWin32]::MOUSEEVENTF_MIDDLEDOWN, [HvrCtlWin32]::MOUSEEVENTF_MIDDLEUP, $holdMs)
        Write-Host ("[hvr-ctl] Held middle button for {0}ms on {1} (PID={2})" -f $holdMs, $proc.ProcessName, $proc.Id) -ForegroundColor Green
    }

    "screenshot" {
        if ([string]::IsNullOrWhiteSpace($Target)) {
            throw "Usage: .\tools\hvr-ctl.ps1 screenshot <output.png> [-Window auto|unity|preview]"
        }
        $proc = Get-ActiveHvrProcess
        if (-not $proc) { throw "No running vr-home or vr-player process found." }
        $outPath = if ([System.IO.Path]::IsPathRooted($Target)) { $Target } else { Join-Path (Get-Location) $Target }
        $outDir = Split-Path -Parent $outPath
        if ($outDir -and (-not (Test-Path $outDir))) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

        $hwnd = Resolve-TargetWindow -Proc $proc -Kind $Window
        $method = [HvrCtlWin32]::CaptureWindowPng($hwnd, $outPath)
        $len = (Get-Item $outPath).Length
        Write-Host ("[hvr-ctl] Saved screenshot ({0}, {1:N0} bytes): {2}" -f $method, $len, $outPath) -ForegroundColor Green
    }

    "state" {
        $st = Read-JsonSafe -Path $AppStateFile
        if ($null -eq $st) {
            throw "App state file not found or empty: $AppStateFile"
        }
        $st | ConvertTo-Json -Depth 5
    }

    "wait-state" {
        $conds = New-Object System.Collections.Generic.List[string]
        if (-not [string]::IsNullOrWhiteSpace($Target)) { $conds.Add($Target) }
        if (-not [string]::IsNullOrWhiteSpace($Extra))  { $conds.Add($Extra) }
        if ($RemainingArgs) { foreach ($a in $RemainingArgs) { if (-not [string]::IsNullOrWhiteSpace($a)) { $conds.Add($a) } } }
        if ($conds.Count -eq 0) {
            throw "Usage: .\tools\hvr-ctl.ps1 wait-state <field>=<expected> [<field2>=<expected2> ...] [-TimeoutSeconds 15]"
        }

        $parsed = @()
        foreach ($c in $conds) {
            $idx = $c.IndexOf('=')
            if ($idx -le 0) { throw "Invalid condition '$c'; expected <field>=<value>" }
            $parsed += @{ Key = $c.Substring(0, $idx).Trim(); Val = $c.Substring($idx + 1).Trim() }
        }

        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        $lastState = $null
        while ((Get-Date) -lt $deadline) {
            $proc = Get-ActiveHvrProcess
            $st = Read-JsonSafe -Path $AppStateFile
            if ($null -ne $st -and ($null -eq $proc -or $st.pid -eq $proc.Id)) {
                $lastState = $st
                $allMatch = $true
                foreach ($p in $parsed) {
                    $prop = $st.PSObject.Properties[$p.Key]
                    if ($null -eq $prop) {
                        throw "Unknown state field '$($p.Key)'. Available: $(($st.PSObject.Properties.Name) -join ', ')"
                    }
                    $actualStr = [string]$prop.Value
                    if ($prop.Value -is [bool]) {
                        $actualStr = $prop.Value.ToString().ToLowerInvariant()
                    }
                    if ($actualStr.ToLowerInvariant() -ne $p.Val.ToLowerInvariant()) {
                        $allMatch = $false
                        break
                    }
                }
                if ($allMatch) {
                    Write-Host ("[hvr-ctl] Matched: {0}" -f ($conds -join ", ")) -ForegroundColor Green
                    exit 0
                }
            }
            Start-Sleep -Milliseconds 150
        }

        $dump = if ($lastState) { $lastState | ConvertTo-Json -Compress } else { "<no state>" }
        throw "Timed out after ${TimeoutSeconds}s waiting for: $($conds -join ', '). Last state: $dump"
    }

    "telemetry" {
        $tel = Read-JsonSafe -Path $TelemetryFile
        if ($null -eq $tel) {
            throw "Runtime telemetry file not found: $TelemetryFile"
        }
        $tel | ConvertTo-Json -Depth 5
    }

    "logs" {
        Write-Host "=== OpenXR Runtime Log ($RuntimeLog) ===" -ForegroundColor Cyan
        if (Test-Path $RuntimeLog) {
            Get-Content -Path $RuntimeLog -Tail $Tail
        } else {
            Write-Host "  (not present)" -ForegroundColor Gray
        }

        $unityLogs = @(
            @{ Name = "vr-home Player.log";   Path = "$env:USERPROFILE\AppData\LocalLow\HvrGlassWorkspace\VR空间桌面\Player.log" },
            @{ Name = "vr-player Player.log"; Path = "$env:USERPROFILE\AppData\LocalLow\HvrGlassWorkspace\VR视频播放器\Player.log" }
        ) | Where-Object { Test-Path $_.Path } | Sort-Object { (Get-Item $_.Path).LastWriteTime } -Descending

        if ($unityLogs) {
            $latest = $unityLogs | Select-Object -First 1
            Write-Host ""
            Write-Host ("=== Latest Unity Log: {0} ({1}) ===" -f $latest.Name, (Get-Item $latest.Path).LastWriteTime) -ForegroundColor Cyan
            Get-Content -Path $latest.Path -Tail $Tail
        }
    }

    default {
        Write-Host "HVR Spatial OS Verification Driver (tools/hvr-ctl.ps1)" -ForegroundColor Cyan
        Write-Host "Commands:"
        Write-Host "  doctor [-Strict]                                   Check build freshness, HMD hardware & processes"
        Write-Host "  launch <home|player> [-VideoPath f] [-CompositorMode auto|preview]"
        Write-Host "  stop                                               Terminate running vr-home / vr-player"
        Write-Host "  press <KeyOrChord>                                 Send keystroke (e.g. 2, U, Home, Esc, F12, Ctrl+Shift+M)"
        Write-Host "  click [middle|left|right]                          Short click (click middle toggles HUD)"
        Write-Host "  hold middle [seconds]                              Long-press middle (>=0.42s triggers Recenter)"
        Write-Host "  screenshot <out.png> [-Window auto|unity|preview]  Capture live window image proof"
        Write-Host "  state                                              Dump builds/hvr_app_state.json"
        Write-Host "  wait-state <k>=<v> [<k2>=<v2> ...]                 Wait for observable state transition"
        Write-Host "  telemetry                                          Dump hvr_runtime_telemetry.json"
        Write-Host "  logs [-Tail 40]                                    Tail runtime & latest Unity Player.log"
    }
}
