<#
.SYNOPSIS
    Validates Huawei VR Glass workspace integrity, UPM packages, build freshness (STALE detection),
    self-owned OpenXR runtime readiness, hardware USB/DP status, voice daemon health, and residual processes.

.PARAMETER Strict
    Exit with code 1 if any core binary (runtime DLL, vr-home.exe, vr-player.exe) is MISSING or STALE.
#>
[CmdletBinding()]
param(
    [switch]$Strict
)

$ErrorActionPreference = "Stop"
$WorkspaceRoot = Split-Path -Parent $PSScriptRoot

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " Huawei VR Glass Spatial OS Doctor" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

# 1. Shared UPM Packages & Template Integrity
Write-Host ""
Write-Host "[1/4] Workspace & Shared UPM Packages:" -ForegroundColor Yellow
$ExpectedPackages = @(
    "com.hvrglass.core",
    "com.hvrglass.input",
    "com.hvrglass.ui",
    "com.hvrglass.player",
    "com.hvrglass.toolkit"
)

$AllPackagesOk = $true
foreach ($pkg in $ExpectedPackages) {
    $pkgJsonPath = Join-Path $WorkspaceRoot "packages\$pkg\package.json"
    if (Test-Path $pkgJsonPath) {
        $json = Get-Content $pkgJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Write-Host ("  [OK]      Shared Package : {0} (v{1})" -f $json.name, $json.version) -ForegroundColor Green
    } else {
        Write-Host ("  [MISSING] Shared Package : {0}" -f $pkg) -ForegroundColor Red
        $AllPackagesOk = $false
    }
}

$TemplateManifest = Join-Path $WorkspaceRoot "templates\unity-pcvr-app\Packages\manifest.json"
if (Test-Path $TemplateManifest) {
    Write-Host "  [OK]      App Template   : templates/unity-pcvr-app" -ForegroundColor Green
} else {
    Write-Host "  [MISSING] App Template   : templates/unity-pcvr-app" -ForegroundColor Red
    $AllPackagesOk = $false
}

$AppsDir = Join-Path $WorkspaceRoot "apps"
$AppCount = if (Test-Path $AppsDir) { (Get-ChildItem -Path $AppsDir -Directory).Count } else { 0 }
Write-Host ("  [OK]      Apps Directory : {0} project(s) under apps/" -f $AppCount) -ForegroundColor Green

# Helper: latest source write time across directories
function Get-LatestSourceTime {
    param(
        [string[]]$Dirs,
        [string[]]$Extensions
    )
    $latest = [datetime]::MinValue
    foreach ($rel in $Dirs) {
        $full = Join-Path $WorkspaceRoot $rel
        if (-not (Test-Path $full)) { continue }
        $files = Get-ChildItem -Path $full -Recurse -File -Include $Extensions -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '\\(Library|Temp|Obj|Build|Builds|Logs|build|third_party|\.asr-venv|\.piano-venv|__pycache__)\\' }
        foreach ($f in $files) {
            if ($f.LastWriteTime -gt $latest) {
                $latest = $f.LastWriteTime
            }
        }
    }
    return $latest
}

# 2. Build Freshness (STALE BUILD guard)
Write-Host ""
Write-Host "[2/4] Build Freshness (Anti-Stale Proof Guard):" -ForegroundColor Yellow

