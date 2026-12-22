# AeroDB.TickerQ

**Preview persistence provider for stock TickerQ over Sable and SurrealDB.**
The [library](../../src/AeroDB.TickerQ/AeroDB.TickerQ.csproj) supports time jobs,
dependent steps and runtime cron definitions. Local NuGet packaging is enabled.
No application has switched its scheduler. Publication requires separate approval.

## Package boundary

Follow the separate integration package pattern used by
[AeroDB.WolverineFx](../../src/AeroDB.WolverineFx/AeroDB.WolverineFx.csproj).
Reference `AeroDB.Sable` and the public TickerQ provider contracts. Sable
must remain usable without TickerQ. Keep tenant scheduling rules, business
permissions, message dispatch and product data outside the provider.

The host composes this provider with the proposed `Aero.Scheduling`
library described in [Aero](https://github.com/microbian-systems/Aero)
at `.docs/scheduling.md`. Neither package needs a reference to the other.
Use a fixed host-owned store per scheduler partition. Scope every read,
write, uniqueness constraint and lease to that partition. A scheduler
application namespace alone does not enforce tenant isolation.

## Compatibility evidence

The baseline is [TickerQ.Utilities 11.6.0](https://www.nuget.org/packages/TickerQ.Utilities/11.6.0)
on .NET 11. [Upstream PR 874](https://github.com/Arcenox-co/TickerQ/pull/874)
added public [projection helpers](https://github.com/Arcenox-co/TickerQ/blob/46a85a06e509b5d757da05b76e116e8492594612/src/TickerQ.Utilities/Infrastructure/MappingExtensions.cs).
These project existing entities. The official MongoDB provider also has
friend assembly access. External providers cannot directly set internal
[time ticker fields](https://github.com/Arcenox-co/TickerQ/blob/46a85a06e509b5d757da05b76e116e8492594612/src/TickerQ.Utilities/Entities/TimeTickerEntity.cs)
such as status and lock holder.

The [external consumer tests](../../tests/AeroDB.TickerQ.Tests/ExternalEntityTests.cs)
exercise [source-generated JSON support](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/immutability#non-public-members-and-property-accessors)
with reflection fallback disabled. All eight Release cases passed on .NET 11
with TickerQ.Utilities 11.6.0. They cover internal job and base setters,
terminal states, cron definitions and occurrences, all four public projection
helpers, invalid acquisition tokens and a partition boundary. The typed
terminal-state projection keeps request bytes outside the JSON mapping.

**Partition warning.** Time jobs and cron definitions inherit a
[JSON-ignored application namespace key](https://github.com/Arcenox-co/TickerQ/blob/46a85a06e509b5d757da05b76e116e8492594612/src/TickerQ.Utilities/Entities/BaseEntity/BaseTickerEntity.cs).
Persist the partition independently. Verify it against the fixed store and
bind the trusted partition to the restored entity before returning it.
Never accept the deserializer's default as authorization. Test mismatched
partitions with identical job IDs whenever changing the store.

## Hosting and recovery

Set the Sable namespace and database from trusted host configuration.
Call `TickerSchema.Configure(options)` before initializing the store.
Use a separate store for each tenant boundary. The application namespace
separates scheduler rows within the store. It does not grant tenant access.

```csharp
services.AddTickerQ(options =>
{
    options.UseApplicationNamespace("billing")
        .UseReconciliationEpoch(1)
        .UseLicense(certificatePath)
        .IgnoreSeedDefinedCronTickers();
});
services.UseSableTickerStore(initializedStore);
// Register functions with MapTicker before building the host.
// Call host.UseTickerQ() before starting the host.
```

The host owns store disposal. Increase the explicit epoch for changed
startup inputs. Reconciliation validates dependency graphs before activation.
The job table stores indexed due times, lease expiries and unique schedule
slots. Request bytes are stored independently of the serialized metadata.
The epoch table holds the generation and checkpoint. Writes check the
activation generation in the same transaction as the job update.
Activation, acquisition, lease transitions and maintenance retry confirmed
write conflicts with fresh reads. Checkpoints are opaque. A competing
checkpoint update wins over a stale retry. Older nodes can observe a higher
epoch but cannot claim work in it. Deletes check each observed row version
inside the save transaction. An unknown commit outcome or a failed callback
after commit propagates to the caller.

Workers check the owner, acquisition token and expiry. An expired queued
job returns to idle. Running jobs follow the stale policy and restart
budget. Use unique execution owner IDs and synchronized UTC clocks.
Recovery can repeat an external action after a crash. Keep receipts and
outbox semantics in the consuming workflow.

## Operating the provider

- Each worker publishes its own heartbeat. A cancellation request targets a
  specific owner and acquisition token. TickerQ signals the local cancellation
  token on that worker. The handler must observe it. A queued command alone
  does not establish that an operation stopped.
- A time job may have dependent children. A child uses its parent's terminal
  result and the root's current lease. If the worker disappears after parent
  completion, recovery closes unfinished steps as cancelled. Review those
  steps before manually scheduling replacement work.
- Use the TickerQ policy manager for policy validation. The store normalizes
  policy names, checks versions and rejects deletion of referenced policies.
  For bounded catch-up set `CatchUpMode = CronCatchUpMode.RunLatest`,
  `MissedExecutionAction = MissedExecutionAction.Skip` and a positive
  `MaximumLateness`. Retain occurrence history beyond this window.
- Retention uses the status-specific cutoff and UTC execution time. A
  chain stays intact if a step is still leased, lacks an execution time,
  is newer than the cutoff or falls outside the configured status windows.
  Cron cleanup removes occurrences and keeps definitions.
- Execution log archives require explicit `PersistToDatabase` and a
  `Redact` callback in `ConfigureExecutionLogs`. TickerQ applies the callback
  before encoding. Use safe function and category names. Keep credentials
  and user data out of logs and exceptions. Redacting log messages does
  not sanitize arbitrary exception text stored in job metadata.

## Reproducing the tests

From AeroDB, set `AERODB_TICKERQ_LICENSE` to the path of a local offline
certificate for the registration and server tests. Keep the certificate out of Git.
Run `dotnet run -c Release --project tests/AeroDB.TickerQ.Tests`. The
server test is opt-in and skips during the ordinary embedded run.
Use server-backed SurrealDB for hosted schedulers. The 1.0.1 embedded
driver can complete an already-cancelled native request during shutdown
and terminate the process. The embedded suite verifies registration,
acquisition and storage without background polling. The server probe
exercises actual dispatch, cancellation, graceful shutdown and restart.

With explicit approval for two temporary tables in the existing Docker
pilot probe, run the following from PowerShell after building Release.

```powershell
./tests/AeroDB.TickerQ.Tests/verify-pilot.ps1 -UsePilotProbe -LicensePath $env:AERODB_TICKERQ_LICENSE
```

The script checks the existing namespace, database and marker table,
then uses a random table prefix. Two independent server connections
compete for one cron slot and pause saves while a second writer refreshes
a heartbeat or log, leases a child, or deletes a referenced policy.
These races need the server because the embedded engine serializes writes.
The script also exercises startup and activation on separate connections,
stops its seed process while a synthetic lease is held, advances the test
clock and explicitly invokes recovery in a new process. A real TickerQ
host runs a dependent pair, processes a remote cancellation and catches
up the latest missed cron slot. Another host restart checks for replay.
The script removes only its two
tables and verifies the original inventory in a `finally` block.

### Local NuGet verification

Use a unique preview version for each build so a local cache cannot hide
changes. Pack Sable and TickerQ with the same version. The example assumes
normal Release build outputs and a local NuGet source for dependencies.

```powershell
$version = "0.0.0-local.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))"
$project = 'tests/AeroDB.TickerQ.Tests/AeroDB.TickerQ.Tests.csproj'
$cache = (dotnet nuget locals global-packages --list) -replace '^global-packages: ', ''
foreach ($name in 'AeroDB.Sable','AeroDB.TickerQ') {
    dotnet pack "src/$name/$name.csproj" -c Release --no-build "-p:PackageVersion=$version" "-p:Version=$version"
    if ($LASTEXITCODE) { throw "Failed to pack $name" }
}
try {
    $mode = "-p:TickerQProviderTestVersion=$version"
    dotnet restore $project $mode --source "$PWD/src/AeroDB.TickerQ/bin/Release" --source "$PWD/src/AeroDB.Sable/bin/Release" --source $cache
    if ($LASTEXITCODE) { throw "Package restore failed" }
    dotnet build $project -c Release $mode --no-restore
    if ($LASTEXITCODE) { throw "Package build failed" }
    dotnet tests/AeroDB.TickerQ.Tests/bin/Release/net11.0/AeroDB.TickerQ.Tests.dll --no-ansi --progress off
    if ($LASTEXITCODE) { throw "Package tests failed" }
} finally {
    dotnet restore $project --source $cache
}
```

Check the test assembly's `.deps.json` for package entries for both libraries.
The Docker script tests the last compiled assembly. Pass `-SkipLoad` for a
restart and capability check without the sustained 100-job workload.
Build the test project normally again to return to project outputs.

## Scope and production qualification

The epoch fence can cause contention between unrelated writes within a
partition. The provider serializes local lease mutations and retries only
known transaction conflicts. Dashboard predicates and pagination materialize one category
in memory. A 100-job probe measures pairs of competing claims followed by
start and completion, one pair at a time. It does not measure maximum
throughput. On the local Docker pilot the 100-job run took 30.44 seconds
with a paired acquisition p95 of 164.22 ms. This includes client and
database round trips. Measure a representative workload with production hardware
and data before choosing node counts. Large backlogs, long soaks, abrupt
network loss during commit and clock skew still need qualification.
Use a newly provisioned provider schema. Existing experimental tables
need an explicit migration before these new indexes and fields are used.
Unsupported features include automatic epochs, declarative seeds, recurring
chains, in-progress branch groups, graph replacement, on-demand chain
retry and parent-result publication.

## Verification checklist

1. **External consumer proof.** Implement the public
   [persistence contract](https://github.com/Arcenox-co/TickerQ/blob/46a85a06e509b5d757da05b76e116e8492594612/src/TickerQ.Utilities/Interfaces/ITickerPersistenceProvider.cs)
   against matching official packages. Verify round trips for time jobs,
   cron definitions and occurrences, including native request bytes, UTC
   times, ownership tokens, retries and terminal states. Test a real
   scheduler startup and dispatch. Some default methods return no work.
2. **Schema and acquisition.** Use typed Sable records, unique occurrence
   keys and indexed due-time queries. Claim jobs atomically. Require the
   current acquisition token for transitions, renewal and completion.
   Verify exactly one winner across independent connections.
3. **Startup and recovery.** Scheduling hosts require durable activation
   epochs. See the [startup validator](https://github.com/Arcenox-co/TickerQ/blob/46a85a06e509b5d757da05b76e116e8492594612/src/TickerQ/Src/BackgroundServices/TickerQReconciliationActivationCapabilityValidator.cs).
   Implement `SupportsReconciliationActivationEpoch` and its operations.
   Persist startup fingerprints for automatic epochs or configure
   `UseReconciliationEpoch` explicitly. Both paths need stored epochs.
   Implement lease renewal, generation checks and stale-job recovery before
   advertising `SupportsLeaseBasedRecovery`. Kill a worker, recover its job
   on a second node and reject late writes from the first.
4. **Capability tests.** Qualify `ITickerQClusterControlStore` for node
   state and cross-node cancellation, `SupportsRetention` for pruning,
   `ITickerExecutionLogPersistence` for redacted logs and `ISchedulePolicyStore`
   for policies. Test cron catch-up, acknowledged terminal updates and
   dashboard queries separately. Advertise only verified capabilities.
5. **Operational qualification.** Test transaction rollback, ambiguous
   commits, competing hosts, restart during reconciliation, clock changes,
   isolation and contention against a real SurrealDB server. Measure
   acquisition latency, backlog, lock conflicts and recovery throughput.
   Use the official MongoDB and EF Core providers as behavioral references.

TickerQ job state cannot establish whether a remote side effect succeeded.
Keep business receipts, idempotency and the transactional outbox in the
application workflow. Require separate host approval before migration.
