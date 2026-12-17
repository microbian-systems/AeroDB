[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$NoBuild,
    [switch]$PackageConsumerOnly,
    [switch]$ClassifyDeferredWolverineDiagnostic,
    [string]$ResultsDirectory
)

$ErrorActionPreference = 'Stop'
if ($ClassifyDeferredWolverineDiagnostic -and ($env:GITHUB_ACTIONS -ne 'true' -or $PackageConsumerOnly)) {
    throw 'The Balanced diagnostic classification is restricted to full GitHub Actions runs.'
}
. (Join-Path $PSScriptRoot 'Get-BalancedDiagnostic.ps1')
$PSNativeCommandUseErrorActionPreference = $false
$repositoryRoot = Split-Path $PSScriptRoot -Parent
if (-not $ResultsDirectory) {
    $ResultsDirectory = Join-Path $repositoryRoot 'TestResults'
}
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
New-Item -ItemType Directory -Path $ResultsDirectory -Force | Out-Null
$runResults = Join-Path $ResultsDirectory ([Guid]::NewGuid().ToString('N'))

$projects = @(Get-ChildItem (Join-Path $repositoryRoot 'tests') -Recurse -File |
    Where-Object { $_.FullName -notlike '*AeroDB.PackageConsumer.Tests*' } |
    Where-Object { $_.Extension -in '.csproj', '.fsproj' } |
    Sort-Object FullName)
if ($projects.Count -eq 0) { throw 'No AeroDB test projects found.' }

