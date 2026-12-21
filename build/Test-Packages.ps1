[CmdletBinding()]
param(
    [string]$Directory = "$PSScriptRoot/nupkgs",
    [string]$Version,
    [switch]$Offline
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/VersionPolicy.ps1"
if (!$Version) { $Version = Get-CandidateVersion }
$null = & "$PSScriptRoot/Get-ReleaseVersion.ps1" -Tag "v$Version"
$expected = @(Get-Content "$PSScriptRoot/release-packages.txt")
if ($expected.Count -ne @($expected | Sort-Object -Unique).Count -or
    ($expected | Where-Object { $_ -notmatch '^[a-zA-Z0-9_.-]+$' })) { throw 'Invalid package inventory.' }
$revision = git -C "$PSScriptRoot/.." rev-parse HEAD
if ($LASTEXITCODE -or !$revision) { throw 'Cannot identify the package source revision.' }
$files = @(Get-ChildItem -LiteralPath $Directory -File | Where-Object Extension -in '.nupkg','.snupkg')
$names = foreach ($id in $expected) { "$id.$Version.nupkg"; "$id.$Version.snupkg" }
if ($expected.Count -ne 10 -or 'AeroDB.TickerQ' -cnotin $expected -or (Compare-Object $names @($files.Name) -CaseSensitive)) {
    throw "Package directory must contain exactly the listed packages and symbols for $Version."
}
foreach ($file in $files) {
    $zip = [IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        $spec = @($zip.Entries | Where-Object FullName -like '*.nuspec')
        if ($spec.Count -ne 1) { throw "Expected a single nuspec in $file." }
        $reader = [IO.StreamReader]::new($spec[0].Open())
        try { $metadata = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
        $id = $metadata.id
        if ($id -cnotin $expected -or $metadata.version -cne $Version -or
            $file.Name -cne "$id.$Version$($file.Extension)" -or $metadata.repository.commit -cne $revision) {
            throw "Incorrect identity or source revision in $file."
        }
        foreach ($dep in $metadata.SelectNodes(".//*[local-name()='dependency']")) {
            if ($dep.id -in $expected -and $dep.version -cne $Version) {
                throw "$id depends on a different release of $($dep.id)."
            }
        }
    } finally { $zip.Dispose() }
}
if (!$Offline) {
    foreach ($id in $expected) {
        $uri = "https://api.nuget.org/v3-flatcontainer/$($id.ToLowerInvariant())/index.json"
        try {
            $index = Invoke-RestMethod -Uri $uri -TimeoutSec 20 -MaximumRetryCount 2 -RetryIntervalSec 1
        } catch {
            if ($_.Exception.Response.StatusCode -eq 404 -and $id -ceq 'AeroDB.TickerQ') { Write-Host "New NuGet ID $id"; continue }
            throw
        }
        if (!$index.versions) { throw "Empty NuGet version index for $id." }
        try { Assert-NewVersion $Version $index.versions } catch { throw "$id failed release validation. $_" }
    }
}
Write-Host "Verified $($expected.Count) packages and matching symbols at $Version."
