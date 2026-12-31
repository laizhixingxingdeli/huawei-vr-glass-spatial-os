<#
.SYNOPSIS
    Launches VR Video Player using the 100% self-owned HvrGlass Direct OpenXR Runtime.
    ZERO SteamVR, ZERO Huawei PCVR Assistant!

.EXAMPLE
    .\tools\launch-vr-player-direct.ps1
    .\tools\launch-vr-player-direct.ps1 -VideoPath "C:\Videos\demo_vr180.mp4"
    .\tools\launch-vr-player-direct.ps1 -CompositorMode preview
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$VideoPath = "",

    [ValidateSet("auto", "dxgi", "preview", "headless")]
    [string]$CompositorMode = "auto"
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$RuntimeJson   = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.json"
$RuntimeDll    = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.dll"
$PlayerExe     = Join-Path $WorkspaceRoot "builds\vr-player\vr-player.exe"

if (-not (Test-Path $RuntimeJson) -or -not (Test-Path $RuntimeDll)) {
    Write-Host "[INFO] 尚未检测到自研 OpenXR 运行时 DLL，自动编译中..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "build-hvr-runtime.ps1")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (-not (Test-Path $PlayerExe)) {
    Write-Host "[ERROR] 未找到 builds\vr-player\vr-player.exe，请先运行 .\tools\build-vr-player.ps1" -ForegroundColor Red
    exit 1
}

# Set XR_RUNTIME_JSON for this process tree ONLY (never mutates global Windows registry!)
$env:XR_RUNTIME_JSON     = $RuntimeJson
$env:HVR_COMPOSITOR_MODE = $CompositorMode
$env:HVR_WORKSPACE_ROOT  = $WorkspaceRoot
$env:HVR_TELEMETRY_FILE  = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_runtime_telemetry.json"
$env:HVR_LOG_FILE        = Join-Path $WorkspaceRoot "builds\hvr_openxr_runtime.log"

$AsrPythonW = Join-Path $PSScriptRoot ".asr-venv\Scripts\pythonw.exe"
$AsrPython  = if (Test-Path $AsrPythonW) { $AsrPythonW } else { Join-Path $PSScriptRoot ".asr-venv\Scripts\python.exe" }
$AsrDaemon  = Join-Path $PSScriptRoot "hvr-voice-daemon.py"
if ((Test-Path $AsrPython) -and (Test-Path $AsrDaemon)) {
    $asrAlive = $false
    try {
        $resp = Invoke-RestMethod -Uri "http://127.0.0.1:17890/health" -TimeoutSec 1 -ErrorAction Stop
        if ($resp.ok -and $null -ne $resp.full_duplex_ws -and $null -ne $resp.live_subtitles_supported -and $null -ne $resp.aec_active_device) { $asrAlive = $true }
    } catch {}
    if (-not $asrAlive) {
        Write-Host "[INFO] 正在后台预热眼镜双麦全双工语音引擎 (KWS/VAD + Whisper GPU + 本地高拟真 Kokoro TTS + 同声字幕)..." -ForegroundColor Cyan
        Start-Process -FilePath $AsrPython -ArgumentList @("`"$AsrDaemon`"", "--port", "17890", "--ws-port", "17891") -WindowStyle Hidden | Out-Null
    }
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [VR视频播放器] 自研底层驱动直连模式（无 SteamVR / 无华为助手）" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  OpenXR Runtime : $RuntimeJson"
Write-Host "  CompositorMode : $CompositorMode"
Write-Host "  Runtime Log    : $($env:HVR_LOG_FILE)"

$argList = @("-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720")
if (-not [string]::IsNullOrWhiteSpace($VideoPath) -and (Test-Path $VideoPath)) {
    Write-Host "  Startup Video  : $VideoPath"
    $argList += "`"$VideoPath`""
}

Start-Process -FilePath $PlayerExe -ArgumentList $argList -WorkingDirectory (Split-Path -Parent $PlayerExe)
Write-Host "[OK] 已启动 vr-player.exe（完全脱离 SteamVR 与华为 PCVR 助手）。" -ForegroundColor Green
