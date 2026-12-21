# ContractorAI regression audit — isolated working baseline

## Scope and isolation

- Worktree: `D:/proj/microbians/ContractorAI-AeroDB-regression-20261021`.
- Branch: `hotfix/aerodb-regression-audit-20261021`.
- Base commit: `24e829da66703352ecb8530e905b63b97d608002`.
- Original checkout remains on `hotfix/wolverine-sable-outbox`; no branch switch,
  staging, commit, push, live service change or parent gitlink update is authorized.
- Baseline includes the original checkout's 43 tracked modified files and 19
  untracked source/test files. Copies were verified before/after transfer.
- Tracked patch SHA-256:
  `2C73DFFE8BF1BAEC9DA8A28AAE8EE079C82B8925E7F942088A2CA1B9B47A6B0E`.
- Recovery snapshot (not a commit): sibling
  `ContractorAI-AeroDB-regression-20261021.snapshot`.
- Third-party source, including surrealdb.net and Wolverine, is read-only.

## Recorded baseline, not a new run

Receipt: original ContractorAI checkout's
`artifacts/aerodb-binary-20261021-06/full-required-write-02/results.json`.

| Group | Failing cases | Initial attribution |
|---|---:|---|
| Embedded cancellation/disposal | 21 | Direct driver reproduction exists; preserve cancellation/shutdown semantics. |
| Transaction LIVE notifications | 12 | Direct RPC reproduction and server-side broker diagnosis exist; not established as a .NET driver defect. |
| View and aggregate queries | 2 | Checked responses expose errors hidden by weak old tests; root cause still under investigation. |
| Tenant-scoped messaging startup | 1 | Checked cleanup exposes a database error; investigate session/schema binding. |
| Wolverine leader/agent fencing | 1 | New fault injection exposes dual active agents after authority loss; no upstream source edits. |

All eight owning projects were attempted: 2,853 passed, 37 failed, zero skipped.
PackageConsumer failed compilation separately; it is not included in the 37.
The latest checked-write repair added no remaining failing test names compared
with the preceding recorded working baseline. This is not proof that earlier
ContractorAI changes introduced no regressions.

## Investigation and acceptance

1. Reproduce the three owned query/startup failures without touching live data.
2. Capture underlying database diagnostics, not only EnsureAllOks exceptions.
3. Strengthen weak assertions before repairing a query or fixture.
4. Compare equivalent scenarios against historical implementations in an
   identical environment. A historical pass without executed assertions is
   not a valid green baseline.
5. Preserve separate upstream reproductions and assess product impact. Do not
   skip, weaken transactions, swallow cancellation or call known failures green.
6. Run focused regressions after each repair and all owning suites at the final
   gate. Any unrun comparison or suite remains explicitly unverified.

New diagnostic/build outputs use the machine-local verification-retention
launcher and dedicated output paths. Original receipts, native binaries and
package caches are read-only inputs; do not reuse their output directories.

## First reproduced causes and test-first candidate

Synthetic embedded diagnostics (`artifacts/audit-20261021-04/logs/probe-runtime.log`)
reproduced both original query failures without Wolverine or external services:

- The aggregate SQL lacked `GROUP ALL`; `math::sum(amount)` received an individual
  number instead of an aggregate array. The same SQL with `GROUP ALL` succeeded.
- The non-grouped raw view omitted `id`. The pinned native engine returned
  `select results did not contain a record id`, and EnsureViewAsync ignored that
  failed response. A subsequent read therefore reported a missing table.
- The diagnostic identifies the embedded engine's Rust source as
  `surrealdb-core-3.0.5`. Do not equate this with the disposable network server's
  3.2.5 version recorded by the original full sweep.

History attribution: the aggregate execution construction predates ContractorAI
hardening (June 2026); its checked-response call was added in `6a9de67` on
October 18. The view fixture was last changed in July. This establishes that
those source defects/weak assertions are older than the latest checked-write
repair; it does not prove historical engine versions behaved identically.

The corrected RED run (`artifacts/audit-20261021-06-red`) compiled successfully
and executed all 31 focused cases: 25 passed, six failed, zero skipped. Failures
are the two original queries plus four added assertions for ungrouped count,
filtered totals, numeric aggregates and failed view initialization. Three new
controls passed: explicit grouping, field-only projections and valid id-bearing
materialized-view results. An earlier diagnostic test draft had two invalid
expectations; they were corrected before production changes and are not claimed
as regression proof.

