<#
.SYNOPSIS
    Self-Owned HVR Spatial OS Shell Host (ZERO SteamVR, ZERO Huawei PCVR Assistant).
    Launches builds\vr-home\vr-home.exe using the self-owned C++20 6DoF OpenXR Runtime,
    and seamlessly hands off the HMD between VR Space Desktop and any selected VR app
    (such as VR Video Player), automatically returning to VR Space Desktop when the app closes!

.EXAMPLE
    .\tools\hvr-shell-host.ps1
    .\tools\hvr-shell-host.ps1 -CompositorMode preview
#>
[CmdletBinding()]
param(
    [ValidateSet("auto", "dxgi", "preview", "headless")]
    [string]$CompositorMode = "auto",

    [switch]$SingleShot
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$RuntimeJson   = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.json"
$RuntimeDll    = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.dll"
$TelemetryPath = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_runtime_telemetry.json"
$HomeExe       = Join-Path $WorkspaceRoot "builds\vr-home\vr-home.exe"
$HandoffFile   = Join-Path $WorkspaceRoot "builds\hvr_shell_handoff.json"
$LogFile       = Join-Path $WorkspaceRoot "builds\hvr_openxr_runtime.log"
$AsrPythonW    = Join-Path $PSScriptRoot ".asr-venv\Scripts\pythonw.exe"
$AsrPython     = if (Test-Path $AsrPythonW) { $AsrPythonW } else { Join-Path $PSScriptRoot ".asr-venv\Scripts\python.exe" }
$AsrDaemon     = Join-Path $PSScriptRoot "hvr-voice-daemon.py"
$CurtainScript = Join-Path $PSScriptRoot "hvr-hmd-curtain.ps1"
$AsrProc       = $null
$CurtainProc   = $null

if ((Test-Path $AsrPython) -and (Test-Path $AsrDaemon)) {
    $asrAlive = $false
    try {
        $resp = Invoke-RestMethod -Uri "http://127.0.0.1:17890/health" -TimeoutSec 1 -ErrorAction Stop
        if ($resp.ok -and $null -ne $resp.full_duplex_ws -and $null -ne $resp.live_subtitles_supported -and $null -ne $resp.aec_active_device) { $asrAlive = $true }
    } catch {}
    if (-not $asrAlive) {
        Write-Host "[HVR OS] 正在后台预热眼镜双麦全双工语音引擎 (KWS/VAD + Whisper GPU + 本地高拟真 Kokoro TTS + 同声字幕)..." -ForegroundColor Cyan
        $AsrProc = Start-Process -FilePath $AsrPython -ArgumentList @("`"$AsrDaemon`"", "--port", "17890", "--ws-port", "17891") -WindowStyle Hidden -PassThru
    }
}

if (-not (Test-Path $RuntimeJson) -or -not (Test-Path $RuntimeDll)) {
    Write-Host "[HVR OS] 正在编译自研 6DoF OpenXR 驱动..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "build-hvr-runtime.ps1")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (-not (Test-Path $HomeExe)) {
    Write-Host "[HVR OS] 未找到 builds\vr-home\vr-home.exe，正在自动构建 VR 空间桌面..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "build-vr-home.ps1")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# Process-tree scoped OpenXR override — NEVER touches global Windows registry or SteamVR!
$env:XR_RUNTIME_JSON     = $RuntimeJson
$env:HVR_COMPOSITOR_MODE = $CompositorMode
$env:HVR_WORKSPACE_ROOT  = $WorkspaceRoot
$env:HVR_SHELL_HOST      = "1"
$env:HVR_HANDOFF_FILE    = $HandoffFile
$env:HVR_TELEMETRY_FILE  = $TelemetryPath
$env:HVR_LOG_FILE        = $LogFile

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [HVR OS] 自研 6DoF VR 空间桌面宿主已启动（零 SteamVR / 零华为助手）" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  OpenXR Runtime : $RuntimeJson"
Write-Host "  Telemetry JSON : $TelemetryPath"
Write-Host "  CompositorMode : $CompositorMode"
Write-Host "  Runtime Log    : $LogFile"
Write-Host ""

# Start pure-dark HMD transition curtain behind OpenXR compositor on CV10 monitor (eliminates Windows desktop flash during app switches!)
if ($CompositorMode -ne "preview" -and $CompositorMode -ne "headless" -and (Test-Path $CurtainScript)) {
    try {
        $CurtainProc = Start-Process -FilePath "powershell.exe" `
            -ArgumentList @("-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", "`"$CurtainScript`"", "-ParentPid", "$PID") `
            -WindowStyle Hidden -PassThru
    } catch { }
}

try {
while ($true) {
    if (Test-Path $HandoffFile) {
        Remove-Item -Path $HandoffFile -Force -ErrorAction SilentlyContinue
    }

    Write-Host "[HVR OS] 进入 VR 空间桌面 (vr-home.exe)..." -ForegroundColor Green
    $homeArgs = @("-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720")
    $homeProc = Start-Process -FilePath $HomeExe -ArgumentList $homeArgs -WorkingDirectory (Split-Path -Parent $HomeExe) -PassThru
    $homeProc.WaitForExit()

    if ($SingleShot) {
        Write-Host "[HVR OS] SingleShot 模式完成，安全退出。" -ForegroundColor Cyan
        break
    }

    if (-not (Test-Path $HandoffFile)) {
        Write-Host "[HVR OS] 用户已直接关闭 VR 空间桌面，退出宿主。" -ForegroundColor Cyan
        break
    }

    $handoff = $null
    try {
        $handoff = Get-Content -Path $HandoffFile -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        Write-Host "[HVR OS] 读取切换指令失败，退出宿主。" -ForegroundColor Yellow
        break
    } finally {
        Remove-Item -Path $HandoffFile -Force -ErrorAction SilentlyContinue
    }

    if ($null -eq $handoff -or $handoff.action -eq "exit") {
        Write-Host "[HVR OS] 收到退出 VR 指令，已释放头显与 6DoF 摄像头。" -ForegroundColor Cyan
        break
    }

    if ($handoff.action -eq "launch" -and (-not [string]::IsNullOrWhiteSpace($handoff.exe_path)) -and (Test-Path $handoff.exe_path)) {
        # 等待 160ms 确保上一 OpenXR 会话完全释放 Par-CG012 HID/UVC，期间由 CV10 暗幕无缝承接零闪桌面
        Start-Sleep -Milliseconds 160

        Write-Host "[HVR OS] 正在无缝移交头显至：【$($handoff.display_name)】 ($($handoff.exe_path))" -ForegroundColor Cyan
        $appArgs = New-Object System.Collections.Generic.List[string]
        $appArgs.Add("-screen-fullscreen")
        $appArgs.Add("0")
        $appArgs.Add("-screen-width")
        $appArgs.Add("1280")
        $appArgs.Add("-screen-height")
        $appArgs.Add("720")

        if (-not [string]::IsNullOrWhiteSpace($handoff.extra_args)) {
            $appArgs.Add($handoff.extra_args)
        }
        if (-not [string]::IsNullOrWhiteSpace($handoff.video_path)) {
            $isUrl = $handoff.video_path -match "^https?://"
            if ($isUrl -or (Test-Path $handoff.video_path)) {
                Write-Host "  附带启动媒体：$($handoff.video_path)" -ForegroundColor Gray
                $appArgs.Add("`"$($handoff.video_path)`"")
            }
        }

        $appProc = Start-Process -FilePath $handoff.exe_path -ArgumentList $appArgs -WorkingDirectory (Split-Path -Parent $handoff.exe_path) -PassThru
        $appProc.WaitForExit()

        Write-Host "[HVR OS] 【$($handoff.display_name)】已关闭，自动返回 VR 空间桌面..." -ForegroundColor Green
        Start-Sleep -Milliseconds 160

        if ($handoff.return_to_home -eq $false) {
            break
        }
        continue
    }

    Write-Host "[HVR OS] 未识别的切换目标，返回主循环退出。" -ForegroundColor Yellow
    break
}
} finally {
    if ($null -ne $CurtainProc -and (-not $CurtainProc.HasExited)) {
        try { $CurtainProc.Kill() } catch { }
    }
}
