<#
.SYNOPSIS
    Builds the 100% self-owned HUAWEI VR Glass native driver & OpenXR 1.0 runtime
    (hvr_openxr_runtime.dll, hvr-hw-probe.exe, hvr-runtime-tests.exe) using MSVC x64.
    Zero SteamVR and zero Huawei PCVR Assistant dependencies.
#>
[CmdletBinding()]
param(
    [switch]$RunTests
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$RuntimeRoot   = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime"
$BuildDir      = Join-Path $RuntimeRoot "build"
$ObjDir        = Join-Path $BuildDir "obj"

function Find-VcVars64 {
    $candidates = @(
        "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat",
        "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat",
        "C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat",
        "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat",
        "C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    return $null
}

$VcVars = Find-VcVars64
if (-not $VcVars) {
    Write-Host "[ERROR] 未找到 Visual Studio 2022/2019 x64 编译环境 (vcvars64.bat)。" -ForegroundColor Red
    exit 1
}

New-Item -ItemType Directory -Force -Path $BuildDir, $ObjDir | Out-Null

$IncOpenXr = Join-Path $RuntimeRoot "third_party\openxr\include"
$IncPublic = Join-Path $RuntimeRoot "include"
$DefFile   = Join-Path $RuntimeRoot "src\openxr\hvr_openxr_exports.def"

$CoreSources = @(
    "src\core\hvr_logger.cpp",
    "src\core\hvr_config.cpp",
    "src\hardware\hvr_hid_transport.cpp",
    "src\hardware\hvr_uvc_camera.cpp",
    "src\hardware\hvr_slam_plugin.cpp",
    "src\hardware\hvr_factory_calibration.cpp",
    "src\hardware\hvr_stereo_vio.cpp",
    "src\hardware\hvr_controller_pnp_eskf.cpp",
    "src\hardware\hvr_controller_tracker.cpp",
    "src\hardware\hvr_cv10_buttons.cpp",
    "src\hardware\hvr_recenter_handoff.cpp",
    "src\hardware\hvr_imu_tracker.cpp",
    "src\compositor\hvr_display_discovery.cpp",
    "src\compositor\hvr_d3d11_compositor_shaders.cpp",
    "src\compositor\hvr_d3d11_compositor_output.cpp",
    "src\compositor\hvr_d3d11_compositor.cpp"
) | ForEach-Object { Join-Path $RuntimeRoot $_ }

$RuntimeSources = @(
    "src\openxr\hvr_openxr_runtime.cpp",
    "src\openxr\hvr_openxr_session.cpp",
    "src\openxr\hvr_openxr_actions.cpp"
) | ForEach-Object { Join-Path $RuntimeRoot $_ }
$RuntimeSrcArgs = ($RuntimeSources | ForEach-Object { "`"$_`"" }) -join " "
$ProbeSrc   = Join-Path $RuntimeRoot "tools\hvr_hw_probe.cpp"
$TestSrc    = Join-Path $RuntimeRoot "tests\hvr_runtime_tests.cpp"

$OutDll   = Join-Path $BuildDir "hvr_openxr_runtime.dll"
$OutProbe = Join-Path $BuildDir "hvr-hw-probe.exe"
$OutTests = Join-Path $BuildDir "hvr-runtime-tests.exe"
$OutJson  = Join-Path $BuildDir "hvr_openxr_runtime.json"

$CoreObjs = ($CoreSources | ForEach-Object {
    Join-Path $ObjDir (([System.IO.Path]::GetFileNameWithoutExtension($_)) + ".obj")
})

$Libs = "d3d11.lib dxgi.lib d3dcompiler.lib hid.lib setupapi.lib mf.lib mfplat.lib mfreadwrite.lib mfuuid.lib strmiids.lib ws2_32.lib user32.lib gdi32.lib ole32.lib oleaut32.lib winmm.lib avrt.lib"
$CommonFlags = "/nologo /utf-8 /std:c++20 /O2 /Ob3 /Oi /Ot /GL /arch:AVX2 /fp:fast /Gy /Gw /EHsc /W4 /wd4100 /wd4201 /wd4324 /D_CRT_SECURE_NO_WARNINGS /DWIN32_LEAN_AND_MEAN /DNOMINMAX /I`"$IncOpenXr`" /I`"$IncPublic`""
$LinkPerfFlags = "/LTCG /OPT:REF /OPT:ICF"

$BuildCmdPath = Join-Path $BuildDir "_compile_msvc.cmd"
$CoreSrcArgs = ($CoreSources | ForEach-Object { "`"$_`"" }) -join " "
$CoreObjArgs = ($CoreObjs | ForEach-Object { "`"$_`"" }) -join " "

$cmdContent = @"
@echo off
chcp 65001 >nul
call "$VcVars" >nul
if errorlevel 1 exit /b 1

echo [1/4] Compiling core driver and compositor objects (AVX2 + FMA + LTCG)...
cl.exe $CommonFlags /MP /c /Fo"$ObjDir\\" $CoreSrcArgs
if errorlevel 1 exit /b 1

echo [2/4] Linking hvr_openxr_runtime.dll...
cl.exe $CommonFlags /MP /LD $RuntimeSrcArgs $CoreObjArgs /Fo"$ObjDir\\" /Fe"$OutDll" /link $LinkPerfFlags /DEF:"$DefFile" $Libs
if errorlevel 1 exit /b 1

echo [3/4] Building hvr-hw-probe.exe...
cl.exe $CommonFlags "$ProbeSrc" $CoreObjArgs /Fo"$ObjDir\\" /Fe"$OutProbe" /link $LinkPerfFlags $Libs
if errorlevel 1 exit /b 1

echo [4/4] Building hvr-runtime-tests.exe...
cl.exe $CommonFlags "$TestSrc" $CoreObjArgs /Fo"$ObjDir\\" /Fe"$OutTests" /link $LinkPerfFlags $Libs
if errorlevel 1 exit /b 1

echo [DONE] All targets compiled successfully.
"@

[System.IO.File]::WriteAllText($BuildCmdPath, $cmdContent, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [HVR Native Driver] 开始编译自研 OpenXR 运行时与硬件工具" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

# Gracefully move aside locked DLL if a live VR app currently has hvr_openxr_runtime.dll loaded in memory
Get-ChildItem -Path $BuildDir -Filter "hvr_openxr_runtime.dll.old*" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item -Path $_.FullName -Force -ErrorAction SilentlyContinue
}
if (Test-Path $OutDll) {
    try {
        $fs = [System.IO.File]::Open($OutDll, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        $fs.Close()
    } catch {
        $staleName = "$OutDll.old.$([DateTime]::UtcNow.Ticks)"
        Move-Item -Path $OutDll -Destination $staleName -Force
    }
}

& cmd.exe /c "`"$BuildCmdPath`""
if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] MSVC 编译失败 (ExitCode=$LASTEXITCODE)" -ForegroundColor Red
    exit $LASTEXITCODE
}

# Write Khronos OpenXR Runtime JSON manifest
$escapedDll = $OutDll.Replace('\', '\\')
$jsonManifest = @"
{
  "file_format_version": "1.0.0",
  "runtime": {
    "name": "HvrGlass Direct OpenXR Runtime",
    "library_path": "$escapedDll"
  }
}
"@
[System.IO.File]::WriteAllText($OutJson, $jsonManifest, (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "[SUCCESS] 自研驱动与 OpenXR 运行时构建完成：" -ForegroundColor Green
Write-Host "  Runtime DLL : $OutDll"
Write-Host "  Runtime JSON: $OutJson"
Write-Host "  HW Probe    : $OutProbe"
Write-Host "  Test Suite  : $OutTests"

if ($RunTests) {
    Write-Host ""
    Write-Host "=== Running C++ & OpenXR Loader Integration Tests ===" -ForegroundColor Cyan
    & $OutTests $OutJson
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}
