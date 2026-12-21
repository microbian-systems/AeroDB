[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $env:RETENTION_OUTPUT -or -not $env:RETENTION_LOGS) {
    throw 'Run through the machine-local verification-retention launcher.'
}
New-Item -ItemType Directory -Path $env:RETENTION_OUTPUT, $env:RETENTION_LOGS -Force | Out-Null
$auditRepository = Split-Path $PSScriptRoot -Parent
$auditProject = Join-Path $PSScriptRoot 'DiagnosticProbe.csproj'
$auditGraph = Join-Path $env:RETENTION_OUTPUT 'probe'
$auditBaseline = 'D:/proj/microbians/ContractorAI/artifacts/aerodb-binary-20261021-06/full-required-write-02/graph/bin/AeroDB.Tests/release'
Push-Location $PSScriptRoot
try {
    & dotnet build $auditProject -c Release --disable-build-servers -m:1 "-p:ArtifactsPath=$auditGraph" -p:UseArtifactsOutput=true *> (Join-Path $env:RETENTION_LOGS 'probe-build.log')
    if ($LASTEXITCODE -ne 0) { throw 'Diagnostic compile failed; inspect managed build log.' }
    $auditOutput = Join-Path $auditGraph 'bin/DiagnosticProbe/release'
    $auditNativeTarget = Join-Path $auditOutput 'runtimes/win-x64/native'
    New-Item -ItemType Directory -Path $auditNativeTarget -Force | Out-Null
    foreach ($auditLibrary in @('surreal_memory.dll', 'surreal_surrealkv.dll')) {
        Copy-Item -LiteralPath (Join-Path $auditBaseline "runtimes/win-x64/native/$auditLibrary") -Destination (Join-Path $auditNativeTarget $auditLibrary)
    }
    & dotnet exec (Join-Path $auditOutput 'DiagnosticProbe.dll') *> (Join-Path $env:RETENTION_LOGS 'probe-runtime.log')
    if ($LASTEXITCODE -ne 0) { throw 'Diagnostic execution failed; inspect managed runtime log.' }
    Get-Content -LiteralPath (Join-Path $env:RETENTION_LOGS 'probe-runtime.log')
} finally {
    Pop-Location
}
