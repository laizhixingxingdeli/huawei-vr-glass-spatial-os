<#
.SYNOPSIS
    One-click headless Unity 2022.3 build for apps/vr-home -> builds/vr-home/vr-home.exe.

.EXAMPLE
    .\tools\build-vr-home.ps1
    .\tools\build-vr-home.ps1 -RunSelfTest
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$UnityExe = "",

    [switch]$RunSelfTest
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$ProjectPath   = Join-Path $WorkspaceRoot "apps\vr-home"
$BuildExePath  = Join-Path $WorkspaceRoot "builds\vr-home\vr-home.exe"
$LogPath       = Join-Path $WorkspaceRoot "builds\vr-home-build.log"
$TestLogPath   = Join-Path $WorkspaceRoot "builds\vr-home-selftest.log"

function Find-UnityEditorExecutable {
    $candidates = New-Object System.Collections.Generic.List[string]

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
    Write-Host "[ERROR] 未检测到本机 Unity 2022.3 LTS Editor，请先通过 Unity Hub 安装。" -ForegroundColor Red
    exit 1
}

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null

if ($RunSelfTest) {
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host " [VR空间桌面] 运行 Unity 无界面自动化自测" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor Cyan
    $testArgs = @(
        "-batchmode",
        "-quit",
        "-projectPath", "`"$ProjectPath`"",
        "-buildTarget", "Win64",
        "-executeMethod", "HvrApps.VrHome.Editor.VrHomeSelfTest.RunAllTestsBatchMode",
        "-logFile", "`"$TestLogPath`""
    )
    $tproc = Start-Process -FilePath $UnityExe -ArgumentList $testArgs -PassThru
    $tproc.WaitForExit()
    if (Test-Path $TestLogPath) {
        Get-Content $TestLogPath | Select-String -Pattern "VrHomeSelfTest|\[FAIL\]|error CS|warning CS" | ForEach-Object {
            Write-Host "  $($_.Line)"
        }
    }
    if ($tproc.ExitCode -ne 0) {
        Write-Host "[ERROR] VR 空间桌面自测失败 (ExitCode=$($tproc.ExitCode))，详见：$TestLogPath" -ForegroundColor Red
        exit 1
    }
    Write-Host "[OK] VR 空间桌面自动化自测全部通过！" -ForegroundColor Green
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [VR空间桌面] 开始一键无界面打包 (Windows x64 PCVR)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Unity   : $UnityExe"
Write-Host "  Project : $ProjectPath"
Write-Host "  Output  : $BuildExePath"
Write-Host "  Log     : $LogPath"
Write-Host ""

$liveRunning = Get-Process -Name "vr-home" -ErrorAction SilentlyContinue
$TargetDir   = Split-Path -Parent $BuildExePath
$StagingDir  = Join-Path $WorkspaceRoot "builds\vr-home-staging"

if ($liveRunning) {
    Write-Host "[INFO] 检测到 vr-home.exe 正在运行，启用 NTFS 热部署构建通道 ($StagingDir -> $TargetDir)..." -ForegroundColor Yellow
    if (Test-Path $StagingDir) { Remove-Item -Path $StagingDir -Recurse -Force -ErrorAction SilentlyContinue }
    $env:HVR_BUILD_OUTPUT_DIR = $StagingDir
    $ActualBuildExe = Join-Path $StagingDir "vr-home.exe"
} else {
    $env:HVR_BUILD_OUTPUT_DIR = ""
    $ActualBuildExe = $BuildExePath
}

$argsList = @(
    "-batchmode",
    "-quit",
    "-projectPath", "`"$ProjectPath`"",
    "-buildTarget", "Win64",
    "-executeMethod", "HvrApps.VrHome.Editor.VrHomeSceneCreator.BuildVrHomeBatchMode",
    "-logFile", "`"$LogPath`""
)

$proc = Start-Process -FilePath $UnityExe -ArgumentList $argsList -PassThru
$proc.WaitForExit()
$env:HVR_BUILD_OUTPUT_DIR = ""

if ($proc.ExitCode -ne 0 -or (-not (Test-Path $ActualBuildExe))) {
    Write-Host "[ERROR] Unity 打包失败 (ExitCode=$($proc.ExitCode))，请查看构建日志：$LogPath" -ForegroundColor Red
    exit 1
}

if ($liveRunning) {
    Get-ChildItem -Path $TargetDir -Recurse -Filter "*.old.*" -ErrorAction SilentlyContinue | ForEach-Object {
        Remove-Item -Path $_.FullName -Force -ErrorAction SilentlyContinue
    }
    $ticks = [DateTime]::UtcNow.Ticks
    Get-ChildItem -Path $StagingDir -Recurse | ForEach-Object {
        $item = $_
        $rel = $item.FullName.Substring($StagingDir.Length + 1)
        $dst = Join-Path $TargetDir $rel
        if ($item.PSIsContainer) {
            New-Item -ItemType Directory -Force -Path $dst | Out-Null
        } else {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
            if (Test-Path $dst) {
                try {
                    Copy-Item -Path $item.FullName -Destination $dst -Force -ErrorAction Stop
                } catch {
                    Move-Item -Path $dst -Destination "$dst.old.$ticks" -Force
                    Copy-Item -Path $item.FullName -Destination $dst -Force
                }
            } else {
                Copy-Item -Path $item.FullName -Destination $dst -Force
            }
        }
    }
    Remove-Item -Path $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
}

$GitMarker = Join-Path $WorkspaceRoot ".git"
$IsLinkedWorktree = (Test-Path $GitMarker -PathType Leaf)
$DeskPath = [Environment]::GetFolderPath("Desktop")
if ((-not $IsLinkedWorktree) -and (-not [string]::IsNullOrWhiteSpace($DeskPath)) -and (Test-Path $DeskPath)) {
    try {
        $wsh = New-Object -ComObject WScript.Shell
        $lnkPath = Join-Path $DeskPath "VR空间桌面.lnk"
        $lnk = $wsh.CreateShortcut($lnkPath)
        $lnk.TargetPath = Join-Path $WorkspaceRoot "启动VR空间桌面.bat"
        $lnk.WorkingDirectory = $WorkspaceRoot
        $lnk.IconLocation = "$BuildExePath,0"
        $lnk.WindowStyle = 7
        $lnk.Description = "HUAWEI VR Glass 空间桌面"
        $lnk.Save()
    } catch { }
}

Write-Host ""
Write-Host "[SUCCESS] 打包完成：$BuildExePath" -ForegroundColor Green
Write-Host "桌面唯一总入口已就绪：双击桌面【VR空间桌面】即可一键启动全套自研 VR 系统！" -ForegroundColor Green