function Remove-IsolatedPackageRoot {
    param(
        [Parameter(Mandatory)] [string] $Path
    )

    $temporaryDirectory = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $fullPath = [IO.Path]::GetFullPath($Path)
    if (-not $fullPath.StartsWith($temporaryDirectory, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($fullPath) -notmatch '^aerodb-package-consumer-[0-9a-f]{32}$') {
        throw "Refusing to delete a package-test path outside the validated temporary root: '$fullPath'."
    }

    for ($attempt = 1; $attempt -le 10; $attempt++) {
        try {
            Remove-Item -LiteralPath $fullPath -Recurse -Force -ErrorAction Stop
            return
        }
        catch {
            if ($attempt -eq 10) { throw }
            Start-Sleep -Seconds 1
        }
    }
}

function Get-SuiteResult {
    param(
        [Parameter(Mandatory)] [string] $SuiteName,
        [Parameter(Mandatory)] [string] $SuiteResults,
        [Parameter(Mandatory)] [int] $ExitCode
    )

    $reports = @(Get-ChildItem $SuiteResults -Filter '*.trx' | Sort-Object LastWriteTimeUtc -Descending)
    $report = $reports[0]
    $diagnostic = 'None'
    $passed = $failed = $skipped = 0
    if ($report) {
        [xml]$xml = Get-Content -LiteralPath $report.FullName -Raw
        $counters = $xml.TestRun.ResultSummary.Counters
        $passed = [int]$counters.passed
        $failed = [int]$counters.failed + [int]$counters.error + [int]$counters.timeout + [int]$counters.aborted
        $skipped = [int]$counters.notExecuted + [int]$counters.notRunnable
        if ($ClassifyDeferredWolverineDiagnostic -and $SuiteName -ceq 'AeroDB.Tests') {
            $diagnostic = Get-BalancedDiagnostic $xml $ExitCode $reports.Count
        }
        if ($ExitCode -eq 0 -and ([int]$counters.executed -eq 0 -or $failed -gt 0 -or $diagnostic -eq 'Blocking')) {
            $ExitCode = 1
        }
    }
    else {
        Write-Warning "$SuiteName produced no TRX report; discovery, package, restore, build or runtime may have failed."
        $ExitCode = 1
    }

    [pscustomobject]@{
        Passed = $passed
        Failed = $failed
        Skipped = $skipped
        Diagnostic = $diagnostic
        ExitCode = $ExitCode
    }
}

function Invoke-PackageConsumerSuite {
    param(
        [Parameter(Mandatory)] [string] $SuiteResults
    )

    $packageProject = Join-Path $repositoryRoot 'src/AeroDB.Sable/AeroDB.Sable.csproj'
    $consumerProject = Join-Path $repositoryRoot 'tests/AeroDB.PackageConsumer.Tests/AeroDB.PackageConsumer.Tests.csproj'
    $fixtureConfig = Join-Path $repositoryRoot 'tests/AeroDB.PackageConsumer.Tests/NuGet.fixture.config'
    $temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) ('aerodb-package-consumer-' + [Guid]::NewGuid().ToString('N'))
    $feed = Join-Path $temporaryRoot 'feed'
    $isolatedPackages = Join-Path $temporaryRoot 'packages'
    $configurationFile = Join-Path $feed 'NuGet.config'
    $previousPackages = $env:NUGET_PACKAGES
    $exitCode = 1

    try {
        New-Item -ItemType Directory -Force -Path $feed, $isolatedPackages | Out-Null
        Copy-Item -LiteralPath $fixtureConfig -Destination $configurationFile

        $packArguments = @('pack', $packageProject, '--configuration', $Configuration, "-p:PackageOutputPath=$feed")
        if ($NoBuild) {
            $packArguments += '--no-restore', '--no-build'
        }
        & dotnet @packArguments | Out-Host
        if ($LASTEXITCODE -ne 0) {
            $exitCode = $LASTEXITCODE
        }
        else {
            $package = @(Get-ChildItem -LiteralPath $feed -Filter 'AeroDB.Sable.*.nupkg' |
                Where-Object { $_.Name -notlike '*.symbols.nupkg' -and $_.Name -notlike '*.snupkg' })
            if ($package.Count -ne 1) {
                throw "Expected exactly one AeroDB.Sable package in '$feed', found $($package.Count)."
            }

            $packageVersion = $package[0].BaseName.Substring('AeroDB.Sable.'.Length)
            $env:NUGET_PACKAGES = $isolatedPackages
            & dotnet restore $consumerProject --configfile $configurationFile --force-evaluate `
                "-p:SableTestPackageVersion=$packageVersion" | Out-Host
            if ($LASTEXITCODE -ne 0) {
                $exitCode = $LASTEXITCODE
            }
            else {
                & dotnet run --project $consumerProject --configuration $Configuration --no-restore `
                    "-p:SableTestPackageVersion=$packageVersion" -- `
                    --reflection --report-trx --results-directory $SuiteResults | Out-Host
                $exitCode = $LASTEXITCODE
            }
        }
    }
    finally {
        $env:NUGET_PACKAGES = $previousPackages
        if (Test-Path -LiteralPath $temporaryRoot) {
            Remove-IsolatedPackageRoot -Path $temporaryRoot
        }
    }

    [pscustomobject]@{ ExitCode = $exitCode }
}

if ($PackageConsumerOnly) {
    $suiteName = 'AeroDB.PackageConsumer.Tests'
    $suiteResults = Join-Path $runResults $suiteName
    New-Item -ItemType Directory -Path $suiteResults -Force | Out-Null
    Write-Host "Running $suiteName from a freshly packed, isolated local feed"
    $result = Invoke-PackageConsumerSuite -SuiteResults $suiteResults
    $summaryResult = Get-SuiteResult -SuiteName $suiteName -SuiteResults $suiteResults -ExitCode ([int]$result.ExitCode)
    exit [int]$summaryResult.ExitCode
}

$summary = [Collections.Generic.List[string]]::new()
$summary.Add('| Suite | Passed | Failed | Skipped | Exit code |')
$summary.Add('|---|---:|---:|---:|---:|')
$failedSuites = 0
$deferred = 0
if ($ClassifyDeferredWolverineDiagnostic -and @($projects | Where-Object BaseName -CEQ 'AeroDB.Tests').Count -ne 1) {
    throw 'Expected one AeroDB.Tests project with the Balanced leadership diagnostic.'
}
foreach ($project in $projects) {
    $suiteName = $project.BaseName
    $suiteResults = Join-Path $runResults $suiteName
    New-Item -ItemType Directory -Path $suiteResults -Force | Out-Null
    Write-Host "Running $suiteName"
    $arguments = @('run', '--project', $project.FullName, '--configuration', $Configuration)
    if ($NoBuild) { $arguments += '--no-build' }
    $arguments += @('--', '--reflection', '--report-trx', '--results-directory', $suiteResults)
    & dotnet @arguments
    $suiteExitCode = $LASTEXITCODE

    $suiteResult = Get-SuiteResult -SuiteName $suiteName -SuiteResults $suiteResults -ExitCode $suiteExitCode
    $passed = $suiteResult.Passed
    $failed = $suiteResult.Failed
    $skipped = $suiteResult.Skipped
    $suiteExitCode = $suiteResult.ExitCode
    if ($suiteResult.Diagnostic -eq 'Deferred') {
        $deferred++
        Write-Host '::warning title=Wolverine Balanced failover::The former leader kept running after lease loss. Clustered failover remains unsafe. The failure is retained in the test results.'
    }
    elseif ($suiteExitCode -ne 0) { $failedSuites++ }
    $summary.Add("| $suiteName | $passed | $failed | $skipped | $suiteExitCode |")
}

$suiteName = 'AeroDB.PackageConsumer.Tests'
$suiteResults = Join-Path $runResults $suiteName
New-Item -ItemType Directory -Path $suiteResults -Force | Out-Null
Write-Host "Running $suiteName from a freshly packed, isolated local feed"
$packageConsumerResult = Invoke-PackageConsumerSuite -SuiteResults $suiteResults
$suiteExitCode = [int]$packageConsumerResult.ExitCode
$suiteResult = Get-SuiteResult -SuiteName $suiteName -SuiteResults $suiteResults -ExitCode $suiteExitCode
$passed = $suiteResult.Passed
$failed = $suiteResult.Failed
$skipped = $suiteResult.Skipped
$suiteExitCode = $suiteResult.ExitCode
if ($suiteExitCode -ne 0) { $failedSuites++ }
$summary.Add("| $suiteName | $passed | $failed | $skipped | $suiteExitCode |")

$summary.Add('')
$summary.Add("$($projects.Count + 1) suites attempted. Blocking suite failures: $failedSuites. Deferred diagnostic failures: $deferred.")
if ($deferred) {
    $summary.Add('**Not all tests passed.** Wolverine Balanced failover failed after lease loss. Do not rely on clustered leadership. See AeroDB.Tests TRX for the failed assertion.')
}
$summaryText = $summary -join [Environment]::NewLine
Write-Host $summaryText
$summaryPath = Join-Path $ResultsDirectory 'test-suite-summary.md'
[IO.File]::WriteAllText($summaryPath, $summaryText)
if ($env:GITHUB_STEP_SUMMARY) {
    [IO.File]::AppendAllText($env:GITHUB_STEP_SUMMARY, $summaryText + [Environment]::NewLine)
}
exit $(if ($failedSuites -gt 0) { 1 } else { 0 })
