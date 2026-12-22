[CmdletBinding()]
param([Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$null = & "$PSScriptRoot/Get-ReleaseVersion.ps1" -Tag "v$Version"
Push-Location "$PSScriptRoot/.."
try {
    $project = 'tests/AeroDB.TickerQ.Tests'
    dotnet test --project "$project/AeroDB.TickerQ.Tests.csproj" -c Release `
        "-p:TickerQProviderTestVersion=$Version" "-p:RestoreAdditionalProjectSources=$PWD/build/nupkgs" `
        -- --minimum-expected-tests 43
    if ($LASTEXITCODE) { throw 'TickerQ package consumer tests failed.' }
    $deps = Get-Content "$project/bin/Release/net11.0/AeroDB.TickerQ.Tests.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($id in 'AeroDB.TickerQ','AeroDB.Sable') {
        $archive = "$PSScriptRoot/nupkgs/$id.$Version.nupkg"
        $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA512).Hash
        $digest = 'sha512-' + [Convert]::ToBase64String([Convert]::FromHexString($hash))
        $library = $deps.libraries["$id/$Version"]
        if ($library.type -cne 'package' -or $library.sha512 -cne $digest) {
            throw "Expected the $id $Version package in the consumer."
        }
    }
} finally {
    Pop-Location
}