$BuildTargets = @(
    @{
        Name     = "OpenXR Runtime"
        Binary   = "native\hvr-openxr-runtime\build\hvr_openxr_runtime.dll"
        SrcDirs  = @("native\hvr-openxr-runtime\src", "native\hvr-openxr-runtime\include")
        Exts     = @("*.cpp", "*.h", "*.hpp", "*.hlsl")
        Core     = $true
        FixHint  = ".\tools\build-hvr-runtime.ps1 -RunTests"
    },
    @{
        Name     = "VR Browser DLL"
        Binary   = "native\hvr-vr-browser\build\hvr_vr_browser.dll"
        Fallback = "apps\vr-home\Assets\Plugins\x86_64\hvr_vr_browser.dll"
        SrcDirs  = @("native\hvr-vr-browser\src", "native\hvr-vr-browser\include")
        Exts     = @("*.cpp", "*.h")
        Core     = $false
        FixHint  = ".\tools\build-hvr-vr-browser.ps1"
    },
    @{
        Name     = "Desktop Cap DLL"
        Binary   = "native\hvr-desktop-capture\build\hvr_desktop_capture.dll"
        Fallback = "apps\vr-home\Assets\Plugins\x86_64\hvr_desktop_capture.dll"
        SrcDirs  = @("native\hvr-desktop-capture\src", "native\hvr-desktop-capture\include")
        Exts     = @("*.cpp", "*.h", "*.hlsl")
        Core     = $false
        FixHint  = ".\tools\build-hvr-desktop-capture.ps1"
    },
    @{
        Name     = "8K Decoder DLL"
        Binary   = "native\hvr-video-decoder\build\hvr_dxva_player.dll"
        Fallback = "packages\com.hvrglass.player\Plugins\x86_64\hvr_dxva_player.dll"
        SrcDirs  = @("native\hvr-video-decoder\src", "native\hvr-video-decoder\include")
        Exts     = @("*.cpp", "*.h")
        Core     = $false
        FixHint  = ".\tools\build-hvr-video-decoder.ps1"
    },
    @{
        Name     = "Raw Mouse DLL"
        Binary   = "native\hvr-raw-mouse\build\hvr_raw_mouse.dll"
        Fallback = "packages\com.hvrglass.input\Runtime\Plugins\x86_64\hvr_raw_mouse.dll"
        SrcDirs  = @("native\hvr-raw-mouse\src", "native\hvr-raw-mouse\include")
        Exts     = @("*.cpp", "*.h")
        Core     = $false
        FixHint  = ".\tools\build-hvr-raw-mouse.ps1"
    },
    @{
        Name     = "vr-home.exe"
        Binary   = "builds\vr-home\vr-home.exe"
        StampGlob= "builds\vr-home\vr-home_Data\Managed\Hvr*.dll"
        SrcDirs  = @("apps\vr-home\Assets\_App\Scripts", "packages\com.hvrglass.core\Runtime", "packages\com.hvrglass.input\Runtime", "packages\com.hvrglass.ui\Runtime", "packages\com.hvrglass.player\Runtime")
        Exts     = @("*.cs", "*.shader", "*.cginc")
        Core     = $true
        FixHint  = ".\tools\build-vr-home.ps1 -RunSelfTest"
    },
    @{
        Name     = "vr-player.exe"
        Binary   = "builds\vr-player\vr-player.exe"
        StampGlob= "builds\vr-player\vr-player_Data\Managed\Hvr*.dll"
        SrcDirs  = @("apps\vr-player\Assets\_App\Scripts", "packages\com.hvrglass.core\Runtime", "packages\com.hvrglass.input\Runtime", "packages\com.hvrglass.ui\Runtime", "packages\com.hvrglass.player\Runtime")
        Exts     = @("*.cs", "*.shader", "*.cginc")
        Core     = $true
        FixHint  = ".\tools\build-vr-player.ps1 -RunSelfTest"
    }
)

