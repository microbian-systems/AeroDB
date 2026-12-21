# Exercise only the existing ContractorAI persistence probe. Do not create a
# namespace/database, contact an external host, or use application permissions.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$LicensePath, [switch]$SkipLoad,
      [Parameter(Mandatory)][switch]$UsePilotProbe,
      [ValidateSet('Debug','Release')][string]$Configuration='Release')
$ErrorActionPreference='Stop'
if (!$UsePilotProbe) { throw 'Explicit pilot probe opt-in required.' }
$assembly = Join-Path $PSScriptRoot "bin/$Configuration/net11.0/AeroDB.TickerQ.Tests.dll"
if (!(Test-Path -LiteralPath $assembly -PathType Leaf)) { throw 'Build AeroDB.TickerQ.Tests first.' }
$name='contractorai-local-pilot-surrealdb-1'
$instance=(docker inspect $name | ConvertFrom-Json)[0]
if (!$instance.State.Running -or $instance.Name -cne "/$name" -or
    '18002' -notin $instance.NetworkSettings.Ports.'8000/tcp'.HostPort) { throw 'Expected the existing local pilot.' }
function Get-ProbeArgument([string]$flag) {
    $i=[array]::IndexOf($instance.Config.Cmd,$flag)
    if ($i -lt 0 -or $i+1 -ge $instance.Config.Cmd.Length) { throw 'Missing local login.' }
    $instance.Config.Cmd[$i+1]
}
$user=Get-ProbeArgument '--user'
$password=Get-ProbeArgument '--pass'
if (!$user -or !$password -or "$user$password" -match '[^\x20-\x7e]') { throw 'Unsupported login format.' }
$auth=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("${user}:$password"))
$headers=@{ Authorization="Basic $auth"; Accept='application/json' }
function Invoke-ProbeStatement([string]$sql) {
    $result=Invoke-RestMethod -NoProxy -MaximumRedirection 0 -TimeoutSec 10 -Method Post -Uri 'http://127.0.0.1:18002/sql' -Headers $headers -ContentType 'text/plain' -Body $sql
    if ($result.Count -ne 1 -or $result[0].status -cne 'OK') { throw 'Probe verification failed.' }
    $result[0].result
}
if ('local_pilot_probe' -cnotin (Invoke-ProbeStatement 'INFO FOR ROOT').namespaces.PSObject.Properties.Name) { throw 'Missing probe namespace.' }
$headers['surreal-ns']='local_pilot_probe'
if ('persistence' -cnotin (Invoke-ProbeStatement 'INFO FOR NS').databases.PSObject.Properties.Name) { throw 'Missing probe database.' }
$headers['surreal-db']='persistence'
$before=(Invoke-ProbeStatement 'INFO FOR DB').tables.PSObject.Properties.Name
if ('pilot_marker' -cnotin $before) { throw 'Not the pilot persistence probe.' }
$suffix=[Guid]::NewGuid().ToString('N')
$owned=@("tq_${suffix}_job","tq_${suffix}_epoch")
if (@($owned | Where-Object { $_ -cin $before }).Count) { throw 'Table collision.' }
$license = (Resolve-Path -LiteralPath $LicensePath).ProviderPath
function Invoke-TickerPhase([string]$phase) {
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    foreach ($arg in @($assembly,'--treenode-filter','/*/*/ProviderTests/Pilot','--output','Detailed','--no-ansi','--progress','off')) {
        $info.ArgumentList.Add($arg)
    }
    $info.Environment['AERODB_TICKERQ_PROBE']=$suffix
    $info.Environment['AERODB_TICKERQ_PHASE']=$phase
    $info.Environment['AERODB_TICKERQ_LOAD']=if ($SkipLoad) { 'off' } else { 'on' }
    $info.Environment['AERODB_TICKERQ_LICENSE']=$license
    $process=[Diagnostics.Process]::Start($info)
    try {
        $err=$process.StandardError.ReadToEndAsync()
        $process.StandardInput.WriteLine($user)
        $process.StandardInput.WriteLine($password)
        $process.StandardInput.Close()
        $log=[Text.StringBuilder]::new()
        $timer=[Diagnostics.Stopwatch]::StartNew()
        while ($timer.Elapsed.TotalSeconds -lt 180) {
            $next=$process.StandardOutput.ReadLineAsync()
            if (!$next.Wait([TimeSpan]::FromSeconds(150))) { break }
            $line=$next.Result
            if ($null -eq $line) { break }
            $null=$log.AppendLine($line)
            if ($line -cmatch '^TQ occurrence [a-zA-Z]+ offsetMinutes=[0-9.,-]+$') { Write-Output $line }
            if ($line -cmatch '^TQ load jobs=\d+ seconds=[0-9.]+ p95_ms=[0-9.]+ jobs_per_second=[0-9.]+$') { Write-Output $line }
            if ($line -cmatch '^TQ paired claims n=10 p50=[0-9.]+ms max=[0-9.]+ms$') { Write-Output $line }
            if ($phase -eq 'seed' -and $line -ceq 'TQ ready') {
                $process.Kill()
                $process.WaitForExit()
                Write-Output 'Verified competing claims, isolation and lease checks. Stopped the synthetic worker mid-job.'
                return
            }
        }
        if (!$process.WaitForExit(5000)) { throw 'Test worker timeout.' }
        $null=$log.AppendLine($err.Result)
        if ($process.ExitCode -or !$log.ToString().Contains("TQ $phase passed")) {
            [regex]::Matches($log.ToString(),'\w+Exception|\w+\.cs:(?:line )?\d+|[Ii]nvalid query|[Uu]nexpected token') |
                ForEach-Object Value | Select-Object -Unique -First 16
            throw "TickerQ $phase failed."
        }
        Write-Output "TickerQ $phase passed."
    } finally {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
}
try {
    Invoke-TickerPhase seed
    Invoke-TickerPhase execute
    Invoke-TickerPhase verify
} finally {
    $after=(Invoke-ProbeStatement 'INFO FOR DB').tables.PSObject.Properties.Name
    foreach($table in $owned) {
        if ($table -cin $after -and $table -cnotin $before) { $null=Invoke-ProbeStatement "REMOVE TABLE $table" }
    }
    $recheck=(Invoke-ProbeStatement 'INFO FOR DB').tables.PSObject.Properties.Name
    if (Compare-Object @($before) @($recheck)) { throw 'Probe table inventory changed. Inspect before continuing.' }
    Write-Output 'Verified original pilot probe table inventory.'
}
