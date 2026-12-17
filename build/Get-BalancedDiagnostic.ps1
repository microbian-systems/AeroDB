# Only classify the observed split leadership state. Preserve the runner's raw TRX.
function Get-BalancedDiagnostic {
    param([xml]$Report, [int]$RunnerExit, [int]$ReportCount)

    if ($ReportCount -ne 1 -or !$Report -or $RunnerExit -notin 0,2) { return 'Blocking' }
    $method = 'Balanced_leader_steps_down_and_stops_its_singular_agent_when_its_coordinator_heartbeat_fails'
    $class = 'AeroDB.Tests.WolverineLeadershipFailureServerTests'
    $run = $Report.TestRun
    $definitions = @($run.TestDefinitions.UnitTest | Where-Object {
        $_.TestMethod.className -ceq $class -and $_.TestMethod.name -ceq $method
    })
    if ($definitions.Count -ne 1 -or !$definitions[0].id) { return 'Blocking' }
    $results = @($run.Results.UnitTestResult)
    $target = @($results | Where-Object { $_.testId -eq $definitions[0].id })
    if ($target.Count -ne 1 -or $target[0].testName -cne $method) { return 'Blocking' }

    $summary = $run.ResultSummary
    $counts = $summary.Counters
    if ([int]$counts.total -ne $results.Count -or [int]$counts.executed -ne $results.Count) {
        return 'Blocking'
    }
    foreach ($counter in 'error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable',
                          'notExecuted','disconnected','warning','completed','inProgress','pending') {
        if ($counts.$counter -ne '0') { return 'Blocking' }
    }
    # MTP includes the runner exit itself as an Error. Reject any additional run-level errors.
    $errors = @($summary.RunInfos.RunInfo | Where-Object { $_ -and $_.outcome -ne 'Informational' })
    $nonPasses = @($results | Where-Object { $_.outcome -cne 'Passed' })
    if ($RunnerExit -eq 0 -and $summary.outcome -in 'Completed','Passed' -and $errors.Count -eq 0 -and
        $counts.failed -eq '0' -and [int]$counts.passed -eq $results.Count -and $nonPasses.Count -eq 0) {
        return 'Passed'
    }
    if ($RunnerExit -ne 2 -or $summary.outcome -cne 'Failed' -or $target[0].outcome -cne 'Failed' -or
        $counts.failed -ne '1' -or [int]$counts.passed -ne ($results.Count - 1) -or $nonPasses.Count -ne 1 -or
        $errors.Count -ne 1 -or $errors[0].outcome -cne 'Error' -or
        $errors[0].Text -cne "Exit code indicates failure: '2'. Please refer to https://aka.ms/testingplatform/exitcodes for more information.") {
        return 'Blocking'
    }
    $expected = 'ShouldAssertException: formerLeader should be False but was True Additional Info: ' +
        'formerPersistenceLease=False, formerLeader=True, formerAgentIsRunning=True, peerLeader=True, peerAgentIsRunning=True'
    $message = [string]$target[0].Output.ErrorInfo.Message
    if (($message.Trim() -replace '\s+', ' ') -cne $expected) { return 'Blocking' }
    return 'Deferred'
}