Candidate changes, isolated here only:

- Track built-in aggregate columns and emit GROUP ALL when no explicit grouping
  exists. Field-only and raw expressions are not parsed or silently rewritten.
- Check view initialization responses through the existing schema error helper.
- Preserve ids in projection-view fixtures, assert actual records/totals, and
  remove assertions which accepted empty results after hidden errors.

The `.audit/` projects intentionally compile the bounded Sable candidate and test
subset against the full receipt's frozen dependency binaries. They do not build
or modify third-party source. Hash checking ensures the runner loads the chosen
Sable assembly. This is focused diagnostic verification, not a replacement for
the normal project graph, source-generator tests, package-consumer build or full
owning-suite gate. Candidate build attempts and harness setup failures remain in
their own managed logs; they are not reported as passing runs.

## First focused GREEN and remaining gate

`artifacts/audit-20261021-09-candidate` compiled the bounded candidate and focused
tests successfully, then executed **31 passed / zero failed / zero skipped**.
The test runner's Sable DLL was hash-checked against the selected candidate.
There is one pre-existing nullable warning in JsonElementCborConverter.cs; the
focused test build has no warnings. This is not a full owning-suite result.

| Requirement | Concrete focused evidence |
|---|---|
| Correct ungrouped aggregation | `Ungrouped_aggregate_returns_one_filtered_total_not_a_database_error`, `Count_without_explicit_grouping_returns_one_total`, `Ungrouped_numeric_aggregates_return_totals_and_extrema` |
| Preserve explicit grouping and ordinary projection semantics | `Explicit_grouping_is_preserved`, `Field_only_projection_keeps_individual_rows` |
| Surface failed view definitions | `Invalid_view_definition_is_reported_before_a_later_missing_table_read` |
| Preserve materialized view ids and actual filtered records | `Valid_projection_view_preserves_ids_and_filter_results`, `View_Integration_WithWhere` |
| Correct old aggregate result fixture | `AggregateQuery_WithWhere` now uses a result DTO with actual count/total fields and asserts both values |
| Create the source before defining an initialization-time view | `DocumentStore_Initialize_WithRawView` registers the source mapping and checks that the resulting view is queryable |

The GREEN round also exposed and corrected two older fixture assumptions:
default aggregate deserialization into an entity without the aggregate fields,
and a store-initialization view defined before its source table existed.

The follow-up baseline diagnostic in the same managed run reproduced the tenant
cleanup failure without a Wolverine runtime. DatabasePerTenant initialization
deliberately leaves the root client unbound; schema initialization binds only its
forked session. Cleanup through the unbound root returns `Specify a namespace to
use` for each statement. The legacy host fixture manually shares that client with
the message store. The subsequent fixture repair and normal owned-source results
are recorded below; this earlier 31-case pass alone did not verify them.

A complete historical build in an identical environment has not been performed.
The direct reproductions and source-history evidence support the classifications,
but do not justify declaring every earlier ContractorAI change regression-free.
No commits, pushes, merges, pins or live activation occurred in this audit.

## Legacy messaging fixture: RED, correction, GREEN

`artifacts/audit-cleanup-20261022-01-red` executed 34 focused cases: 32 passed,
two failed. The new cases exercise the actual legacy fixture setup without
starting Wolverine, so a later embedded-driver cancellation failure cannot hide
the earlier database-selection problem.

- `Fixture_binds_the_message_root_before_solo_cleanup` runs once for Single and
  once for DatabasePerTenant; the latter initially failed.
- `Opening_tenant_sessions_does_not_rebind_the_message_root` initially failed:
  the old factory returned the same mutable client handle for every tenant.

Binding the root handle alone was insufficient (intermediate run `02-green` was
33 passed / one failed despite its directory name). The corrected fixture uses
independent client sessions over the same embedded engine, matching TestHarness.
The messaging root handle stays in its control database while document/tenant
handles change their own selections. This changes only the legacy test fixture,
not Sable's production tenant routing or Wolverine's cancellation behavior.

`artifacts/audit-cleanup-20261022-03-green`: **34 passed / zero failed / zero
skipped**. The original hosted case must still be evaluated separately: repairing
startup does not repair the embedded driver's later shutdown callbacks.

