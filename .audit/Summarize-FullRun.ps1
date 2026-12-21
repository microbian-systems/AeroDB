[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
if (-not $env:RETENTION_OUTPUT) { throw 'Run inside the registered verification lease.' }
$auditBaseline = 'D:/proj/microbians/ContractorAI/artifacts/aerodb-binary-20261021-06/full-required-write-02'
$auditSuites = @(Get-Content -LiteralPath (Join-Path $env:RETENTION_OUTPUT 'results.json') -Raw | ConvertFrom-Json)
$auditCurrent = [Collections.Generic.List[object]]::new()
$auditPreviousFailures = [Collections.Generic.List[object]]::new()
function Read-AuditResults([string]$directory, [string]$suite) {
    $report = Get-ChildItem -LiteralPath $directory -Filter '*.trx' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (-not $report) { return }
    [xml]$document = Get-Content -LiteralPath $report.FullName -Raw
    foreach ($result in $document.TestRun.Results.UnitTestResult) {
        [pscustomobject]@{ Suite=$suite; Name=[string]$result.testName; Outcome=[string]$result.outcome;
            Error=[string]$result.Output.ErrorInfo.Message }
    }
}
foreach ($suite in $auditSuites) {
    foreach ($result in @(Read-AuditResults (Join-Path $env:RETENTION_OUTPUT "results/$($suite.Suite)") $suite.Suite)) {
        $auditCurrent.Add($result)
    }
    foreach ($result in @(Read-AuditResults (Join-Path $auditBaseline "results/$($suite.Suite)") $suite.Suite)) {
        if ($result.Outcome -ne 'Passed') { $auditPreviousFailures.Add($result) }
    }
}
$auditFailed = @($auditCurrent | Where-Object Outcome -NE 'Passed' | ForEach-Object {
    $category = if ($_.Error -match 'CancellationTokenSource has been disposed') { 'Embedded driver cancellation/disposal' }
        elseif ($_.Suite -eq 'AeroDB.IntegrationTests') { 'Transaction LIVE notification; review direct RPC/server evidence' }
        elseif ($_.Name -eq 'Balanced_leader_steps_down_and_stops_its_singular_agent_when_its_coordinator_heartbeat_fails') { 'Stock Wolverine leader/agent fencing' }
        else { 'Unclassified; requires investigation' }
    [pscustomobject]@{ Suite=$_.Suite; Name=$_.Name; Category=$category; Error=$_.Error }
})
$auditFailed | ConvertTo-Json -Depth 5 | Out-File -LiteralPath (Join-Path $env:RETENTION_OUTPUT 'failed-tests.json') -Encoding utf8
$auditComparison = @($auditPreviousFailures | ForEach-Object {
    $previous = $_
    $matchesNow = @($auditCurrent | Where-Object { $_.Suite -eq $previous.Suite -and $_.Name -eq $previous.Name })
    [pscustomobject]@{ Suite=$previous.Suite; Name=$previous.Name;
        CurrentOutcomes=@($matchesNow.Outcome | Sort-Object -Unique);
        Note=if ($matchesNow.Count -eq 0) { 'Not executed; not a pass' }
            elseif (@($matchesNow | Where-Object Outcome -NE 'Passed').Count -gt 0) { 'Still failing; compare exact errors' }
            else { 'Now passing' } }
})
$auditComparison | ConvertTo-Json -Depth 5 | Out-File -LiteralPath (Join-Path $env:RETENTION_OUTPUT 'original-failure-comparison.json') -Encoding utf8
$auditSummary = [ordered]@{
    AttemptedProjects=$auditSuites.Count
    Executed=($auditSuites | Measure-Object Executed -Sum).Sum
    Passed=($auditSuites | Measure-Object Passed -Sum).Sum
    Failed=($auditSuites | Measure-Object Failed -Sum).Sum
    Skipped=($auditSuites | Measure-Object Skipped -Sum).Sum
    BlockedProjects=@($auditSuites | Where-Object Executed -EQ 0 | Select-Object -ExpandProperty Suite)
    FailureCategories=@($auditFailed | Group-Object Category | ForEach-Object { [pscustomobject]@{Category=$_.Name;Count=$_.Count} })
    OriginalFailingCases=$auditPreviousFailures.Count
    OriginalFailureOutcomes=@($auditComparison | Group-Object Note | ForEach-Object { [pscustomobject]@{Outcome=$_.Name;Count=$_.Count} })
    ThirdPartySourceChanged=$false
    LiveApplicationActivated=$false
    AllGreen=(@($auditSuites | Where-Object { $_.Restore -ne 0 -or $_.Build -ne 0 -or $_.Discovery -ne 0 -or $_.Run -ne 0 -or $_.Executed -eq 0 }).Count -eq 0)
}
$auditSummary | ConvertTo-Json -Depth 6 | Out-File -LiteralPath (Join-Path $env:RETENTION_OUTPUT 'verification-summary.json') -Encoding utf8
$auditSummary | ConvertTo-Json -Depth 6 | Write-Output
