<#
.SYNOPSIS
    One-click headless Unity 2022.3 build for apps/vr-piano -> builds/vr-piano/vr-piano.exe.

.EXAMPLE
    .\tools\build-vr-piano.ps1 -RunSelfTest
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$UnityExe = "",

    [switch]$RunSelfTest
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$ProjectPath   = Join-Path $WorkspaceRoot "apps\vr-piano"
$BuildExePath  = Join-Path $WorkspaceRoot "builds\vr-piano\vr-piano.exe"
$LogPath       = Join-Path $WorkspaceRoot "builds\vr-piano-build.log"
$TestLogPath   = Join-Path $WorkspaceRoot "builds\vr-piano-selftest.log"

function Find-UnityEditorExecutable {
    $candidates = New-Object System.Collections.Generic.List[string]
    $roots = @(
        "C:\Program Files\Unity\Hub\Editor",
        "D:\Unity\Hub\Editor",
        "D:\Program Files\Unity\Hub\Editor"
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
        $verFile = Join-Path $ProjectPath "ProjectSettings\ProjectVersion.txt"
        if (Test-Path $verFile) {
            $verText = Get-Content $verFile -Raw -Encoding UTF8
            if ($verText -match "m_EditorVersion:\s*([^\r\n]+)") {
                $targetVer = $Matches[1].Trim()
                $exact = $candidates | Where-Object { $_ -like "*\$targetVer\*" } | Select-Object -First 1
                if ($exact) { return $exact }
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
    Write-Host "[ERROR] 未检测到本机 Unity 2022.3 LTS Editor。" -ForegroundColor Red
    exit 1
}

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null

if ($RunSelfTest) {
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host " [HVR空间钢琴] 运行 Unity 无界面冒烟测试" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor Cyan
    $testArgs = @(
        "-batchmode",
        "-quit",
        "-projectPath", "`"$ProjectPath`"",
        "-buildTarget", "Win64",
        "-executeMethod", "HvrApps.VrPiano.Editor.VrPianoSelfTest.RunAllTestsBatchMode",
        "-logFile", "`"$TestLogPath`""
    )
    $tproc = Start-Process -FilePath $UnityExe -ArgumentList $testArgs -PassThru
    $tproc.WaitForExit()
    if (Test-Path $TestLogPath) {
        Get-Content $TestLogPath | Select-String -Pattern "VrPianoSelfTest|\[FAIL\]|error CS" | ForEach-Object {
            Write-Host "  $($_.Line)"
        }
    }
    if ($tproc.ExitCode -ne 0) {
        Write-Host "[ERROR] VR 钢琴冒烟测试失败 (ExitCode=$($tproc.ExitCode))，详见：$TestLogPath" -ForegroundColor Red
        exit 1
    }
    Write-Host "[OK] VR 空间钢琴冒烟测试全部通过！" -ForegroundColor Green
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [HVR空间钢琴] 开始一键无界面打包 (Windows x64 PCVR)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Unity   : $UnityExe"
Write-Host "  Project : $ProjectPath"
Write-Host "  Output  : $BuildExePath"

$argsList = @(
    "-batchmode",
    "-quit",
    "-projectPath", "`"$ProjectPath`"",
    "-buildTarget", "Win64",
    "-executeMethod", "HvrApps.VrPiano.Editor.VrPianoSceneCreator.BuildVrPianoBatchMode",
    "-logFile", "`"$LogPath`""
)

$proc = Start-Process -FilePath $UnityExe -ArgumentList $argsList -PassThru
$proc.WaitForExit()

if ($proc.ExitCode -ne 0 -or (-not (Test-Path $BuildExePath))) {
    Write-Host "[ERROR] Unity 打包失败 (ExitCode=$($proc.ExitCode))，详见：$LogPath" -ForegroundColor Red
    if (Test-Path $LogPath) {
        Get-Content $LogPath | Select-String -Pattern "error CS|\[VR钢琴\]|BuildFailed" | Select-Object -Last 20 | ForEach-Object {
            Write-Host "  $($_.Line)" -ForegroundColor Yellow
        }
    }
    exit 1
}

Write-Host "[OK] HVR 空间钢琴打包成功：$BuildExePath" -ForegroundColor Green