## Broader source build and newly exposed view fixtures

The invocation-only `.audit/NormalGraph.targets` hook compiles the actual owned
projects, source generators and analyzers. It replaces third-party driver project
references with unchanged binaries from the original full receipt. It does not
initialize, compile, edit or adopt a new driver. Stock Wolverine remains 6.17.1.
Locks, caches, outputs and disposable database resources are isolated; normal
project manifests and tracked package locks are unchanged.

Early bridge attempts failed restore/reference evaluation and are not green
product evidence. The first full attempt (`audit-normal-20261022-05-full`) ran the
entire 2,606-case core suite: 2,579 passed / 27 failed / zero skipped. Its analyzer,
configuration and F# build blockers were missing transitive frozen references in
the audit hook; they were not product regressions. The corrected hook runs those
suites in the following replay.

That first full core run exposed four additional fixtures that had previously
passed despite failed view definitions:

- `DocumentStore_Initialize_WithViews_CreatesViewTables`;
- `DocumentStore_Initialize_WithMultipleViews_AllCreated`;
- `DocumentStore_Initialize_ViewIdempotent_DoesNotThrowOnReinit`;
- `SchemaManager_EnsureViewAsync_AggregateView_CreatesView`.

The first three omitted the source-table mappings. The aggregate fixture seeded
PascalCase fields but queried snake_case fields, cast a collection as a scalar,
and accepted ignored responses/selected exceptions. Fixtures now register their
sources, use matching field names and aggregate expressions, and check real
filtered rows/counts/averages. Driver-level CBOR results use explicit test DTO
field mappings. Two intermediate assertion drafts failed in the test reader;
neither is claimed as a Sable regression or a successful GREEN run.

`artifacts/audit-views-20261022-03-verify` compiled the bounded candidate and all
78 focused view, aggregate and cleanup cases: **78 passed / zero failed / zero
skipped**. No cancellation suppression, transaction weakening or expected-failure
skip was introduced.

### Upstream boundaries remain distinct

- Embedded cancellation: the independently recorded completed-query/cancel probe
  throws a disposed `CancellationTokenSource` from the pinned embedded .NET
  driver. The driver pin is unchanged; earlier safe-check/cancellation
  propagation changes can expose this latent callback-lifetime problem. They do
  not establish that every earlier shutdown failure was present under old code.
- Transaction LIVE notifications: direct RPC comparison in
  `ci-and-full-suite-verification.md` distinguishes auto-commit and SQL-contained
  transactions from RPC-managed begin/query/commit. The latter loses notifications
  below Sable, with server notification-broker evidence. Do not describe these 12
  cases as a proven .NET driver defect. Stock server 3.2.5 is used here; the local
  server hotfix described in that earlier document is not adopted or verified by
  this audit.
- Stock Wolverine's leader/agent fencing fault-injection test remains a separate
  package-level risk. Previously withdrawn Wolverine changes are not restored.
- Published-package consumption is a separate gate. The default package-consumer
  project intentionally uses NuGet 0.0.9.7-alpha, whose published API lacks the
  current `MetadataRegistry.TryMaterialize`. Do not turn that PackageReference
  into a source reference to conceal the packaging/release mismatch.

The test executables use .NET SDK 10.0.402 / runtime 10.0.13 on Windows. Embedded
native binaries identify SurrealDB core 3.0.5; the disposable network server is
Docker SurrealDB 3.2.5. The server container is unique per run and removed only
after its owner label is checked. Port 8000's retained database is not touched.

## Final owning-suite replay, 2026-10-22 UTC

Receipt: `artifacts/audit-normal-20261022-06-final/graph/results.json`.
This run uses the corrected verification hook and the final nine-path candidate.
The core project was built after the last fixture edits; its running binaries
were never rebuilt or replaced during execution. All eight owning test projects
were attempted; seven compiled, discovered and executed every discovered case.

