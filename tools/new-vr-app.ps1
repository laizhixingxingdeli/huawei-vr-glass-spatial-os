<#
.SYNOPSIS
    Scaffold a new Huawei VR Glass (PCVR) Unity application inside apps/<Name>.

.DESCRIPTION
    Clones templates/unity-pcvr-app into apps/<Name>, generates isolated C# namespace
    and Assembly Definition (.asmdef) pre-wired to shared local UPM packages:
      - com.hvrglass.core
      - com.hvrglass.input
      - com.hvrglass.ui
      - com.hvrglass.toolkit

.EXAMPLE
    .\tools\new-vr-app.ps1 -Name "vr-cinema" -DisplayName "HVR Cinema Player"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidatePattern('^[a-zA-Z][a-zA-Z0-9_-]{1,40}$')]
    [string]$Name,

    [Parameter(Mandatory = $false)]
    [string]$DisplayName = "",

    [Parameter(Mandatory = $false)]
    [switch]$Force
)

$ErrorActionPreference = "Stop"

$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$TemplateDir   = Join-Path $WorkspaceRoot "templates\unity-pcvr-app"
$AppsDir       = Join-Path $WorkspaceRoot "apps"
$AppSlug       = $Name.ToLowerInvariant()
$TargetDir     = Join-Path $AppsDir $AppSlug

if (-not (Test-Path $TemplateDir)) {
    throw "Template directory not found: $TemplateDir"
}

if ((Test-Path $TargetDir) -and (-not $Force)) {
    throw "App '$AppSlug' already exists at '$TargetDir'. Pass -Force to overwrite template files."
}

# Convert slug (e.g. "vr-cinema_pro") -> PascalCase C# identifier ("VrCinemaPro")
$Parts = $AppSlug -split '[-_]+' | Where-Object { $_.Length -gt 0 }
$PascalParts = foreach ($part in $Parts) {
    if ($part.Length -eq 1) {
        $part.ToUpperInvariant()
    } else {
        $part.Substring(0, 1).ToUpperInvariant() + $part.Substring(1)
    }
}
$PascalName   = ($PascalParts -join '')
$AppNamespace = "HvrApps.$PascalName"
$AppAssembly  = "HvrApps.$PascalName"

if ([string]::IsNullOrWhiteSpace($DisplayName)) {
    $DisplayName = $PascalName
}

$CreatedAt = (Get-Date).ToString("yyyy-MM-dd HH:mm")
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# Create Unity folder skeleton
$DirsToCreate = @(
    $TargetDir,
    (Join-Path $TargetDir "Assets\_App\Config"),
    (Join-Path $TargetDir "Assets\_App\Materials"),
    (Join-Path $TargetDir "Assets\_App\Prefabs"),
    (Join-Path $TargetDir "Assets\_App\Scenes"),
    (Join-Path $TargetDir "Assets\_App\Scripts"),
    (Join-Path $TargetDir "Assets\_App\UI"),
    (Join-Path $TargetDir "Packages"),
    (Join-Path $TargetDir "ProjectSettings")
)

foreach ($dir in $DirsToCreate) {
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

function Render-TemplateFile {
    param(
        [string]$SourcePath,
        [string]$DestPath
    )
    $raw = [System.IO.File]::ReadAllText($SourcePath, $Utf8NoBom)
    $rendered = $raw.
        Replace("__APP_SLUG__", $AppSlug).
        Replace("__APP_NAMESPACE__", $AppNamespace).
        Replace("__APP_ASSEMBLY__", $AppAssembly).
        Replace("__APP_DISPLAY_NAME__", $DisplayName).
        Replace("__CREATED_AT__", $CreatedAt)
    [System.IO.File]::WriteAllText($DestPath, $rendered, $Utf8NoBom)
}

# 1. Copy Packages/manifest.json
Copy-Item -Force `
    -Path (Join-Path $TemplateDir "Packages\manifest.json") `
    -Destination (Join-Path $TargetDir "Packages\manifest.json")

# 2. Render Assembly Definition, starter AppController, and project README
Render-TemplateFile `
    -SourcePath (Join-Path $TemplateDir "Assets\_App\App.Runtime.asmdef.tpl") `
    -DestPath   (Join-Path $TargetDir "Assets\_App\$AppAssembly.Runtime.asmdef")

Render-TemplateFile `
    -SourcePath (Join-Path $TemplateDir "Assets\_App\Scripts\AppController.cs.tpl") `
    -DestPath   (Join-Path $TargetDir "Assets\_App\Scripts\AppController.cs")

Render-TemplateFile `
    -SourcePath (Join-Path $TemplateDir "README.md.tpl") `
    -DestPath   (Join-Path $TargetDir "README.md")

# 3. Write app metadata manifest for workspace management tools
$MetaObj = [ordered]@{
    slug        = $AppSlug
    displayName = $DisplayName
    namespace   = $AppNamespace
    assembly    = "$AppAssembly.Runtime"
    target      = "Huawei VR Glass (PCVR / Windows x64 / OpenXR 3DoF+6DoF)"
    createdAt   = $CreatedAt
}
$MetaJson = $MetaObj | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText((Join-Path $TargetDir "hvr-app.json"), $MetaJson, $Utf8NoBom)

Write-Host ""
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " [HVR Glass] Successfully scaffolded new VR project!" -ForegroundColor Green
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  App Slug     : $AppSlug"
Write-Host "  Display Name : $DisplayName"
Write-Host "  C# Namespace : $AppNamespace"
Write-Host "  Project Path : $TargetDir"
Write-Host ""
Write-Host "Next steps:" -ForegroundColor Yellow
Write-Host "  1. Open Unity Hub -> Add project from disk -> select '$TargetDir'"
Write-Host "  2. In Unity menu bar, click 'HVR Glass' -> Run steps 1, 2, 3"
Write-Host "  3. Press Play to test immediately with Desktop Simulator or Huawei VR Glass!"
Write-Host ""
