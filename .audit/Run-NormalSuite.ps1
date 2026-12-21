[CmdletBinding()]
param([switch]$CoreOnly, [string]$Filter, [ValidateRange(0, 100000)][int]$ExpectedFilteredTests = 0,
    [switch]$ExportDelta)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $env:RETENTION_OUTPUT -or -not $env:RETENTION_LOGS) { throw 'Use the verification-retention launcher.' }
if ($Filter -and $ExpectedFilteredTests -lt 1) { throw 'Filtered verification requires an explicit expected count.' }
New-Item -ItemType Directory -Path $env:RETENTION_OUTPUT, $env:RETENTION_LOGS -Force | Out-Null
$auditRepository = Split-Path $PSScriptRoot -Parent
$auditPackages = Join-Path $auditRepository 'artifacts/packages'
$auditFrozen = 'D:/proj/microbians/ContractorAI/artifacts/aerodb-binary-20261021-06/full-required-write-02/graph/bin/AeroDB.Tests/release'
$auditFeed = 'D:/proj/microbians/ContractorAI/artifacts/stock-wolverine-20261018-01/packages'
$auditGraph = Join-Path $env:RETENTION_OUTPUT 'normal'
$auditContainer = 'aerodb-audit-' + [IO.Path]::GetFileName($env:RETENTION_RUN)
$auditOwner = [IO.Path]::GetFileName($env:RETENTION_RUN)
$auditCreated = $false
$auditRecords = [Collections.Generic.List[object]]::new()
$auditCommon = @('-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$auditGraph", "-p:RestorePackagesPath=$auditPackages",
    "-p:CustomAfterMicrosoftCommonTargets=$PSScriptRoot/NormalGraph.targets", "-p:AuditRunDirectory=$env:RETENTION_OUTPUT", "-p:AuditFrozenDirectory=$auditFrozen")
