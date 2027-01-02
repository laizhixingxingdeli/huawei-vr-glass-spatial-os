<#
.SYNOPSIS
    Launches HVR Spatial Piano using the self-owned HvrGlass Direct OpenXR Runtime.
    ZERO SteamVR, ZERO Huawei PCVR Assistant!

.EXAMPLE
    .\tools\launch-vr-piano-direct.ps1
    .\tools\launch-vr-piano-direct.ps1 -CompositorMode preview
#>
[CmdletBinding()]
param(
    [ValidateSet("auto", "dxgi", "preview", "headless")]
    [string]$CompositorMode = "auto"
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$RuntimeJson   = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.json"
$RuntimeDll    = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.dll"
$PianoExe      = Join-Path $WorkspaceRoot "builds\vr-piano\vr-piano.exe"

# Reuse main workspace's prebuilt runtime DLL if worktree hasn't built native runtime yet
if (-not (Test-Path $RuntimeJson) -or -not (Test-Path $RuntimeDll)) {
    $FallbackJson = "C:\program1\VR\native\hvr-openxr-runtime\build\hvr_openxr_runtime.json"
    $FallbackDll  = "C:\program1\VR\native\hvr-openxr-runtime\build\hvr_openxr_runtime.dll"
    if ((Test-Path $FallbackJson) -and (Test-Path $FallbackDll)) {
        $RuntimeJson = $FallbackJson
        $RuntimeDll  = $FallbackDll
    } else {
        Write-Host "[INFO] 尚未检测到自研 OpenXR 运行时 DLL，自动编译中..." -ForegroundColor Yellow
        & (Join-Path $PSScriptRoot "build-hvr-runtime.ps1")
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

if (-not (Test-Path $PianoExe)) {
    Write-Host "[ERROR] 未找到 builds\vr-piano\vr-piano.exe，请先运行 .\tools\build-vr-piano.ps1 -RunSelfTest" -ForegroundColor Red
    exit 1
}

$env:XR_RUNTIME_JSON     = $RuntimeJson
$env:HVR_COMPOSITOR_MODE = $CompositorMode
$env:HVR_WORKSPACE_ROOT  = $WorkspaceRoot
$env:HVR_TELEMETRY_FILE  = Join-Path (Split-Path -Parent $RuntimeJson) "hvr_runtime_telemetry.json"
$env:HVR_LOG_FILE        = Join-Path $WorkspaceRoot "builds\hvr_openxr_piano_runtime.log"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [HVR空间钢琴] 自研 OpenXR 90Hz 直连模式（机械键盘弹奏）" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  OpenXR Runtime : $RuntimeJson"
Write-Host "  CompositorMode : $CompositorMode"
Write-Host "  快捷键：Z-M/A-J/Q-U 弹奏(Shift黑键) | K 换键位 | Space 延音 | Enter 开始 | ←/→ 切歌 | Tab 换模式 | F9 演示 | Home 回主页"

$argList = @("-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720")
Start-Process -FilePath $PianoExe -ArgumentList $argList -WorkingDirectory (Split-Path -Parent $PianoExe)
Write-Host "[OK] 已启动 vr-piano.exe！" -ForegroundColor Green
