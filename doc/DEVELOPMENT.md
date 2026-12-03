# Development log

This log records completed implementation work and the decisions behind it.
See the [deployment guide](../README.md), [configuration reference](config.md),
and [open work](TODO.md) for the current operator workflow and remaining tasks.

## 2026-12-03

- `00039f9` - Added [CreateOnly Apply](../tool/source/LTRTool/RestoreApplication.cs).
  It runs fresh preflight, creates records in a separate empty target, and
  verifies target counts. NoSQL materializes the final document set locally;
  Gremlin writes vertices before edges. Partial failures are reported without
  retrying into the same target. The combined local regression run passed
  133 tests. This was not an Azure restore drill.
- `00039f9` - [Blob promotion](../tool/source/LTRTool/Services/ResumableBlobUploader.cs)
  now uses same-container server-side copy rather than a second worker upload.
  The copy pins the staging ETag, checks the lease and destination, and can
  resume a pending copy. Local transport tests verify requests carry no
  payload and reject failed copies or mismatched metadata.
- `00039f9` - Gremlin export now requests a
  [read-only key](../tool/source/LTRTool/Services/GremlinExportService.cs) and
  propagates cancellation through authentication/key retrieval. The
  [RBAC script](../rbac/Grant-CosmosLTRPermissions.ps1) grants a separate
  read-only role. [Row conversion](../tool/source/LTRTool/Services/GremlinQueryExecutor.cs)
  uses `SerializeToElement` with shared Web options; local tests verify wire
  names and nested properties.
- `00039f9` - [Gremlin resume](../tool/source/LTRTool/Services/GremlinPagedExporter.cs)
  now requires contiguous verified parts and matching cursor/counts. Orphan
  or inconsistent parts restart their stream rather than using an unsafe
  offset. Local fixtures compare resumed output with uninterrupted output;
  offset-based traversal is unchanged and live ordering was not verified.
- `b8a52db` - [Backup validation](../tool/source/LTRTool/Services/RecoverySetValidator.cs)
  reuses the [local graph inspector](../tool/source/LTRTool/Services/Restore/RestoreDataInspector.cs)
  before upload. It checks record shape, duplicate identities, cross-partition
  endpoints, totals, and label counts. The local gate does not require the
  optional ARM partition-key version; restore target compatibility remains
  a separate check. This validates the exported artifact, not completeness
  against the source or a fixed PITR time.