$StaleOrMissingCore = $false
foreach ($t in $BuildTargets) {
    $binPath = Join-Path $WorkspaceRoot $t.Binary
    if ((-not (Test-Path $binPath)) -and $t.Fallback) {
        $fb = Join-Path $WorkspaceRoot $t.Fallback
        if (Test-Path $fb) { $binPath = $fb }
    }

    if (-not (Test-Path $binPath)) {
        $color = if ($t.Core) { "Red" } else { "Yellow" }
        Write-Host ("  [MISSING] {0,-15}: {1}  (build: {2})" -f $t.Name, $t.Binary, $t.FixHint) -ForegroundColor $color
        if ($t.Core) { $StaleOrMissingCore = $true }
        continue
    }

    $builtAt = (Get-Item $binPath).LastWriteTime
    if ($t.StampGlob) {
        $managedItems = Get-ChildItem -Path (Join-Path $WorkspaceRoot $t.StampGlob) -File -ErrorAction SilentlyContinue
        foreach ($mi in $managedItems) {
            if ($mi.LastWriteTime -gt $builtAt) { $builtAt = $mi.LastWriteTime }
        }
    }
    $latestSrc = Get-LatestSourceTime -Dirs $t.SrcDirs -Extensions $t.Exts
    # Allow 2s filesystem timestamp slack
    if ($latestSrc -gt $builtAt.AddSeconds(2)) {
        Write-Host ("  [STALE]   {0,-15}: built {1}, newest source {2} -> rebuild: {3}" -f `
            $t.Name, $builtAt.ToString("MM-dd HH:mm:ss"), $latestSrc.ToString("MM-dd HH:mm:ss"), $t.FixHint) -ForegroundColor Yellow
        if ($t.Core) { $StaleOrMissingCore = $true }
    } else {
        Write-Host ("  [FRESH]   {0,-15}: built {1}" -f $t.Name, $builtAt.ToString("yyyy-MM-dd HH:mm:ss")) -ForegroundColor Green
    }
}

# 3. OpenXR Runtime Manifest, Hardware USB/DP & Voice Daemon
Write-Host ""
Write-Host "[3/4] OpenXR Runtime, HMD Hardware & Voice Daemon:" -ForegroundColor Yellow

$RuntimeJson = Join-Path $WorkspaceRoot "native\hvr-openxr-runtime\build\hvr_openxr_runtime.json"
if (Test-Path $RuntimeJson) {
    Write-Host "  [OK]      Self-Owned XR  : $RuntimeJson (bound per-process via XR_RUNTIME_JSON)" -ForegroundColor Green
} else {
    Write-Host "  [MISSING] Self-Owned XR  : hvr_openxr_runtime.json not built yet" -ForegroundColor Red
}

try {
    $sysXr = (Get-ItemProperty -Path "HKLM:\SOFTWARE\Khronos\OpenXR\1" -Name "ActiveRuntime" -ErrorAction SilentlyContinue).ActiveRuntime
    if ($sysXr) {
        Write-Host "  [INFO]    System OpenXR  : $sysXr (untouched; HVR launchers override locally)" -ForegroundColor Gray
    }
} catch {}

try {
    $pnp = Get-CimInstance Win32_PnPEntity -Filter "PNPDeviceID LIKE '%VID_12D1%' OR PNPDeviceID LIKE '%HWV0003%'" -ErrorAction Stop
    $hasCv10Hid  = [bool]($pnp | Where-Object { $_.PNPDeviceID -match 'VID_12D1&PID_(107E|1092)' })
    $hasCg012    = [bool]($pnp | Where-Object { $_.PNPDeviceID -match 'VID_12D1&PID_3A09' })
    $hasCv10Disp = [bool]($pnp | Where-Object { $_.PNPDeviceID -match 'HWV0003' })

    if ($hasCv10Disp -or $hasCv10Hid) {
        Write-Host ("  [ONLINE]  CV10 Headset   : Display(HWV0003)={0}, HID={1}" -f $hasCv10Disp, $hasCv10Hid) -ForegroundColor Green
    } else {
        Write-Host "  [OFFLINE] CV10 Headset   : Not plugged in (use -CompositorMode preview for headless/desktop verification)" -ForegroundColor Gray
    }

    if ($hasCg012) {
        Write-Host "  [ONLINE]  Par-CG012 6DoF : Stereo UVC/HID kit detected (6DoF + Passthrough + IR Controllers available)" -ForegroundColor Green
    } else {
        Write-Host "  [OFFLINE] Par-CG012 6DoF : Not attached (6DoF VIO / Passthrough / 6DoF Controllers unavailable)" -ForegroundColor Gray
    }
} catch {
    Write-Host "  [INFO]    PnP Hardware   : Unable to query Win32_PnPEntity ($($_.Exception.Message))" -ForegroundColor Gray
}

$AsrVenvPy = Join-Path $PSScriptRoot ".asr-venv\Scripts\python.exe"
$VoiceOk = $false
try {
    $health = Invoke-RestMethod -Uri "http://127.0.0.1:17890/health" -TimeoutSec 1 -ErrorAction Stop
    if ($health.ok) {
        $VoiceOk = $true
        Write-Host ("  [ONLINE]  Voice Daemon   : http://127.0.0.1:17890 (full_duplex_ws={0})" -f [bool]$health.full_duplex_ws) -ForegroundColor Green
    }
} catch {}
if (-not $VoiceOk) {
    $venvStatus = if (Test-Path $AsrVenvPy) { ".asr-venv ready" } else { ".asr-venv missing" }
    Write-Host ("  [IDLE]    Voice Daemon   : Not running ({0}; auto-starts on launch)" -f $venvStatus) -ForegroundColor Gray
}

# 4. Toolchain & Running / Residual Processes
Write-Host ""
Write-Host "[4/4] Toolchain & Running Processes:" -ForegroundColor Yellow

$UnityEditors = Get-ChildItem "C:\Program Files\Unity\Hub\Editor" -Directory -ErrorAction SilentlyContinue |
    ForEach-Object { Join-Path $_.FullName "Editor\Unity.exe" } |
    Where-Object { Test-Path $_ }
if ($UnityEditors) {
    Write-Host ("  [FOUND]   Unity Editor   : {0}" -f ($UnityEditors | Select-Object -First 1)) -ForegroundColor Green
} else {
    Write-Host "  [INFO]    Unity Editor   : Not detected under C:\Program Files\Unity\Hub\Editor" -ForegroundColor Gray
}

$RunningProcs = Get-Process -Name "vr-home", "vr-player", "Unity" -ErrorAction SilentlyContinue
if ($RunningProcs) {
    foreach ($p in $RunningProcs) {
        Write-Host ("  [RUNNING] Process        : {0} (PID={1}, Title='{2}')" -f $p.ProcessName, $p.Id, $p.MainWindowTitle) -ForegroundColor Cyan
    }
} else {
    Write-Host "  [CLEAN]   App Processes  : No running vr-home / vr-player / Unity processes" -ForegroundColor Green
}

Write-Host ""
if (-not $AllPackagesOk) {
    Write-Error "Workspace integrity check failed!"
    exit 1
}
if ($Strict -and $StaleOrMissingCore) {
    Write-Host "[FAIL] Strict doctor failed: one or more core binaries are MISSING or STALE. Rebuild before verifying!" -ForegroundColor Red
    exit 1
}

if ($StaleOrMissingCore) {
    Write-Host "Doctor finished with STALE/MISSING build warnings (rebuild affected targets before running verification)." -ForegroundColor Yellow
} else {
    Write-Host "Workspace & builds are fresh and ready!" -ForegroundColor Green
}
