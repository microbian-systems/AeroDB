$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Get-BalancedDiagnostic.ps1')

$method = 'Balanced_leader_steps_down_and_stops_its_singular_agent_when_its_coordinator_heartbeat_fails'
$sample = @"
<TestRun>
  <TestDefinitions><UnitTest id="a"><TestMethod className="AeroDB.Tests.WolverineLeadershipFailureServerTests" name="$method"/></UnitTest></TestDefinitions>
  <Results>
    <UnitTestResult testId="a" testName="$method" outcome="Failed"><Output><ErrorInfo>
      <Message>ShouldAssertException: formerLeader
        should be False but was True
        Additional Info: formerPersistenceLease=False, formerLeader=True, formerAgentIsRunning=True, peerLeader=True, peerAgentIsRunning=True</Message>
    </ErrorInfo></Output></UnitTestResult>
    <UnitTestResult testId="b" testName="other" outcome="Passed"/>
  </Results>
  <ResultSummary outcome="Failed">
    <Counters total="2" executed="2" passed="1" failed="1" error="0" timeout="0" aborted="0" inconclusive="0"
      passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0"/>
    <RunInfos><RunInfo outcome="Error"><Text>Exit code indicates failure: '2'. Please refer to https://aka.ms/testingplatform/exitcodes for more information.</Text></RunInfo></RunInfos>
  </ResultSummary>
</TestRun>
"@

function Assert-Diagnostic([xml]$Report, [int]$Code, [int]$Count, [string]$Expected) {
    $actual = Get-BalancedDiagnostic $Report $Code $Count
    if ($actual -cne $Expected) { throw "Expected $Expected, got $actual at $($MyInvocation.Line)" }
}
Assert-Diagnostic $sample 2 1 Deferred
Assert-Diagnostic $sample 2 0 Blocking
Assert-Diagnostic $sample 2 2 Blocking
Assert-Diagnostic $null 2 0 Blocking
$rejected = $false
try { Get-BalancedDiagnostic '<TestRun>' 2 1 | Out-Null }
catch [System.Management.Automation.ParameterBindingException] { $rejected = $true }
if (!$rejected) { throw 'Malformed TRX was accepted.' }
foreach ($code in 0,1,3,4,8,9,10,137) { Assert-Diagnostic $sample $code 1 Blocking }
foreach ($change in @(
    @($method, 'another_method'),
    @('WolverineLeadershipFailureServerTests','AnotherClass'),
    @('testId="a"', 'testId="c"'),
    @('formerPersistenceLease=False','formerPersistenceLease=True'),
    @('formerLeader=True','formerLeader=False'),
    @('ShouldAssertException','TimeoutException'),
    @('timeout="0"','timeout="1"'),
    @('executed="2"','executed="0"'),
    @('failed="1"','failed="2"'),
    @('outcome="Passed"','outcome="Failed"'),
    @('outcome="Failed"','outcome="NotExecuted"'),
    @('</RunInfos>', '<RunInfo outcome="Error"/></RunInfos>'),
    @('Exit code indicates failure','Runner crashed')
)) {
    $changed = $sample.Replace($change[0], $change[1])
    if ($changed -ceq $sample) { throw 'Fixture mutation did not apply.' }
    Assert-Diagnostic $changed 2 1 Blocking
}
$green = $sample.Replace('outcome="Failed"', 'outcome="Passed"').Replace('passed="1" failed="1"', 'passed="2" failed="0"')
$green = $green -replace '<RunInfos>.*</RunInfos>', '' -replace '<Output>[\s\S]*?</Output>', ''
Assert-Diagnostic $green 0 1 Passed
Assert-Diagnostic ($green.Replace($method, 'another_method')) 0 1 Blocking
Write-Host 'Balanced diagnostic checks passed.'
