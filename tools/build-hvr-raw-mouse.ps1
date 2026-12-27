<#
.SYNOPSIS
    Builds native/hvr-raw-mouse/build/hvr_raw_mouse.dll (Global WM_INPUT Raw Mouse + Xiaomi BT Remote Bridge)
    and deploys it into packages/com.hvrglass.input/Plugins/x86_64/hvr_raw_mouse.dll.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$MouseRoot     = Join-Path $WorkspaceRoot "native\hvr-raw-mouse"
$BuildDir      = Join-Path $MouseRoot "build"
$PluginDir     = Join-Path $WorkspaceRoot "packages\com.hvrglass.input\Plugins\x86_64"

New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null
New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null

$VcVarsCandidates = @(
    "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat"
)
$VcVars = $VcVarsCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $VcVars) { exit 1 }

$SrcFile = Join-Path $MouseRoot "src\hvr_raw_mouse.cpp"
$OutDll  = Join-Path $BuildDir "hvr_raw_mouse.dll"
$OutLib  = Join-Path $BuildDir "hvr_raw_mouse.lib"
$CmdPath = Join-Path $BuildDir "_compile_mouse.cmd"

# Remove old .old.* artifacts if unlocked; rename locked DLL in-place on NTFS if loaded
Get-ChildItem -Path $BuildDir, $PluginDir -Filter "*.old.*" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item -Path $_.FullName -Force -ErrorAction SilentlyContinue
}
foreach ($targetDll in @($OutDll, (Join-Path $PluginDir "hvr_raw_mouse.dll"))) {
    if (Test-Path $targetDll) {
        try {
            $fs = [System.IO.File]::Open($targetDll, 'Open', 'ReadWrite', 'None')
            $fs.Close()
        } catch {
            $stale = "$targetDll.old.$([DateTime]::UtcNow.Ticks)"
            Move-Item -Path $targetDll -Destination $stale -Force -ErrorAction SilentlyContinue
        }
    }
}

$cmd = @"
@echo off
chcp 65001 >nul
call "$VcVars" >nul
if errorlevel 1 exit /b 1
cl.exe /nologo /utf-8 /std:c++20 /O2 /Ob3 /Oi /Ot /GL /arch:AVX2 /EHsc /W4 /wd4100 /D_CRT_SECURE_NO_WARNINGS /DWIN32_LEAN_AND_MEAN /DNOMINMAX /LD "$SrcFile" /Fe:"$OutDll" /Fo:"$BuildDir\\" /link /LTCG /OPT:REF /OPT:ICF /IMPLIB:"$OutLib" user32.lib hid.lib
if errorlevel 1 exit /b 1
"@

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($CmdPath, $cmd, $utf8NoBom)
& cmd.exe /c "`"$CmdPath`""
if ($LASTEXITCODE -ne 0) { exit 1 }

Copy-Item -Path $OutDll -Destination (Join-Path $PluginDir "hvr_raw_mouse.dll") -Force
Write-Host "[SUCCESS] 全局 Raw Mouse + 小米蓝牙语音遥控器 DLL 已编译并部署：$PluginDir\hvr_raw_mouse.dll" -ForegroundColor Green
