# AeroDB.TickerQ

**Proposed optional provider for stock TickerQ over Sable and SurrealDB.**
The intended project and package name is `AeroDB.TickerQ`. No provider has
been implemented or enabled. The first milestone is a compatibility proof.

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

An in-memory check with ordinary System.Text.Json deserialization populated
status, lock holder, creation and update timestamps, lock time and retry
count. This proves only that those fields can be read from synthetic JSON.
Verify [source-generated JSON support](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/immutability#non-public-members-and-property-accessors)
in an independent assembly with reflection fallback disabled. Measure
allocations and throughput before choosing this mapping for hot paths.
If the public API cannot reproduce the required state, document the gap
and retain the existing clock. Avoid a fork or private-access workaround.

## Implementation and verification order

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
