#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Packs all AeroDB library projects into NuGet packages.
.DESCRIPTION
    Builds all library projects in Release mode and produces .nupkg files
    in the build/nupkgs/ directory.
.PARAMETER VersionPrefix
    Override the version prefix (e.g. "1.2.0"). When set, overrides the
    VersionPrefix in Directory.Build.props. Used by the release workflow
    to set the version from the git tag.
.PARAMETER VersionSuffix
    Optional SemVer 2.0 suffix (e.g. "alpha.1", "rc.1", "preview").
    When set, packages are versioned as <base-version>-<suffix>.
    Default: "alpha" (produces 0.0.6-alpha).
    Ignored when -Stable is used.
.PARAMETER Stable
    Produces stable (release) packages with no suffix.
    Overrides both -VersionSuffix and the default VersionSuffix in
    Directory.Build.props, producing e.g. 0.0.6 instead of 0.0.6-alpha.
.PARAMETER OutputDir
    Output directory for nupkg files. Default: build/nupkgs.
.PARAMETER Configuration
    Build configuration. Default: Release.
.EXAMPLE
    # Preview: produces 0.0.6-alpha
    ./build/nuget-pack.ps1

    # Preview with custom suffix: produces 0.0.6-rc.1
    ./build/nuget-pack.ps1 -VersionSuffix "rc.1"

    # Stable release: produces 0.0.6
    ./build/nuget-pack.ps1 -Stable

    # Tag-based release: overrides version from git tag
    ./build/nuget-pack.ps1 -Stable -VersionPrefix "1.2.0"
#>

param(
    [string]$VersionPrefix = "",
    [string]$VersionSuffix,
    [switch]$Stable,
    [string]$OutputDir = "",
    [string]$Configuration = "Release"
)

$RepoRoot = Resolve-Path "$PSScriptRoot/.."
$OutputDir = $(if ($OutputDir) { $OutputDir } else { "$RepoRoot/build/nupkgs" })

Write-Host "=== AeroDB.Sable NuGet Pack Script ===" -ForegroundColor Cyan
Write-Host "Repo:     $RepoRoot" -ForegroundColor Gray
Write-Host "Output:   $OutputDir" -ForegroundColor Gray
Write-Host "Config:   $Configuration" -ForegroundColor Gray

if (-not $Stable -and !$PSBoundParameters.ContainsKey('VersionSuffix')) {
    $VersionSuffix = ([xml](Get-Content "$RepoRoot/src/Directory.Build.props" -Raw)).SelectSingleNode('/Project/PropertyGroup/VersionSuffix').InnerText
}
$versionArgs = @()
if ($VersionPrefix) {
    Write-Host "Prefix:   $VersionPrefix (override from tag)" -ForegroundColor Green
    $versionArgs += "-p:VersionPrefix=$VersionPrefix"
}
if ($Stable) {
    Write-Host "Version:  stable (no suffix)" -ForegroundColor Green
    $versionArgs += "-p:VersionSuffix="  # Override Directory.Build.props to empty
} else {
    Write-Host "Suffix:   $VersionSuffix" -ForegroundColor Gray
    if ($VersionSuffix) {
        $versionArgs += "-p:VersionSuffix=$VersionSuffix"
    }
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$packageIds = @(Get-Content "$PSScriptRoot/release-packages.txt")
if ($packageIds.Count -ne 10 -or $packageIds -cnotcontains 'AeroDB.TickerQ') {
    throw 'Expected the ten reviewed packages including AeroDB.TickerQ.'
}
$libProjects = $packageIds | ForEach-Object { "$RepoRoot/src/$_" }

$failed = @()

foreach ($proj in $libProjects) {
    $projectFile = Get-ChildItem "$proj/*.*proj" | Select-Object -First 1 -ExpandProperty FullName
    if (-not $projectFile) {
        throw "Required project not found: $proj"
    }

    $projName = (Get-Item $projectFile).BaseName
    Write-Host "  Packing: $projName..." -ForegroundColor Cyan
    $output = dotnet pack $projectFile -c $Configuration -o $OutputDir --include-symbols -p:IncludeSymbols=true -p:SymbolPackageFormat=snupkg @versionArgs 2>&1

    if ($LASTEXITCODE -ne 0) {
        Write-Host "  FAILED: $(Split-Path $proj -Leaf)" -ForegroundColor Red
        $failed += $proj
        $output | ForEach-Object { Write-Host "    $_" -ForegroundColor DarkRed }
    }
}

Write-Host "`n=== Summary ===" -ForegroundColor Cyan
$count = (Get-ChildItem "$OutputDir/*.nupkg" -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*.snupkg' }).Count
Write-Host "Packages created: $count" -ForegroundColor Green
Write-Host "Location: $OutputDir" -ForegroundColor Green

if ($failed.Count -gt 0) {
    Write-Host "Failed: $($failed.Count)" -ForegroundColor Red
    exit 1
}
