$ErrorActionPreference = 'Stop'
foreach ($tag in 'v1.2.3','v0.0.10-alpha.1','v1.2.3-alpha.2','v1.2.3-rc.1') {
    $parts = & "$PSScriptRoot/Get-ReleaseVersion.ps1" -Tag $tag
    $value = 'v' + $parts.VersionPrefix
    if ($parts.VersionSuffix) { $value += '-' + $parts.VersionSuffix }
    if ($value -cne $tag) { throw "Tag failed to round-trip: $tag" }
}
foreach ($tag in 'main','version','1.2.3','v01.2.3','v0.0.9.7','v1.2','v1.2.3-rc.01','v1.2.3-','v1.2.3+x','v1.2.3/extra','v1.2.3-a..b','v1.2.3;exit') {
    try { & "$PSScriptRoot/Get-ReleaseVersion.ps1" -Tag $tag }
    catch { continue }
    throw "Accepted invalid tag: $tag"
}
. "$PSScriptRoot/VersionPolicy.ps1"
Assert-NewVersion '0.0.10-alpha.1' @('0.0.9.8-alpha.1')
Assert-NewVersion '1.0.0' @('1.0.0-rc.10')
Assert-NewVersion '1.0.0-alpha.10' @('1.0.0-alpha.9')
foreach ($old in '1.0.0-rc.1','1.0.0','1.0.0-RC.1','1.0.0-rc.2','1.0.0.1','2.0.0') {
    try { Assert-NewVersion '1.0.0-rc.1' @('0.1.0',$old) }
    catch { if ($_.Exception.Message -notlike 'Version * must exceed *') { throw }; continue }
    throw "Failed to reject duplicate or regression against $old"
}
$first = Get-CandidateVersion -RunId 123 -Attempt 1
$retry = Get-CandidateVersion -RunId 123 -Attempt 2
if ($first -eq $retry -or $retry -notlike '*-ci.123.2') { throw 'CI attempts must be distinct' }
try { Get-CandidateVersion -Tag v999.999.999; throw 'Accepted incorrect base' }
catch { if ($_.Exception.Message -notlike 'Tag must match *') { throw } }
Write-Output 'Release policy checks passed.'
