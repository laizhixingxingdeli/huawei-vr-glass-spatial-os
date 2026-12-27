<#
.SYNOPSIS
    One-click launcher for VR Video Player:
      1. Ensures HwPCVRAssistant.exe is running (minimized; never modifies any files under C:\tools\HwPCVR Assistant\).
      2. Ensures SteamVR (vrstartup.exe / vrserver.exe) is running and ready before launching OpenXR.
      3. Launches builds/vr-player/vr-player.exe in 1280x720 desktop mirror window (native 3200x1600@90Hz in headset).

.EXAMPLE
    .\tools\launch-vr-player.ps1
    .\tools\launch-vr-player.ps1 -VideoPath "C:\Videos\demo_vr180.mp4"
    .\tools\launch-vr-player.ps1 -DesktopOnly
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false, Position = 0)]
    [string]$VideoPath = "",

    [Parameter(Mandatory = $false)]
    [switch]$DesktopOnly
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$PlayerExe     = Join-Path $WorkspaceRoot "builds\vr-player\vr-player.exe"
$HwAssistant   = "C:\tools\HwPCVR Assistant\HwPCVRAssistant.exe"
$SteamVrStartup = @(
    "C:\Program Files (x86)\Steam\steamapps\common\SteamVR\bin\win64\vrstartup.exe",
    "D:\SteamLibrary\steamapps\common\SteamVR\bin\win64\vrstartup.exe",
    "D:\Steam\steamapps\common\SteamVR\bin\win64\vrstartup.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not (Test-Path $PlayerExe)) {
    Write-Host ""
    Write-Host "[VR视频播放器] 尚未生成可执行程序：$PlayerExe" -ForegroundColor Yellow
    Write-Host "请先运行 .\tools\build-vr-player.ps1 完成编译打包。" -ForegroundColor Cyan
    Write-Host ""
    exit 1
}

if (-not $DesktopOnly) {
    # 1. 确保华为 PCVR 助手运行（只启动，绝不改动其目录内任何文件）
    if (Test-Path $HwAssistant) {
        $hwRunning = Get-Process -Name "HwPCVRAssistant" -ErrorAction SilentlyContinue
        if (-not $hwRunning) {
            Write-Host "[VR视频播放器] 1/3 正在后台启动华为 PCVR 助手..." -ForegroundColor Cyan
            Start-Process -FilePath $HwAssistant -WindowStyle Minimized
            Start-Sleep -Seconds 3
        }
    }

    # 2. 确保 SteamVR (vrserver / vrcompositor) 已启动并完成头显初始化，避免 OpenXR 报 XR_ERROR_RUNTIME_FAILURE
    $vrServerRunning = Get-Process -Name "vrserver" -ErrorAction SilentlyContinue
    if (-not $vrServerRunning) {
        if ($SteamVrStartup) {
            Write-Host "[VR视频播放器] 2/3 正在启动 SteamVR 并等待头显就绪..." -ForegroundColor Cyan
            Start-Process -FilePath $SteamVrStartup
        } else {
            Write-Host "[VR视频播放器] 2/3 正在通过 Steam 启动 SteamVR..." -ForegroundColor Cyan
            Start-Process "steam://rungameid/250820"
        }

        $deadline = (Get-Date).AddSeconds(18)
        while ((Get-Date) -lt $deadline) {
            $srv = Get-Process -Name "vrserver" -ErrorAction SilentlyContinue
            $cmp = Get-Process -Name "vrcompositor" -ErrorAction SilentlyContinue
            if ($srv -and $cmp) {
                # 留 2 秒让 huaweiVR 驱动完成 OpenXR 合成器握手
                Start-Sleep -Seconds 2
                break
            }
            Start-Sleep -Milliseconds 500
        }
    }
}

Write-Host "[VR视频播放器] 3/3 正在启动播放器：$PlayerExe" -ForegroundColor Green
$playerArgs = @("-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720")
if (-not [string]::IsNullOrWhiteSpace($VideoPath) -and (Test-Path $VideoPath)) {
    $playerArgs += "`"$VideoPath`""
}
Start-Process -FilePath $PlayerExe -ArgumentList $playerArgs
