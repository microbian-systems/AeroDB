#!/usr/bin/env pwsh
# Called by the tag workflow after NuGet/login. Fail immediately on a partial release.
param([switch]$SkipSnupkg)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:GITHUB_EVENT_NAME -ne 'push' -or
    $env:GITHUB_REF_TYPE -ne 'tag' -or !$env:GITHUB_REF_NAME) {
    throw 'Public publishing requires the release tag workflow.'
}
$version = & "$PSScriptRoot/Check-Version.ps1" -Tag $env:GITHUB_REF_NAME
& "$PSScriptRoot/Test-Packages.ps1" -Version $version
$ApiKey = $env:NUGET_API_KEY
if ([string]::IsNullOrWhiteSpace($ApiKey)) { throw 'Missing NuGet trusted publishing credential.' }
$RepoRoot = Resolve-Path "$PSScriptRoot/.."

$nupkgs = Get-ChildItem "$RepoRoot/build/nupkgs/*.nupkg" -ErrorAction SilentlyContinue
if (-not $nupkgs) {
    Write-Host "No .nupkg files found in build/nupkgs/. Run ./build/nuget-pack.ps1 first." -ForegroundColor Yellow
    exit 1
}

# --- Push primary packages ---

Write-Host "Pushing $($nupkgs.Count) packages to nuget.org..." -ForegroundColor Cyan
foreach ($nupkg in $nupkgs) {
    Write-Host "  $($nupkg.Name)..." -ForegroundColor Gray
    dotnet nuget push $nupkg.FullName --no-symbols --source https://api.nuget.org/v3/index.json --api-key "$ApiKey"
    if ($LASTEXITCODE -ne 0) {
        throw 'Publication stopped. Check the NuGet results and prepare a new version.'
    }
}

# --- Push symbol packages ---
if (-not $SkipSnupkg) {
    $snupkgs = Get-ChildItem "$RepoRoot/build/nupkgs/*.snupkg" -ErrorAction SilentlyContinue
    if ($snupkgs) {
        Write-Host "Pushing $($snupkgs.Count) symbol packages..." -ForegroundColor Cyan
        foreach ($snupkg in $snupkgs) {
            Write-Host "  $($snupkg.Name)..." -ForegroundColor Gray
            dotnet nuget push $snupkg.FullName --source https://api.nuget.org/v3/index.json --api-key "$ApiKey"
            if ($LASTEXITCODE -ne 0) {
                throw 'Publication stopped. Check the NuGet results and prepare a new version.'
            }
        }
    }
}

Write-Host 'All packages published successfully.'