| Owning test project | Passed | Failed | Skipped | Gate |
|---|---:|---:|---:|---|
| AeroDB.Analyzers.Tests | 27 | 0 | 0 | Passed |
| AeroDB.AspNetIdentity.Tests | 137 | 0 | 0 | Passed |
| AeroDB.IntegrationTests | 4 | 12 | 0 | Transaction LIVE failures |
| AeroDB.PackageConsumer.Tests | 0 | 0 | 0 | Build-blocked, not executed |
| AeroDB.Sable.Configuration.Tests | 10 | 0 | 0 | Passed |
| AeroDB.Sable.FSharp.Tests | 9 | 0 | 0 | Passed |
| AeroDB.Sable.Server.Tests | 95 | 0 | 0 | Passed |
| AeroDB.Tests | 2,583 | 23 | 0 | Embedded cancellation and stock Wolverine |
| Executed total | **2,865** | **35** | **0** | **Not green** |

All **2,900** discovered cases in the seven executable projects ran. The blocked
package consumer is not a skipped test and is not included in that denominator.
This is full owning-suite verification with frozen third-party binary inputs,
not a claim that every third-party project or a published release graph built.

The machine-readable `verification-summary.json`, `failed-tests.json` and
`original-failure-comparison.json` in that same graph directory record every
failure and compare the original 37 cases by name:

- Two original failures now pass: `AggregateQuery_WithWhere` and
  `View_Integration_WithWhere`.
- All other 35 original failing cases still fail; there are no new failing test
  names in this final run. The ten newly added cases pass.
- Twenty-two failures contain the pinned embedded driver's disposed-cancellation
  callback error. This is one more than the original 21 because
  `MultiTenancy_TenantScopedSession` now completes its corrected setup and reaches
  that later shutdown defect. The independent cleanup-only regressions pass.
- Twelve failures remain the transaction LIVE-notification cases, and one is the
  stock Wolverine coordinator/agent fencing fault injection.
- The four newly exposed view-fixture failures from the earlier full attempt now
  pass with checked definitions and real-row assertions.

The nonzero test exit is preserved. No tests are disabled, marked expected-fail
or removed to improve these totals. The old NuGet-only consumer still needs a
separate candidate-package/release check; the older published package was not
silently replaced with a project reference.

### Review-only handoff

`artifacts/audit-normal-20261022-06-final/graph/handoff/aerodb-audit-only.patch`
contains only the nine audit-specific code/test deltas relative to the preserved
uncommitted baseline. Its reverse-apply check succeeded against this worktree.
SHA-256: `A4ABADACBED7ECEA3399B29FFD0BD1D10CBCD117A5A9AFCAC73414304B65B891`.
The adjacent `manifest.json` records baseline and candidate hashes.

This audit report and the `.audit/` tooling are separate handoff material, not
part of that code-only patch. Do not apply the entire worktree diff: copied
parent-thread changes are not this audit's changes. Integration, any commit/push,
package publication, third-party adoption or live activation needs a separate
decision. The original driver checkout was rechecked clean at the same pin.

### Integration boundary

Audit-specific code changes are limited to:

- `src/AeroDB.Sable/Linq/AggregateQueryBuilder.cs`;
- `src/AeroDB.Sable/Linq/SurrealQueryProvider.cs`;
- `EnsureViewAsync` in `src/AeroDB.Sable/Schema/SchemaManager.cs`;
- `tests/AeroDB.Tests/ViewRawAndAggregateTests.cs`;
- `tests/AeroDB.Tests/ViewTests.cs`;
- `tests/AeroDB.Tests/WolverineFx/AeroDBWolverineIntegrationTests.cs`;
- new `tests/AeroDB.Tests/QueryAndViewRegressionAuditTests.cs`;
- new `tests/AeroDB.Tests/WolverineFx/LegacyWolverineTestStoreSetup.cs`;
- new `tests/AeroDB.Tests/WolverineFx/LegacyWolverineFixtureSetupTests.cs`.

Other dirty files were copied from the original baseline, not authored by this
audit. Integrating the entire working diff would mix those prior changes with
this repair. Compare against the preserved snapshot and integrate only the
audit-specific delta after review. The `.audit/` projects/scripts are diagnostic
infrastructure, not replacement production project files.

The export reconstructs HEAD plus the preserved original uncommitted patch, then
diffs only these nine code/test paths. Its review patch must reverse-check cleanly
against this candidate. This prevents the original 43 tracked and 19 untracked
baseline changes from being attributed to, or integrated with, this audit by
accident. Nothing is applied back to ContractorAI automatically.
