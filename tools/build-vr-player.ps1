<#
.SYNOPSIS
    One-click headless Unity build for apps/vr-player -> builds/vr-player/vr-player.exe.

.EXAMPLE
    .\tools\build-vr-player.ps1
    .\tools\build-vr-player.ps1 -UnityExe "D:\Unity\2022.3.40f1\Editor\Unity.exe"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$UnityExe = "",

    [switch]$RunSelfTest
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$ProjectPath   = Join-Path $WorkspaceRoot "apps\vr-player"
$BuildExePath  = Join-Path $WorkspaceRoot "builds\vr-player\vr-player.exe"
$LogPath       = Join-Path $WorkspaceRoot "builds\vr-player-build.log"
$TestLogPath   = Join-Path $WorkspaceRoot "builds\vr-player-selftest.log"

function Find-UnityEditorExecutable {
    $candidates = New-Object System.Collections.Generic.List[string]

    # 1. Check Unity Hub editors-v2.json
    $hubJson = Join-Path $env:APPDATA "UnityHub\editors-v2.json"
    if (Test-Path $hubJson) {
        try {
            $parsed = Get-Content $hubJson -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($parsed.data) {
                foreach ($item in $parsed.data) {
                    if ($item.location) {
                        foreach ($loc in $item.location) {
                            if (Test-Path $loc) { $candidates.Add($loc) }
                        }
                    }
                }
            }
        } catch { }
    }

    # 2. Check common Hub / custom install roots
    $roots = @(
        "C:\Program Files\Unity\Hub\Editor",
        "D:\Unity\Hub\Editor",
        "D:\Program Files\Unity\Hub\Editor",
        "E:\Unity\Hub\Editor"
    )
    foreach ($root in $roots) {
        if (Test-Path $root) {
            Get-ChildItem -Path $root -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                $exe = Join-Path $_.FullName "Editor\Unity.exe"
                if (Test-Path $exe) { $candidates.Add($exe) }
            }
        }
    }

    if ($candidates.Count -gt 0) {
        # Prefer the exact Unity Editor version recorded in ProjectSettings\ProjectVersion.txt
        $verFile = Join-Path $ProjectPath "ProjectSettings\ProjectVersion.txt"
        if (Test-Path $verFile) {
            $verText = Get-Content $verFile -Raw -Encoding UTF8
            if ($verText -match "m_EditorVersion:\s*([^\r\n]+)") {
                $targetVer = $Matches[1].Trim()
                $exact = $candidates | Where-Object { $_ -like "*\$targetVer\*" } | Select-Object -First 1
                if ($exact) {
                    return $exact
                }
            }
        }
        return ($candidates | Sort-Object -Descending | Select-Object -First 1)
    }
    return $null
}

if ([string]::IsNullOrWhiteSpace($UnityExe)) {
    $UnityExe = Find-UnityEditorExecutable
}

if ([string]::IsNullOrWhiteSpace($UnityExe) -or (-not (Test-Path $UnityExe))) {
    Write-Host ""
    Write-Host "[VR视频播放器] 未检测到本机 Unity Editor，因此尚无法自动编译生成 vr-player.exe。" -ForegroundColor Yellow
    Write-Host ""
    Write-Host "请任选以下方式之一：" -ForegroundColor Cyan
    Write-Host "  1. 安装 Unity Hub + Unity 2022.3 LTS (或 Unity 6 LTS)，安装完成后重新运行本脚本："
    Write-Host "       .\tools\build-vr-player.ps1"
    Write-Host "  2. 如果你已将 Unity 安装在其他自定义路径，请指定路径运行："
    Write-Host "       .\tools\build-vr-player.ps1 -UnityExe `"<你的路径>\Editor\Unity.exe`""
    Write-Host ""
    exit 1
}

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null

if ($RunSelfTest) {
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host " [VR视频播放器] 运行 Unity 无界面自动化自测" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor Cyan
    $testArgs = @(
        "-batchmode",
        "-quit",
        "-projectPath", "`"$ProjectPath`"",
        "-buildTarget", "Win64",
        "-executeMethod", "HvrApps.VrPlayer.Editor.VrPlayerSelfTest.RunAllTestsBatchMode",
        "-logFile", "`"$TestLogPath`""
    )
    $tproc = Start-Process -FilePath $UnityExe -ArgumentList $testArgs -PassThru
    $tproc.WaitForExit()
    if (Test-Path $TestLogPath) {
        Get-Content $TestLogPath | Select-String -Pattern "VrPlayerSelfTest|\[FAIL\]|error CS|warning CS" | ForEach-Object {
            Write-Host "  $($_.Line)"
        }
    }
    if ($tproc.ExitCode -ne 0) {
        Write-Host "[ERROR] VR 视频播放器自测失败 (ExitCode=$($tproc.ExitCode))，详见：$TestLogPath" -ForegroundColor Red
        exit 1
    }
    Write-Host "[OK] VR 视频播放器自动化自测全部通过！" -ForegroundColor Green
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [VR视频播放器] 开始一键无界面打包 (Windows x64 PCVR)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Unity   : $UnityExe"
Write-Host "  Project : $ProjectPath"
Write-Host "  Output  : $BuildExePath"
Write-Host "  Log     : $LogPath"
Write-Host ""

$argsList = @(
    "-batchmode",
    "-quit",
    "-projectPath", "`"$ProjectPath`"",
    "-buildTarget", "Win64",
    "-executeMethod", "HvrApps.VrPlayer.Editor.VrPlayerSceneCreator.BuildVrPlayerBatchMode",
    "-logFile", "`"$LogPath`""
)

$proc = Start-Process -FilePath $UnityExe -ArgumentList $argsList -PassThru
$proc.WaitForExit()
if ($proc.ExitCode -ne 0 -or (-not (Test-Path $BuildExePath))) {
    Write-Host "[ERROR] Unity 打包失败 (ExitCode=$($proc.ExitCode))，请查看构建日志：$LogPath" -ForegroundColor Red
    exit 1
}

Write-Host ""
Write-Host "[SUCCESS] 打包完成：$BuildExePath" -ForegroundColor Green
Write-Host "已收编至统一入口：直接双击桌面【VR空间桌面】即可在 VR 内无缝进入本地 3D 影院！" -ForegroundColor Green
