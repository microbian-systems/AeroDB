[CmdletBinding()]
param([switch]$Candidate, [switch]$AlsoProbe)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $env:RETENTION_OUTPUT -or -not $env:RETENTION_LOGS) { throw 'Use the verification-retention launcher.' }
New-Item -ItemType Directory -Path $env:RETENTION_OUTPUT, $env:RETENTION_LOGS -Force | Out-Null
$auditRepository = Split-Path $PSScriptRoot -Parent
$auditGraph = Join-Path $env:RETENTION_OUTPUT 'focused'
$auditPackages = Join-Path $auditRepository 'artifacts/packages'
$auditBaseline = 'D:/proj/microbians/ContractorAI/artifacts/aerodb-binary-20261021-06/full-required-write-02/graph/bin/AeroDB.Tests/release'
$auditFeed = 'D:/proj/microbians/ContractorAI/artifacts/stock-wolverine-20261018-01/packages'
$auditSable = Join-Path $auditBaseline 'AeroDB.Sable.dll'
$auditCommon = @('-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$auditGraph", "-p:RestorePackagesPath=$auditPackages")
Push-Location $PSScriptRoot
try {
    if ($Candidate) {
        & dotnet build (Join-Path $PSScriptRoot 'SableCandidate.csproj') -c Release --disable-build-servers -m:1 @auditCommon *> (Join-Path $env:RETENTION_LOGS 'candidate-build.log')
        if ($LASTEXITCODE -ne 0) { throw 'Candidate compilation failed.' }
        $auditSable = Join-Path $auditGraph 'bin/SableCandidate/release/AeroDB.Sable.dll'
    }
    & dotnet restore (Join-Path $PSScriptRoot 'FocusedTests.csproj') --source $auditFeed @auditCommon *> (Join-Path $env:RETENTION_LOGS 'focused-restore.log')
    if ($LASTEXITCODE -ne 0) { throw 'Focused restore failed.' }
    & dotnet build (Join-Path $PSScriptRoot 'FocusedTests.csproj') -c Release --no-restore --disable-build-servers -m:1 @auditCommon "-p:SableAssemblyPath=$auditSable" *> (Join-Path $env:RETENTION_LOGS 'focused-build.log')
    if ($LASTEXITCODE -ne 0) { throw 'Focused compilation failed.' }
    $auditOutput = Join-Path $auditGraph 'bin/FocusedTests/release'
    if ((Get-FileHash -LiteralPath $auditSable).Hash -ne (Get-FileHash -LiteralPath (Join-Path $auditOutput 'AeroDB.Sable.dll')).Hash) {
        throw 'Focused runner did not receive the selected Sable assembly.'
    }
    $auditNativeTarget = Join-Path $auditOutput 'runtimes/win-x64/native'
    New-Item -ItemType Directory -Path $auditNativeTarget -Force | Out-Null
    foreach ($auditLibrary in @('surreal_memory.dll', 'surreal_surrealkv.dll')) {
        Copy-Item -LiteralPath (Join-Path $auditBaseline "runtimes/win-x64/native/$auditLibrary") -Destination (Join-Path $auditNativeTarget $auditLibrary)
    }
    & dotnet exec (Join-Path $auditOutput 'AeroDB.Tests.dll') --reflection --report-trx --results-directory (Join-Path $env:RETENTION_OUTPUT 'results') --maximum-parallel-tests 1 --minimum-expected-tests 78 --output Detailed --timeout 3m *> (Join-Path $env:RETENTION_LOGS 'focused-runtime.log')
    $auditExit = $LASTEXITCODE
    Get-Content -LiteralPath (Join-Path $env:RETENTION_LOGS 'focused-runtime.log') -Tail 18
    if ($AlsoProbe) {
        & (Join-Path $PSScriptRoot 'Run-Diagnostic.ps1')
    }
    exit $auditExit
} finally { Pop-Location }
