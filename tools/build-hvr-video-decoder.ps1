<#
.SYNOPSIS
    Builds native/hvr-video-decoder/build/hvr_dxva_player.dll (Zero-Copy D3D11VA 8K 60fps 10-bit HEVC/AV1/H.264 Hardware Decoder)
    and deploys it into apps/vr-player/Assets/_App/Plugins/x86_64/hvr_dxva_player.dll.
#>
[CmdletBinding()]
param(
    [switch]$RunTests
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$DecRoot       = Join-Path $WorkspaceRoot "native\hvr-video-decoder"
$BuildDir      = Join-Path $DecRoot "build"
$PluginDir     = Join-Path $WorkspaceRoot "packages\com.hvrglass.player\Plugins\x86_64"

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

$SrcFile  = Join-Path $DecRoot "src\hvr_dxva_player.cpp"
$TestFile = Join-Path $DecRoot "tests\hvr_dxva_player_test.cpp"
$OutDll   = Join-Path $BuildDir "hvr_dxva_player.dll"
$OutLib   = Join-Path $BuildDir "hvr_dxva_player.lib"
$OutTest  = Join-Path $BuildDir "hvr-dxva-player-test.exe"
$CmdPath  = Join-Path $BuildDir "_compile_dxva.cmd"

$cmd = @"
@echo off
call "$VcVars" >nul
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++20 /O2 /EHsc /W4 /wd4100 /D_CRT_SECURE_NO_WARNINGS /DWIN32_LEAN_AND_MEAN /DNOMINMAX /LD "$SrcFile" /Fe:"$OutDll" /Fo:"$BuildDir\\" /link /IMPLIB:"$OutLib" d3d11.lib dxgi.lib d3dcompiler.lib mfplat.lib mfreadwrite.lib mfuuid.lib ole32.lib
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++20 /O2 /EHsc /W4 /wd4100 /D_CRT_SECURE_NO_WARNINGS /DWIN32_LEAN_AND_MEAN /DNOMINMAX "$TestFile" "$OutLib" /Fe:"$OutTest" /Fo:"$BuildDir\\" /link d3d11.lib
if errorlevel 1 exit /b 1
"@

Set-Content -Path $CmdPath -Value $cmd -Encoding ASCII
& cmd.exe /c "`"$CmdPath`""
if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] hvr_dxva_player.dll 编译失败！" -ForegroundColor Red
    exit 1
}

Copy-Item -Path $OutDll -Destination (Join-Path $PluginDir "hvr_dxva_player.dll") -Force
Write-Host "[SUCCESS] 8K 零拷贝硬件视频解码器 DLL 已编译并部署：$PluginDir\hvr_dxva_player.dll" -ForegroundColor Green

if ($RunTests) {
    Write-Host "=== Running Live Cross-Device 8K 10-bit HEVC Zero-Copy Test ===" -ForegroundColor Cyan
    & $OutTest
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
