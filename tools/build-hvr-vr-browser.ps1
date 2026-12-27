<#
.SYNOPSIS
    Builds native/hvr-vr-browser/build/hvr_vr_browser.dll (Native Embedded WebView2 + WGC 60fps VR Browser)
    and deploys it into apps/vr-home/Assets/_App/Plugins/x86_64/hvr_vr_browser.dll.
#>
[CmdletBinding()]
param(
    [switch]$RunTests
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$BrRoot        = Join-Path $WorkspaceRoot "native\hvr-vr-browser"
$BuildDir      = Join-Path $BrRoot "build"
$Wv2Inc        = Join-Path $BrRoot "third_party\webview2\build\native\include"
$Wv2Lib        = Join-Path $BrRoot "third_party\webview2\build\native\x64\WebView2LoaderStatic.lib"
$PluginDir     = Join-Path $WorkspaceRoot "apps\vr-home\Assets\_App\Plugins\x86_64"

if (-not (Test-Path (Join-Path $Wv2Inc "WebView2.h")) -or -not (Test-Path $Wv2Lib)) {
    Write-Host "[ERROR] 未找到 WebView2 SDK ($Wv2Inc / $Wv2Lib)。" -ForegroundColor Red
    exit 1
}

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

$SrcFile  = Join-Path $BrRoot "src\hvr_vr_browser.cpp"
$TestFile = Join-Path $BrRoot "tests\hvr_vr_browser_test.cpp"
$OutDll   = Join-Path $BuildDir "hvr_vr_browser.dll"
$OutLib   = Join-Path $BuildDir "hvr_vr_browser.lib"
$OutTest  = Join-Path $BuildDir "hvr-vr-browser-test.exe"
$CmdPath  = Join-Path $BuildDir "_compile_browser.cmd"

$cmd = @"
@echo off
call "$VcVars" >nul
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++20 /O2 /EHsc /W4 /wd4100 /D_CRT_SECURE_NO_WARNINGS /DWIN32_LEAN_AND_MEAN /DNOMINMAX /I"$Wv2Inc" /LD "$SrcFile" /Fe:"$OutDll" /Fo:"$BuildDir\\" /link /IMPLIB:"$OutLib" "$Wv2Lib" d3d11.lib dxgi.lib dcomp.lib dwmapi.lib user32.lib gdi32.lib ole32.lib shell32.lib runtimeobject.lib shlwapi.lib version.lib advapi32.lib
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++20 /O2 /EHsc /W4 /wd4100 /D_CRT_SECURE_NO_WARNINGS /DWIN32_LEAN_AND_MEAN /DNOMINMAX "$TestFile" "$OutLib" /Fe:"$OutTest" /Fo:"$BuildDir\\" /link d3d11.lib dxgi.lib
if errorlevel 1 exit /b 1
"@

Set-Content -Path $CmdPath -Value $cmd -Encoding ASCII
& cmd.exe /c "`"$CmdPath`""
if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] hvr_vr_browser.dll 编译失败！" -ForegroundColor Red
    exit 1
}

Copy-Item -Path $OutDll -Destination (Join-Path $PluginDir "hvr_vr_browser.dll") -Force
Write-Host "[SUCCESS] 内置 WebView2 VR 浏览器 DLL 已编译并部署：$PluginDir\hvr_vr_browser.dll" -ForegroundColor Green

if ($RunTests) {
    Write-Host "=== Running Embedded WebView2 Live Bilibili Render Test ===" -ForegroundColor Cyan
    & $OutTest
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
