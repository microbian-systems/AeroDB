[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $env:RETENTION_OUTPUT) { throw 'Use a managed verification run for the review export.' }
$auditRepository = Split-Path $PSScriptRoot -Parent
$auditSnapshot = 'D:/proj/microbians/ContractorAI-AeroDB-regression-20261021.snapshot'
$auditBaselinePatch = Join-Path $auditSnapshot 'baseline-tracked.patch'
if ((Get-FileHash -LiteralPath $auditBaselinePatch).Hash -ne '2C73DFFE8BF1BAEC9DA8A28AAE8EE079C82B8925E7F942088A2CA1B9B47A6B0E') {
    throw 'Original baseline patch changed; refusing to infer a review delta.'
}
$auditBase = '24e829da66703352ecb8530e905b63b97d608002'
$auditExisting = @(
    'src/AeroDB.Sable/Linq/AggregateQueryBuilder.cs',
    'src/AeroDB.Sable/Linq/SurrealQueryProvider.cs',
    'src/AeroDB.Sable/Schema/SchemaManager.cs',
    'tests/AeroDB.Tests/ViewRawAndAggregateTests.cs',
    'tests/AeroDB.Tests/ViewTests.cs',
    'tests/AeroDB.Tests/WolverineFx/AeroDBWolverineIntegrationTests.cs'
)
$auditAdded = @(
    'tests/AeroDB.Tests/QueryAndViewRegressionAuditTests.cs',
    'tests/AeroDB.Tests/WolverineFx/LegacyWolverineTestStoreSetup.cs',
    'tests/AeroDB.Tests/WolverineFx/LegacyWolverineFixtureSetupTests.cs'
)
$auditExport = Join-Path $env:RETENTION_OUTPUT 'handoff'
if (Test-Path -LiteralPath $auditExport) { throw 'Preserve earlier handoff; choose a fresh run.' }
$auditTree = Join-Path $auditExport 'baseline'
New-Item -ItemType Directory -Path $auditTree -Force | Out-Null
$auditRelativeTree = [IO.Path]::GetRelativePath($auditRepository, $auditTree).Replace('\', '/')
if (-not $auditRelativeTree.StartsWith('artifacts/') -or $auditRelativeTree.Contains('..')) { throw 'Baseline export must remain under this worktree artifacts.' }
$auditTouched = @(& git -C $auditRepository apply --numstat $auditBaselinePatch | ForEach-Object { ($_ -split "`t")[-1] })
if ($LASTEXITCODE -ne 0) { throw 'Cannot inventory the original baseline.' }
$auditPaths = @($auditTouched + $auditExisting | Sort-Object -Unique)
foreach ($auditPath in $auditPaths) {
    if ($auditPath.Contains('..') -or $auditPath.StartsWith('/') -or $auditPath.Contains(':')) { throw 'Unsafe archive path.' }
}
$auditArchive = Join-Path $auditExport 'baseline-source.tar'
& git -C $auditRepository archive --format=tar "--output=$auditArchive" $auditBase -- @auditPaths
if ($LASTEXITCODE -ne 0) { throw 'Cannot export committed baseline.' }
& tar -xf $auditArchive -C $auditTree
if ($LASTEXITCODE -ne 0) { throw 'Cannot unpack baseline.' }
& git -C $auditRepository apply "--directory=$auditRelativeTree" --check $auditBaselinePatch
if ($LASTEXITCODE -ne 0) { throw 'Original uncommitted baseline cannot be reconstructed.' }
& git -C $auditRepository apply "--directory=$auditRelativeTree" $auditBaselinePatch
if ($LASTEXITCODE -ne 0) { throw 'Baseline reconstruction failed.' }
$auditParts = [Collections.Generic.List[string]]::new()
foreach ($auditPath in $auditExisting) {
    $auditOld = Join-Path $auditTree $auditPath
    $auditNew = Join-Path $auditRepository $auditPath
    $auditDiff = (& git -c core.autocrlf=false diff --no-index --ignore-space-at-eol -- $auditOld $auditNew 2>$null) -join "`n"
    if ($LASTEXITCODE -gt 1) { throw "Diff failed for $auditPath" }
    if ($LASTEXITCODE -eq 0) { continue }
    $auditDiff = [regex]::Replace($auditDiff, '(?m)^diff --git .*$', "diff --git a/$auditPath b/$auditPath")
    $auditDiff = [regex]::Replace($auditDiff, '(?m)^--- .*$', "--- a/$auditPath")
    $auditDiff = [regex]::Replace($auditDiff, '(?m)^\+\+\+ .*$', "+++ b/$auditPath")
    $auditParts.Add($auditDiff)
}
foreach ($auditPath in $auditAdded) {
    $auditLines = [IO.File]::ReadAllLines((Join-Path $auditRepository $auditPath))
    $auditBody = ($auditLines | ForEach-Object { '+' + $_ }) -join "`n"
    $auditParts.Add("diff --git a/$auditPath b/$auditPath`nnew file mode 100644`n--- /dev/null`n+++ b/$auditPath`n@@ -0,0 +1,$($auditLines.Count) @@`n$auditBody")
}
$auditOutputPatch = Join-Path $auditExport 'aerodb-audit-only.patch'
[IO.File]::WriteAllText($auditOutputPatch, ($auditParts -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
& git -C $auditRepository apply --reverse --check $auditOutputPatch
if ($LASTEXITCODE -ne 0) { throw 'Review patch does not reverse cleanly against the isolated candidate.' }
$auditManifest = [ordered]@{
    BaseCommit = $auditBase
    OriginalUncommittedBaselineSha256 = (Get-FileHash -LiteralPath $auditBaselinePatch).Hash
    ReviewPatchSha256 = (Get-FileHash -LiteralPath $auditOutputPatch).Hash
    Scope = @($auditExisting + $auditAdded)
    CandidateSources = @($auditExisting + $auditAdded | ForEach-Object {
        [ordered]@{ Path=$_; Sha256=(Get-FileHash -LiteralPath (Join-Path $auditRepository $_)).Hash }
    })
    VerificationHookSha256 = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'NormalGraph.targets')).Hash
    ChangesAppliedToOriginalCheckout = $false
    CommitsOrPinsCreated = $false
}
$auditManifest | ConvertTo-Json -Depth 4 | Out-File -LiteralPath (Join-Path $auditExport 'manifest.json') -Encoding utf8
Write-Output "Audit-only review patch: $auditOutputPatch"
& git -C $auditRepository apply --numstat $auditOutputPatch
& (Join-Path $PSScriptRoot 'Summarize-FullRun.ps1')
