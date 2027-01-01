param(
    [string]$Source = "auto",
    [int]$Octaves = 2,
    [switch]$Mirror,
    [switch]$Flip180,
    [switch]$NoAudio
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$VenvPython = Join-Path $PSScriptRoot ".piano-venv\Scripts\python.exe"
$ScriptPath = Join-Path $PSScriptRoot "vr-piano-tracker\vr_piano_cam.py"

if (-not (Test-Path $VenvPython)) {
    throw "Missing piano venv at $VenvPython. Run uv venv + pip install first."
}

$argsList = @($ScriptPath, "--source", $Source, "--octaves", "$Octaves")
if ($Mirror) { $argsList += "--mirror" }
if ($Flip180) { $argsList += "--flip180" }
if ($NoAudio) { $argsList += "--no-audio" }

Write-Host "Launching VR Piano Stage 1 Tracker (Source=$Source, Octaves=$Octaves)..." -ForegroundColor Cyan
& $VenvPython @argsList
