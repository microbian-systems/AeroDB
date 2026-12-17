$ErrorActionPreference = 'Stop'
foreach ($tag in 'v1.2.3','v0.0.9.7','v1.2.3-alpha.2','v1.2.3-rc.1') {
    $parts = & "$PSScriptRoot/Get-ReleaseVersion.ps1" -Tag $tag
    $value = 'v' + $parts.VersionPrefix
    if ($parts.VersionSuffix) { $value += '-' + $parts.VersionSuffix }
    if ($value -cne $tag) { throw "Tag failed to round-trip: $tag" }
}
foreach ($tag in 'main','version','1.2.3','v01.2.3','v1.2','v1.2.3-rc.01','v1.2.3-','v1.2.3+x','v1.2.3/extra','v1.2.3-a..b','v1.2.3;exit') {
    try { & "$PSScriptRoot/Get-ReleaseVersion.ps1" -Tag $tag }
    catch { continue }
    throw "Accepted invalid tag: $tag"
}
Write-Output 'Release tag checks passed.'
