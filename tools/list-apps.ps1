<#
.SYNOPSIS
    Lists all Huawei VR Glass software projects created under apps/.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
$AppsDir       = Join-Path $WorkspaceRoot "apps"

if (-not (Test-Path $AppsDir)) {
    Write-Host "No apps/ directory found." -ForegroundColor Yellow
    exit 0
}

$AppFolders = Get-ChildItem -Path $AppsDir -Directory | Sort-Object Name
if ($AppFolders.Count -eq 0) {
    Write-Host "No VR apps created yet. Run .\tools\new-vr-app.ps1 -Name <app-name> to start one." -ForegroundColor Yellow
    exit 0
}

$Rows = foreach ($folder in $AppFolders) {
    $metaFile = Join-Path $folder.FullName "hvr-app.json"
    $manifestFile = Join-Path $folder.FullName "Packages\manifest.json"
    $displayName = $folder.Name
    $ns = "-"
    $createdAt = $folder.CreationTime.ToString("yyyy-MM-dd HH:mm")

    if (Test-Path $metaFile) {
        $meta = Get-Content $metaFile -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($meta.displayName) { $displayName = $meta.displayName }
        if ($meta.namespace)   { $ns = $meta.namespace }
        if ($meta.createdAt)   { $createdAt = $meta.createdAt }
    }

    [PSCustomObject]@{
        Slug         = $folder.Name
        DisplayName  = $displayName
        Namespace    = $ns
        UnityReady   = (Test-Path $manifestFile)
        CreatedAt    = $createdAt
        Path         = $folder.FullName
    }
}

$Rows | Format-Table -AutoSize
