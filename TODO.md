# Backup TODOs

Improvements are grouped by scope and ordered by priority within each group.
Ordering does not imply dependencies. Checked items are complete; others remain pending.

## Shared backup infrastructure

- [x] **P0: Fix shared RU throttle starvation and incomplete accounting.**
  - Source: [RequestChargeThrottle.AcquireAsync](tool/source/LTRTool/Services/RequestChargeThrottle.cs).
  - Reproduced: with a 1000 RU/s budget, consuming 500 RU and then requesting
    1000 RU still timed out after 2 seconds instead of completing after roughly
    0.5 seconds. Charges above the budget are also truncated by `Math.Min`.
  - Implemented full-charge reservations without discarding partial balances.
    Concurrent waiters share the budget, and canceling a wait does not refund
    RU already consumed by its response.
  - Shared by NoSQL export, Gremlin export, and restore preflight, with structured
    wait/cancel logs and no throttle events for responses that need no delay.
  - Added deterministic [regression tests](tool/source/LTRTool.Tests/RequestChargeThrottleTests.cs)
    for partial balances, oversized charges, concurrent waiters, cancellation,
    invalid charges, and structured logging.

- [ ] **P0: Establish isolated restore drills before claiming proven recoverability.**
  - [CreateOnly Apply](tool/source/LTRTool/RestoreApplication.cs) is implemented
    and exercised with local test doubles for both APIs. It requires a fresh
    preflight, an isolated empty target, and count verification.
  - Run the [isolated Azure drill](README.md#175-isolated-azure-restore-drill)
    with a representative backup for each API. Verify identities, counts,
    Gremlin endpoints and critical queries. Live results remain pending.

- [x] **P2: Avoid uploading the same data from the worker twice during publication.**
  - Sources: [staging upload](tool/source/LTRTool/Services/RecoverySetStorage.cs#L598)
    and [final publication](tool/source/LTRTool/Services/RecoverySetStorage.cs#L613).
  - Uses conditional Azure Storage copy inside the same container, preserving
    leases, verified resumption and the final `COMPLETED` marker.
  - Local transport tests verify requests carry no worker payload and reject
    failed copies and mismatched metadata. Measure live cost and duration
    during a deployment drill.

## NoSQL

- [x] **P0: Validate the replayed backup instead of comparing live samples with the full-export count.**
  - Source: [RecoverySetValidator](tool/source/LTRTool/Services/RecoverySetValidator.cs).
  - Generated NoSQL metadata explicitly marks source samples as live
    observations. Presence mismatches remain visible in the manifest and
    structured warning logs without rejecting a valid replayed backup.
  - Reused [RestoreDataInspector](tool/source/LTRTool/Services/Restore/RestoreDataInspector.cs)
    for local full-export identity and delta/delete replay checks before Blob
    publication, including recorded Change Feed counts.
  - Source-query failures remain fatal. Legacy sample behavior, Gremlin sample
    behavior, and the schema-v2 manifest shape remain unchanged.
  - Added regressions for empty/nonempty source transitions, malformed deltas,
    duplicate identities, delta count mismatches, temporary-index cleanup,
    structured logs, and strict-reader restore round trips.

- [x] **P0: Bind Change Feed start checkpoints to their full-export baseline.**
  - Sources: [start checkpoint recovery](tool/source/LTRTool/Services/NoSqlExportService.cs#L514)
    and [full-export file reuse](tool/source/LTRTool/Services/NoSqlExportService.cs#L381).
  - Added an independent per-range binding before full export. Missing,
    incompatible, or unreadable starts cannot replace a bound original cursor.
  - The approved strict policy rejects existing data/catch-up progress without
    a binding and requires a new backup ID. Completed Recovery Sets are unaffected.
  - Catch-up page growth preserves the initialization boundary. Page sequence,
    counters, and completed-delta positions are checked before continuation;
    verified completed deltas can be reused without temporary pages.
  - Fault-injection tests cover missing/corrupt starts and pages, legacy progress,
    orphan/gapped pages, completed-delta mismatches, both modes, and token-free logs.
  - Fixed shared checkpoint reset to accept its directory-prefix separator while
    rejecting unsafe prefixes before changing checkpoint records or files.

- [x] **P1: Bound Change Feed cursor initialization.**
  - Source: [NoSqlExportService.CaptureChangeFeedStartAsync](tool/source/LTRTool/Services/NoSqlExportService.cs#L588).
  - Uses the configured catch-up duration as an independent per-range
    initialization deadline. Timeout cancels in-flight reads and prevents a
    late HTTP 304 from completing initialization.
  - Keeps the most recent durable checkpoint for retry and logs the affected
    range and persisted progress without tokens. Caller cancellation remains
    distinct from timeout.
  - Virtual-clock tests cover continuously busy ranges, late 304 responses,
    pending reads, and continuation from the last durable page.

- [x] **P1: Define and record the backup consistency contract.**
  - Sources: [per-range catch-up](tool/source/LTRTool/Services/NoSqlExportService.cs#L902)
    and [manifest consistency metadata](tool/source/LTRTool/Services/RecoverySetFinalizer.cs#L173).
  - The manifest marks configured-account exports as `PerFeedRange` or `None`
    and explicitly does not claim a point-in-time snapshot. It retains the
    account's read consistency and each sealed range's existing cursors.
  - Restore preflight distinguishes AVD, LatestVersion, and unsealed exports.
    Added manifest round-trip tests without changing schema-v2 legacy reads.
  - The [documented contract](README.md#142-nosql-backup-consistency) requires
    a separately verified fixed-time source when a common `T` is needed;
    PITR source orchestration was not added.

- [x] **Capture Change Feed throughout the full scan, then run final catch-up.**
  - Source: [scan-time collection and final catch-up](tool/source/LTRTool/Services/NoSqlExportService.cs#L259).
  - Full scans and collectors share the configured parallelism and RU limits.
    During scans, HTTP 304 pauses polling without completing the range. Final
    catch-up only starts after all full scans for the container succeed.
  - Both phases reuse the same durable page/cursor writes. Resume rejects a
    lost full-scan baseline if any of the container's ranges already sealed.
  - Tests cover continued collection after an idle poll, the full-scan
    barrier, sibling cancellation, final catch-up timeout, and safe resume.
    The resulting backup still does not claim a shared point in time.

## Gremlin

- [ ] **P0: Establish a frozen or fixed-point-in-time graph source.**
  - Sources: [graph export](tool/source/LTRTool/Services/GremlinExportService.cs#L114)
    and [current PITR workflow gaps](README.md#111-gremlin-monthly-pitr-workflow-status).
  - The exporter currently reads the configured account directly, exporting
    vertices before edges without Change Feed catch-up.
  - Define an explicit static-source contract and, where supported, a workflow
    for preparing an isolated PITR source at time `T`. Make resource creation,
    source isolation, and cleanup explicit.
  - Do not describe a live-source export as a guaranteed fixed-time graph snapshot.

- [x] **P0: Validate graph integrity before publishing the backup.**
  - [Backup validation](tool/source/LTRTool/Services/RecoverySetValidator.cs) reuses the
    [local graph inspector](tool/source/LTRTool/Services/Restore/RestoreDataInspector.cs)
    before uploading any backup payload, without querying the source again.
  - It rejects duplicate identities, missing or mismatched edge endpoints,
    malformed records, and count and label discrepancies. Tests also cover
    valid cross-partition edges when ARM omits the partition-key version.
  - This checks exported files even when the source is an operator-prepared PITR
    account. It does not independently verify PITR, source completeness, or
    restore target compatibility.

- [x] **P1: Strengthen graph pagination and resume boundaries.**
  - Sources: [range query construction](tool/source/LTRTool/Models/GremlinRecoveryFormat.cs#L29)
    and [offset checkpointing](tool/source/LTRTool/Services/GremlinPagedExporter.cs#L65).
  - Resumes only contiguous, verified parts with a matching cursor and counts;
    orphan or inconsistent checkpoints restart that graph stream.
  - Static test fixtures compare resumed and uninterrupted outputs. Offset
    traversal remains unchanged; compare both runs on the isolated Azure graph
    and measure RU cost before choosing a different traversal.

- [x] **P1: Use a read-only Gremlin key and propagate cancellation.**
  - Sources: [backup key acquisition](tool/source/LTRTool/Services/GremlinExportService.cs#L41)
    and [existing key helper](tool/source/Common/LabConfiguration.cs#L179).
  - Export uses the existing `readOnly` option and propagates the operation
    token through authentication/key retrieval. The RBAC script grants a
    read-only key role; verify the new assignment on the isolated account.

- [x] **P2: Remove per-record JSON options allocation and redundant conversions.**
  - Source: [GremlinQueryExecutor.SubmitJsonAsync](tool/source/LTRTool/Services/GremlinQueryExecutor.cs#L61).
  - Converts GraphSON rows using `SerializeToElement` and shared Web options.
    Local tests check wire names and nested properties; no live performance gain
    is claimed without measurement.