$env:NUGET_PACKAGES = $auditPackages
$env:TEMP = Join-Path $env:RETENTION_OUTPUT 'test-temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP -Force | Out-Null
# Preserve the analyzer fixture's already-restored net8 reference inputs.
$auditReferenceSource = 'D:/proj/microbians/ContractorAI/artifacts/aerodb-full-suite-20261021-01/analyzer-packages/microsoft.netcore.app.ref/8.0.0'
if (Test-Path -LiteralPath $auditReferenceSource) {
    $auditReferenceTarget = Join-Path $env:TEMP 'test-packages/Microsoft.NETCore.App.Ref.8.0.0'
    New-Item -ItemType Directory -Path $auditReferenceTarget -Force | Out-Null
    Get-ChildItem -LiteralPath $auditReferenceSource -Force | Copy-Item -Destination $auditReferenceTarget -Recurse
}
function Save-AuditRecords {
    $auditRecords.ToArray() | ConvertTo-Json -Depth 5 | Out-File -LiteralPath (Join-Path $env:RETENTION_OUTPUT 'results.json') -Encoding utf8
}
Push-Location $PSScriptRoot
try {
    & docker inspect $auditContainer *> (Join-Path $env:RETENTION_LOGS 'container-preflight.log')
    if ($LASTEXITCODE -eq 0) { throw 'Refuse to reuse an existing container.' }
    & docker run --detach --rm --pull=never --name $auditContainer --label "contractorai.regression-audit=$auditOwner" -p '127.0.0.1::8000' surrealdb/surrealdb:v3.2.5 start --bind '0.0.0.0:8000' --allow-all --unauthenticated memory *> (Join-Path $env:RETENTION_LOGS 'container-start.log')
    if ($LASTEXITCODE -ne 0) { throw 'Disposable SurrealDB could not start; retained services were not changed.' }
    $auditCreated = $true
    $auditBinding = (& docker port $auditContainer '8000/tcp').Trim()
    if ($auditBinding -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Unexpected loopback binding.' }
    $auditPort = [int]$Matches[1]
    $auditReady = $false
    for ($auditAttempt = 0; $auditAttempt -lt 30; $auditAttempt++) {
        try {
            if ((Invoke-WebRequest "http://127.0.0.1:$auditPort/version" -TimeoutSec 2).StatusCode -eq 200) { $auditReady = $true; break }
        } catch { Start-Sleep -Milliseconds 250 }
    }
    if (-not $auditReady) { throw 'Disposable test database not ready.' }
    $env:AeroDB_TEST_ENDPOINT = "ws://127.0.0.1:$auditPort/rpc"
    $env:AeroDB_TEST_NS = 'audit_integration'
    $env:AeroDB_TEST_DB = 'integration'
    $env:AERODB_SERVER_TEST_ENDPOINT = $env:AeroDB_TEST_ENDPOINT
    $env:AERODB_SERVER_TEST_NAMESPACE = 'audit_server'
    Remove-Item Env:\AERODB_SERVER_TEST_USERNAME, Env:\AERODB_SERVER_TEST_PASSWORD -ErrorAction SilentlyContinue
    $auditProjects = @(Get-ChildItem (Join-Path $auditRepository 'tests') -Recurse -File |
        Where-Object { $_.Extension -in '.csproj', '.fsproj' } | Sort-Object FullName)
    if ($CoreOnly) { $auditProjects = @($auditProjects | Where-Object BaseName -EQ 'AeroDB.Tests') }
    foreach ($auditProject in $auditProjects) {
        $auditName = $auditProject.BaseName
        $auditRecord = [ordered]@{Suite=$auditName; Restore=$null; Build=$null; Discovery=$null; Run=$null; Discovered=0; Executed=0; Passed=0; Failed=0; Skipped=0}
        Write-Output "Restoring normal project $auditName"
        & dotnet restore $auditProject.FullName --disable-parallel --source $auditFeed @auditCommon *> (Join-Path $env:RETENTION_LOGS "$auditName-restore.log")
        $auditRecord.Restore = $LASTEXITCODE
        if ($auditRecord.Restore -ne 0) { $auditRecords.Add([pscustomobject]$auditRecord); Save-AuditRecords; continue }
        & dotnet build $auditProject.FullName -c Release --no-restore --disable-build-servers -m:1 -p:BuildInParallel=false @auditCommon *> (Join-Path $env:RETENTION_LOGS "$auditName-build.log")
        $auditRecord.Build = $LASTEXITCODE
        if ($auditRecord.Build -ne 0) { $auditRecords.Add([pscustomobject]$auditRecord); Save-AuditRecords; continue }
        $auditOutput = Join-Path $auditGraph "bin/$auditName/release"
        $auditNativeTarget = Join-Path $auditOutput 'runtimes/win-x64/native'
        New-Item -ItemType Directory -Path $auditNativeTarget -Force | Out-Null
        foreach ($auditLibrary in @('surreal_memory.dll', 'surreal_surrealkv.dll')) {
            Copy-Item -LiteralPath (Join-Path $auditFrozen "runtimes/win-x64/native/$auditLibrary") -Destination (Join-Path $auditNativeTarget $auditLibrary)
        }
        $auditAssembly = Join-Path $auditOutput "$auditName.dll"
        $auditFilter = @()
        if ($Filter) { $auditFilter = @('--treenode-filter', $Filter) }
        & dotnet exec $auditAssembly --reflection --list-tests --output Normal @auditFilter *> (Join-Path $env:RETENTION_LOGS "$auditName-discovery.log")
        $auditRecord.Discovery = $LASTEXITCODE
        $auditFound = Select-String -LiteralPath (Join-Path $env:RETENTION_LOGS "$auditName-discovery.log") -Pattern 'found (\d+) test' | Select-Object -Last 1
        if ($auditFound) { $auditRecord.Discovered = [int]$auditFound.Matches[0].Groups[1].Value }
        if ($auditRecord.Discovery -ne 0 -or $auditRecord.Discovered -eq 0) { $auditRecords.Add([pscustomobject]$auditRecord); Save-AuditRecords; continue }
        $auditMinimum = if ($Filter) { $ExpectedFilteredTests } else { $auditRecord.Discovered }
        $auditResults = Join-Path $env:RETENTION_OUTPUT "results/$auditName"
        Write-Output "Running $auditName ($($auditRecord.Discovered) discovered)"
        & dotnet exec $auditAssembly --reflection --report-trx --results-directory $auditResults --minimum-expected-tests $auditMinimum --maximum-parallel-tests 1 --output Detailed --timeout 30m @auditFilter *> (Join-Path $env:RETENTION_LOGS "$auditName-runtime.log")
        $auditRecord.Run = $LASTEXITCODE
        $auditReport = Get-ChildItem -LiteralPath $auditResults -Filter '*.trx' -ErrorAction SilentlyContinue | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        if ($auditReport) {
            [xml]$auditXml = Get-Content -LiteralPath $auditReport.FullName -Raw
            $auditCounts = $auditXml.TestRun.ResultSummary.Counters
            $auditRecord.Executed = [int]$auditCounts.executed
            $auditRecord.Passed = [int]$auditCounts.passed
            $auditRecord.Failed = [int]$auditCounts.failed + [int]$auditCounts.error + [int]$auditCounts.timeout + [int]$auditCounts.aborted
            $auditRecord.Skipped = [int]$auditCounts.notExecuted + [int]$auditCounts.notRunnable
        }
        $auditRecords.Add([pscustomobject]$auditRecord)
        Save-AuditRecords
        Write-Output "$auditName : $($auditRecord.Passed) passed / $($auditRecord.Failed) failed / $($auditRecord.Skipped) skipped"
    }
} finally {
    if ($auditCreated) {
        $auditIdentity = & docker inspect --format '{{.Name}}|{{index .Config.Labels "contractorai.regression-audit"}}' $auditContainer 2>$null
        if ($LASTEXITCODE -eq 0 -and $auditIdentity -eq "/$auditContainer|$auditOwner") {
            & docker logs --tail 25 $auditContainer *> (Join-Path $env:RETENTION_LOGS 'container-final.log')
            & docker rm --force $auditContainer *> (Join-Path $env:RETENTION_LOGS 'container-cleanup.log')
        } else { Write-Warning 'Ownership check failed; container left untouched.' }
    }
    Save-AuditRecords
    Pop-Location
}
$auditFailures = @($auditRecords | Where-Object { $_.Restore -ne 0 -or $_.Build -ne 0 -or $_.Discovery -ne 0 -or $_.Run -ne 0 -or $_.Executed -eq 0 }).Count
Write-Output "Normal owning projects attempted: $($auditRecords.Count); failing or blocked: $auditFailures"
if ($ExportDelta) { & (Join-Path $PSScriptRoot 'Export-AuditDelta.ps1') }
exit $(if ($auditFailures -eq 0) { 0 } else { 1 })
