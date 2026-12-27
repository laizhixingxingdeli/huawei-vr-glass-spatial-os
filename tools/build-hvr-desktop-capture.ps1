<#
.SYNOPSIS
    Builds native/hvr-desktop-capture/build/hvr_desktop_capture.dll (C++20 DXGI 90Hz Desktop Duplication)
    and installs it into apps/vr-home/Assets/_App/Plugins/x86_64/hvr_desktop_capture.dll.
#>
[CmdletBinding()]
param(
    [switch]$RunTests
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$CapRoot       = Join-Path $WorkspaceRoot "native\hvr-desktop-capture"
$BuildDir      = Join-Path $CapRoot "build"
$PluginDir     = Join-Path $WorkspaceRoot "apps\vr-home\Assets\_App\Plugins\x86_64"

New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null
New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null

$VcVarsCandidates = @(
    "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat"
)
$VcVars = $VcVarsCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $VcVars) {
    Write-Host "[ERROR] 未检测到 Visual Studio 2022 x64 MSVC 工具链。" -ForegroundColor Red
    exit 1
}

$SrcFile  = Join-Path $CapRoot "src\hvr_desktop_capture.cpp"
$TestFile = Join-Path $CapRoot "tests\hvr_desktop_capture_test.cpp"
$OutDll   = Join-Path $BuildDir "hvr_desktop_capture.dll"
$OutLib   = Join-Path $BuildDir "hvr_desktop_capture.lib"
$OutTest  = Join-Path $BuildDir "hvr-desktop-capture-test.exe"
$CmdPath  = Join-Path $BuildDir "_compile_cap.cmd"

$CapCxxFlags = "/nologo /utf-8 /std:c++20 /O2 /Ob3 /Oi /Ot /GL /arch:AVX2 /fp:fast /Gy /Gw /EHsc /W4 /wd4100 /wd4324 /D_CRT_SECURE_NO_WARNINGS /DWIN32_LEAN_AND_MEAN /DNOMINMAX"
$cmd = @"
@echo off
chcp 65001 >nul
call "$VcVars" >nul
if errorlevel 1 exit /b 1
cl.exe $CapCxxFlags /LD "$SrcFile" /Fe:"$OutDll" /Fo:"$BuildDir\\" /link /LTCG /OPT:REF /OPT:ICF /IMPLIB:"$OutLib" d3d11.lib dxgi.lib d3dcompiler.lib user32.lib shell32.lib avrt.lib winmm.lib
if errorlevel 1 exit /b 1
cl.exe $CapCxxFlags "$TestFile" "$OutLib" /Fe:"$OutTest" /Fo:"$BuildDir\\" /link /LTCG /OPT:REF /OPT:ICF d3d11.lib dxgi.lib
if errorlevel 1 exit /b 1
"@

[System.IO.File]::WriteAllText($CmdPath, $cmd, (New-Object System.Text.UTF8Encoding($false)))
& cmd.exe /c "`"$CmdPath`""
if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] hvr_desktop_capture.dll 编译失败！" -ForegroundColor Red
    exit 1
}

$TargetPluginDll = Join-Path $PluginDir "hvr_desktop_capture.dll"
Get-ChildItem -Path $BuildDir, $PluginDir -Filter "hvr_desktop_capture.dll.old*" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item -Path $_.FullName -Force -ErrorAction SilentlyContinue
}
foreach ($dllPath in @($OutDll, $TargetPluginDll)) {
    if (Test-Path $dllPath) {
        try {
            $fs = [System.IO.File]::Open($dllPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
            $fs.Close()
        } catch {
            Move-Item -Path $dllPath -Destination "$dllPath.old.$([DateTime]::UtcNow.Ticks)" -Force
        }
    }
}
Copy-Item -Path $OutDll -Destination $TargetPluginDll -Force
Write-Host "[SUCCESS] 90Hz DXGI 桌面捕获 DLL 已编译并部署到 Unity 插件目录：$PluginDir\hvr_desktop_capture.dll" -ForegroundColor Green

if ($RunTests) {
    Write-Host "=== Running DXGI Desktop Capture Live Test ===" -ForegroundColor Cyan
    & $OutTest
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
