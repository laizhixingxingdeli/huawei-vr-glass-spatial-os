<#
.SYNOPSIS
    Validates Huawei VR Glass workspace integrity, UPM packages, templates, and local PCVR environment.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$WorkspaceRoot = Split-Path -Parent $PSScriptRoot

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " Huawei VR Glass PCVR Workspace Doctor" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

$ExpectedPackages = @(
    "com.hvrglass.core",
    "com.hvrglass.input",
    "com.hvrglass.ui",
    "com.hvrglass.toolkit"
)

$AllPackagesOk = $true
foreach ($pkg in $ExpectedPackages) {
    $pkgJsonPath = Join-Path $WorkspaceRoot "packages\$pkg\package.json"
    if (Test-Path $pkgJsonPath) {
        $json = Get-Content $pkgJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Write-Host ("  [OK] Shared Package : {0} (v{1})" -f $json.name, $json.version) -ForegroundColor Green
    } else {
        Write-Host ("  [MISSING] Shared Package : {0}" -f $pkg) -ForegroundColor Red
        $AllPackagesOk = $false
    }
}

$TemplateManifest = Join-Path $WorkspaceRoot "templates\unity-pcvr-app\Packages\manifest.json"
if (Test-Path $TemplateManifest) {
    Write-Host "  [OK] Project Template : templates/unity-pcvr-app" -ForegroundColor Green
} else {
    Write-Host "  [MISSING] Project Template : templates/unity-pcvr-app" -ForegroundColor Red
    $AllPackagesOk = $false
}

$AppsDir = Join-Path $WorkspaceRoot "apps"
$AppCount = 0
if (Test-Path $AppsDir) {
    $AppCount = (Get-ChildItem -Path $AppsDir -Directory).Count
}
Write-Host ("  [OK] Apps Directory   : {0} project(s) under apps/" -f $AppCount) -ForegroundColor Green

Write-Host ""
Write-Host "Host PCVR Toolchain Hints (Optional checks):" -ForegroundColor Yellow

$UnityHubCandidates = @(
    "C:\Program Files\Unity Hub\Unity Hub.exe",
    "$env:LOCALAPPDATA\Programs\Unity Hub\Unity Hub.exe",
    "$env:LOCALAPPDATA\Microsoft\WindowsApps\unityhub.exe"
)
$FoundUnityHub = $UnityHubCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($FoundUnityHub) {
    Write-Host "  [FOUND] Unity Hub     : $FoundUnityHub" -ForegroundColor Green
} else {
    Write-Host "  [INFO]  Unity Hub     : Not detected in default C:\ paths (install Unity Hub + Unity 2022.3 LTS or Unity 6 LTS if not installed on another drive)." -ForegroundColor Gray
}

$UnityEditors = Get-ChildItem "C:\Program Files\Unity\Hub\Editor" -Directory -ErrorAction SilentlyContinue |
    ForEach-Object { Join-Path $_.FullName "Editor\Unity.exe" } |
    Where-Object { Test-Path $_ }
if ($UnityEditors) {
    Write-Host ("  [FOUND] Unity Editor  : {0}" -f ($UnityEditors | Select-Object -First 1)) -ForegroundColor Green
}

$SteamVrCandidates = @(
    "C:\Program Files (x86)\Steam\steamapps\common\SteamVR",
    "D:\SteamLibrary\steamapps\common\SteamVR",
    "D:\Steam\steamapps\common\SteamVR"
)
$FoundSteamVr = $SteamVrCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($FoundSteamVr) {
    Write-Host "  [FOUND] SteamVR       : $FoundSteamVr" -ForegroundColor Green
} else {
    Write-Host "  [INFO]  SteamVR       : Not detected in common paths (install SteamVR & HUAWEI PCVR Assistant before headset testing; Desktop Simulator works immediately without them)." -ForegroundColor Gray
}

Write-Host ""
if (-not $AllPackagesOk) {
    Write-Error "Workspace integrity check failed!"
    exit 1
}

Write-Host "Workspace framework is healthy and ready for new VR projects!" -ForegroundColor Green
