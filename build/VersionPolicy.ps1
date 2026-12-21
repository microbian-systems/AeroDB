# Use the SDK's own NuGet comparer, including its legacy revision and prerelease rules.
if (-not ('NuGet.Versioning.NuGetVersion' -as [type])) {
    $sdk = dotnet --version
    $install = dotnet --list-sdks | Where-Object { $_.StartsWith("$sdk [") } | Select-Object -Last 1
    if (!$install) { throw 'Cannot locate the selected .NET SDK.' }
    $root = $install.Substring($sdk.Length + 2).TrimEnd(']')
    Add-Type -Path (Join-Path $root "$sdk/NuGet.Versioning.dll")
}

function Assert-NewVersion([string]$Version, [string[]]$Previous) {
    $candidate = [NuGet.Versioning.NuGetVersion]::Parse($Version)
    foreach ($old in $Previous) {
        if ($candidate.CompareTo([NuGet.Versioning.NuGetVersion]::Parse($old)) -le 0) {
            throw "Version $Version must exceed $old."
        }
    }
}

function Get-CandidateVersion([string]$Tag, [long]$RunId, [int]$Attempt) {
    $props = [xml](Get-Content "$PSScriptRoot/../src/Directory.Build.props" -Raw)
    $base = $props.SelectSingleNode('/Project/PropertyGroup/VersionPrefix').InnerText
    $suffix = $props.SelectSingleNode('/Project/PropertyGroup/VersionSuffix').InnerText
    $planned = if ($suffix) { "$base-$suffix" } else { $base }
    $null = & "$PSScriptRoot/Get-ReleaseVersion.ps1" -Tag "v$planned"
    if ($Tag -and $Tag -cne "v$planned") { throw "Tag must match v$planned in Directory.Build.props." }
    if ($RunId -or $Attempt) {
        if ($Tag -or $RunId -lt 1 -or $Attempt -lt 1) { throw 'Invalid CI run identity.' }
        return "$base-ci.$RunId.$Attempt"
    }
    return $planned
}
