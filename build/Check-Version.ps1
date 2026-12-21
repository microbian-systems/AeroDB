[CmdletBinding()]
param([string]$Tag, [switch]$Preview)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/VersionPolicy.ps1"
$planned = Get-CandidateVersion -Tag $Tag
$heading = '(?m)^## ' + [regex]::Escape($planned) + '(?:\s|$)'
if ((Get-Content "$PSScriptRoot/../CHANGELOG.md" -Raw) -cnotmatch $heading) {
    throw "Missing changelog entry for $planned."
}
$tags = git -C "$PSScriptRoot/.." tag --list 'v*'
if ($LASTEXITCODE) { throw 'Cannot check previous releases.' }
foreach ($existing in $tags) {
    if ($existing -ceq $Tag -or $existing -notmatch '^v\d+\.\d+\.\d+(\.\d+)?(-[0-9A-Za-z.-]+)?$') { continue }
    Assert-NewVersion $planned @($existing.Substring(1))
}
if ($Tag) {
    $head = git -C "$PSScriptRoot/.." rev-parse HEAD
    $tagCommit = git -C "$PSScriptRoot/.." rev-parse --verify "refs/tags/$Tag^{commit}"
    if ($LASTEXITCODE -or !$head -or $tagCommit -cne $head) { throw 'Release tag must identify HEAD.' }
    git -C "$PSScriptRoot/.." merge-base --is-ancestor HEAD refs/remotes/origin/main
    if ($LASTEXITCODE) { throw 'Only commits on main can be released.' }
}
$version = if ($Preview) {
    if (!$env:GITHUB_RUN_ID -or !$env:GITHUB_RUN_ATTEMPT) { throw 'Missing CI run identity.' }
    Get-CandidateVersion -RunId $env:GITHUB_RUN_ID -Attempt $env:GITHUB_RUN_ATTEMPT
} else { $planned }
if ($env:GITHUB_OUTPUT) { "version=$version" >> $env:GITHUB_OUTPUT }
Write-Output $version