- `1fda305` - [NoSQL Change Feed collection](../tool/source/LTRTool/Services/NoSqlExportService.cs)
  runs during full scans under the same RU and concurrency limits. A `304`
  during the scan pauses polling. When all ranges in a container finish the
  full scan, final catch-up starts from durable cursors and seals each range
  independently. Tests cover late changes, sibling cancellation, timeout,
  and safe reuse. If a range already sealed, missing baselines must be
  reconstructible from verified complete pages rather than scanned again.
  The manifest documents the [consistency boundary](../README.md#142-nosql-backup-consistency)
  without changing schema-v2 readers.
- `3822578` - Added an independent initialization deadline per Feed Range.
  Timeout cancels in-flight reads and prevents a late `304` from completing
  initialization. The last durable checkpoint survives, and caller
  cancellation remains distinct. Virtual-clock tests cover busy ranges
  and continuation from the last durable page.
- `4cc2a33` - Bound each NoSQL full scan to the original Change Feed start.
  The strict policy rejects unfinished data/catch-up progress with missing,
  incompatible, or unreadable bindings. A completed delta can be reused
  without temporary pages if verified against its persisted position.
  Fault-injection tests cover both modes, orphan/gapped pages, and
  token-free logs. Shared checkpoint reset now validates directory-prefix
  paths before modifying records or files.
- `6a6221e` - Added pre-publication NoSQL identity and Delta replay checks.
  `sampleQueryValidationMode=LiveSourceObservation` keeps the source sample
  measurement and logs presence mismatches without rejecting a valid replay.
  Query failures remain fatal and legacy samples retain their behavior.
  Tests cover empty/nonempty source transitions, malformed deltas, duplicate
  identities, count mismatches, and strict-reader round trips.
- `515fd83` - Fixed [shared RU accounting](../tool/source/LTRTool/Services/RequestChargeThrottle.cs).
  Previously, a request needing approximately 0.5 seconds at a 1,000 RU/s
  budget could time out after two seconds, and oversized charges were
  truncated. The limiter now reserves the full charge without discarding
  partial balances or refunding RU on cancellation. Virtual-clock tests
  cover partial balances, oversized charges, concurrency, and logging. The
  initial burst allowance is one second's budget. Scheduled waits log at
  Debug and canceled waits at Information; responses without a wait do not
  emit a throttle event.
- `bb9914c` - Made `AllVersionsAndDeletes` the default NoSQL Change Feed mode;
  `LatestVersion` remains an explicit alternative.

## Earlier milestones

- **2026-12-02** - Added resumable backup checkpoints (`b7f5e72`),
  configurable paging and AVD support (`9ea7952`), and stale operation
  cleanup (`27fef8d`). Added local/Blob audit logging (`1127ffb`), hardened
  delivery and retry logging (`bf74e90`), and removed obsolete or duplicate
  delivery files (`de22753`, `717bbee`).
- **2026-12-01** - Added restore planning and Gremlin schema-v2 export
  (`0647710`), configurable working directories (`9c33586`), and clarified
  Linux worker prerequisites (`72f0d1d`, `2c984fb`).
- **2026-11-25** - Initial source-only Cosmos LTR delivery (`2876775`).

## Developer reference

### Backup checkpoints and publication

Local resumable state lives under
`<workingDirectory>/<stateDirectory>/<Api>/<account>/<backupId>/`.
The `.state/checkpoint.sqlite3` index records file hashes, counts, RU, source
continuations, Gremlin offsets, and label totals; `.state/operation.lock`
prevents concurrent writers. Data is first written to `.pages/` or the final
local `metadata/`, `data/`, and `changefeed/` paths. NoSQL records the next
continuation only after all chunks from a response are durable.

The Blob lease/identity marker is under `.leases/cosmos-ltr/.../operation.json`.
Upload blocks are staged under `.staging`; Azure expires uncommitted blocks
after seven days. Stale cleanup acquires both the operation Blob lease and
the local lock, verifies the fingerprint and start time, and retains locked
or corrupt checkpoints for later inspection. If another worker cleaned Blob
state first, the original worker recognizes an expired local checkpoint when
it acquires a fresh operation. Completed sets trigger idempotent residual
staging cleanup.

The [source archive builder](../README.md#6-create-the-source-only-delivery)
copies the standalone sources and documentation and generates SHA-256 sums.
The [Blob audit options](config.md#audit-logging) control a separate Append
Blob stream. Appends use an expected-position condition to avoid duplicate
blocks after an ambiguous response; a completed audit blob is sealed.

### Recovery format and PITR scope

- Gremlin v2 stores vertex `schemaVersion`, `type`, `id`, `label`,
  `partitionKey`, and wire-format `properties`. Edges carry their own ID,
  label, and properties plus `outVertex` and `inVertex`, each with an explicit
  ID, label, and partition key. Export walks vertices then edges in sequential
  pages. Graph integrity is checked locally; a separate
  `graph-integrity.json` report and critical traversal comparisons are not
  generated.
- Gremlin native PITR, timestamp selection, isolation, and account cleanup
  are operator-managed. The exporter only reads the configured account.
  Region B verification reads the RA-GRS/RA-GZRS endpoint; the tool does not
  manage a separate secondary-copy operation.
- NoSQL AVD preserves the raw `current`/`metadata` envelope, including delete
  identity metadata, not a deleted document's previous value. The local
  inspector validates identities and Change Feed counts before publication.
  [Consistency and recovery limits](../README.md#142-nosql-backup-consistency)
  apply even when all ranges successfully seal.

### Local regression checks

These tests do not contact Azure:

```powershell
Set-Location .\tool\source
dotnet test .\LTRTool.Tests\LTRTool.Tests.csproj --configuration Release
```

In the repository, `tests/WorkingDirectory.Tests.ps1` can also be run with
Pester after building Release. It requires PowerShell 7.6 to load .NET 10
assemblies. The [isolated Azure drill](../README.md#175-isolated-azure-restore-drill)
is a separate live verification.
