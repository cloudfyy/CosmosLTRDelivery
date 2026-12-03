# LTRTool configuration reference

Copy the [NoSQL example](../config/config.nosql.example.json) or
[Gremlin example](../config/config.gremlin.example.json) to `config/config.json`.
Replace every placeholder in the sections you keep. For backup only, remove
the sample `restore` section unless it is fully configured. Each included
section is validated even if the current command does not use it.

- `cloudName` and `storage.blobEndpoint` are required at the root, including
  for restore. `noSql` and `gremlin` describe backup sources; `restore.source`
  selects an existing backup and is not a live Cosmos DB source.
- For a single-API backup, explicitly select `NoSql` or `Gremlin`. Backup and
  inventory default to `Both`.
- The loader rejects unknown JSON fields. Use strings for enum settings and
  JSON booleans for switches. `privateEndpointSubnet` is accepted for
  compatibility but does not provision or select a private endpoint.
- Do not put account keys, SAS tokens, or connection strings in the file.
  Configure [network access and identity](../README.md#5-identity-and-permission-matrix)
  before running the tool.

## Cloud and endpoints

The examples use `AzureChinaCloud`, also the backup CLI default. For global
Azure, set `cloudName` to `AzureCloud` and select `--cloud AzureCloud` for
direct backups or `COSMOS_LTR_CLOUD=AzureCloud` in the worker process
environment for Runbook backups. `Start-CosmosBackup.ps1 -Cloud` selects the
Automation management cloud, not the child process setting. Restore uses
`cloudName` directly.

| Endpoint | `AzureChinaCloud` | `AzureCloud` |
| --- | --- | --- |
| NoSQL `endpoint` | `https://<account>.documents.azure.cn/` | `https://<account>.documents.azure.com/` |
| Gremlin `hostname` | `<account>.gremlin.cosmos.azure.cn` | `<account>.gremlin.cosmos.azure.com` |
| Blob `blobEndpoint` | `https://<storage>.blob.core.chinacloudapi.cn/` | `https://<storage>.blob.core.windows.net/` |

Use the full ARM resource ID for `accountResourceId`:
`/subscriptions/<subscription-guid>/resourceGroups/<resource-group>/providers/Microsoft.DocumentDB/databaseAccounts/<account>`.
Use an HTTPS account endpoint for NoSQL and Blob fields, not a URL pointing to
a container or containing credentials. Gremlin takes a bare hostname.

## Backup source

| Field | Meaning |
| --- | --- |
| `noSql.endpoint` | Source NoSQL data endpoint. |
| `noSql.accountResourceId` | Source ARM account for metadata. Set it explicitly; if omitted, resolution uses the configured Gremlin account's subscription/resource group when present, otherwise the supplied NoSQL subscription/resource group. |
| `noSql.database`, `noSql.containers` | Database name and 1-25 distinct container names. |
| `gremlin.accountResourceId`, `gremlin.hostname` | ARM account and hostname must identify the same source. For an operator-prepared PITR account, set both to that temporary account. |
| `gremlin.database`, `gremlin.graphs` | Database name and 1-25 distinct graph names. |

For configured accounts, `--containers` or `--graphs` selects a subset of the
corresponding list. To override the source account, select one API and supply
`--account`, `--subscription-id`, `--resource-group`, `--database`, and the
applicable resource list. Runbook equivalents include `AccountName`,
`SubscriptionId` (`SourceSubscriptionId` in `Start-CosmosBackup.ps1`),
`ResourceGroupName` (`CosmosResourceGroupName` in that script), `DatabaseName`,
`NoSqlContainers`, and `GremlinGraphs`.

## Backup storage

| Field | Meaning |
| --- | --- |
| `storage.blobEndpoint` | Primary account endpoint. For backup and inventory, the resolved `--storage-blob-endpoint` takes precedence over `--storage-account`, which takes precedence over this field. |
| `storage.containers` | Optional list of 1-25 allowed backup Blob containers. If it contains only one name, that name can be used as the default. |
| `backup.noSqlContainer`, `backup.gremlinContainer` | Optional per-API Blob destination. Resolution order: `--storage-container`, per-API setting, then the single `storage.containers` entry. If an allowlist is configured, the chosen destination must be on it. |
| `storage.replicaBlobEndpoint` | Optional secondary read endpoint; override with `--replica-blob-endpoint`. Use it for RA-GRS or RA-GZRS with the required private access and DNS. |

Both CLI and Runbook default to requiring replica verification. If there is no
secondary read endpoint (for example LRS, ZRS or GRS), set
`--replica-required false` or `ReplicaRequired` to `$false`.

## Backup settings

| Field | Default | Meaning |
| --- | --- | --- |
| `backup.managedIdentityClientId` | unset | Client ID (GUID) for the user-assigned managed identity. The CLI or Runbook identity override wins. Leave unset to use the normal credential chain. |
| `backup.retentionMonths` | `13` | Accepted and validated as 1-120, but completed-set cleanup currently uses the job's `RetentionMonths` or CLI `--retention-months`, not this JSON field. Set the job/CLI value to change retention. |
| `backup.workingDirectory` | unset | Local worker staging root, not a Blob destination. Use an absolute path on the data disk and grant the execution account write access. Omit or set to `null` for fallback; blank values are rejected. |
| `backup.noSqlChangeFeedMode` | `AllVersionsAndDeletes` | NoSQL-only switch; see below. |
| `backup.resume` | built-in defaults | Backup checkpoints, paging, and upload block settings. |

Working-directory precedence, highest first:

1. `--working-directory` for direct CLI, or Runbook `WorkingDirectory`
   (`OptionsJson.WorkingDirectory` overrides the direct Runbook parameter).
2. Worker environment variable `COSMOS_LTR_WORKING_DIRECTORY`.
3. `backup.workingDirectory`.
4. `/var/tmp/cosmos-ltr` through the Runbook, or the OS temporary directory's
   `cosmos-ltr` subdirectory when running LTRTool directly.

### NoSQL Change Feed mode

| `backup.noSqlChangeFeedMode` | Behavior |
| --- | --- |
| `AllVersionsAndDeletes` (default) | Captures creates, replacements, and deletes. Requires Continuous Backup, the account-level All versions and deletes feature, and a positive catch-up budget. Omitting the field also selects this mode. |
| `LatestVersion` | Captures create/update changes, not deletes or every intermediate version. Set it explicitly if AVD is unavailable or if continuing a backup created in this mode. A catch-up budget of `0` disables Change Feed for this mode only. |

To use `AllVersionsAndDeletes`, configure an Azure Cosmos DB for NoSQL account
for Continuous Backup. Migration from periodic to continuous is one-way and
affects cost and retention. Select a tier available in your cloud. For example,
to select a 30-day continuous tier in Azure China:

```bash
az cloud set --name AzureChinaCloud
az cosmosdb update \
  --resource-group <resource-group> \
  --name <nosql-account> \
  --backup-policy-type Continuous \
  --continuous-tier Continuous30Days
```

Wait for migration, then enable **All versions and deletes change feed mode**
on the account's **Features** page. Verify both settings are active before
export. Activation can take up to 30 minutes. AVD reads only within the
continuous-backup retention window, using `Now` or a valid continuation token,
not an arbitrary past timestamp. Accounts with partition merge enabled or that
have previously merged a partition are not supported for AVD.

Changing the mode is not compatible with an existing backup checkpoint; use a
fresh backup ID. A different ID alone cannot overwrite a completed Recovery Set
at the same account/month destination.

### Backup checkpoints and size controls

| `backup.resume` field | Default | Meaning and range |
| --- | --- | --- |
| `enabled` | `true` | Retain local and Blob progress across restarts. When `false`, the job uses a one-shot staging prefix and no resumable operation lease. Normal failure cleans it up; a hard crash can leave staging for lifecycle cleanup. |
| `stateDirectory` | `.ltr-resume` | Safe relative path under the working directory. |
| `transferBlockSizeMiB` | `32` | Block Blob upload block size; 1-256 MiB. Smaller blocks resume more granularly but add overhead. |
| `leaseDurationSeconds` | `60` | Operation lease, automatically renewed while held; 15-60 seconds. |
| `staleOperationRetentionDays` | `7` | Age at which abandoned staging and matching local checkpoints become eligible for cleanup; 1-365 days. |
| `noSqlPageSize` | `500` | NoSQL query `MaxItemCount` and Change Feed `PageSizeHint`; 1-1000 records. |
| `noSqlMaxPageBytesMiB` | `64` | Target uncompressed UTF-8 bytes per NoSQL checkpoint chunk; 1-1024 MiB. |
| `gremlinPageSize` | `500` | Vertices or edges requested per traversal; 1-1000 records. |
| `gremlinMaxPageBytesMiB` | `64` | Target uncompressed UTF-8 bytes per normalized Gremlin checkpoint chunk; 1-1024 MiB. |
| `writeConcurrency` | `4` | Shared configuration field, reserved; 1-64. Does not control backup parallelism. |

Page size is a record-count setting, not a byte limit. One response can span
multiple GZIP checkpoint chunks. A record is never split; a single oversized
record can exceed a chunk's target and is logged. The NoSQL service limit of
2 MiB per item is separate. Changing paging or chunk settings requires a new
backup ID for an in-progress job. The source must remain static to resume a
Gremlin offset-based export safely.

### Backup job overrides

For direct commands, each explicit option overrides its corresponding
`COSMOS_LTR_*` environment variable. Runbook parameters and `OptionsJson`
are resolved by the wrapper, which passes its job defaults as CLI arguments;
set the Runbook values to override those defaults. See `LTRTool --help` for
the full flag list.

| CLI option | Runbook option | Default and use |
| --- | --- | --- |
| `--parallelism` | `Parallelism` | `4` (1-64), shared NoSQL full-scan and Change Feed concurrency. |
| `--max-ru-per-second` | `MaxRuPerSecond` | `200` (1-1,000,000), client-side pacing budget, not a server-side hard limit. |
| `--change-feed-catch-up-seconds` | `ChangeFeedCatchUpSeconds` | `300` (0-3600), separate per-Feed-Range budgets for initialization and final catch-up. Scan-time polling does not consume the final budget. |
| `--retention-months` | `RetentionMonths` | `13` (1-120), months of completed Recovery Sets to keep for the source account. |
| `--sample-query-count` | `SampleQueryCount` | `3` (1-100), number of results requested for a source sample. |
| `--backup-id`, `--month` | `BackupId`, `BackupMonth` | Omit for an account/month-based ID and the current UTC month. Supply the original ID and month when resuming across a month boundary. |
| `--config` | `ConfigurationPath` | `/opt/cosmos-ltr/config.json`, path on the worker. |
| `--log-level` | `LogLevel` | `Verbose`; other levels include `Debug`, `Information`, `Warning`, `Error`, and `Fatal`. |
| n/a | `TimeoutMinutes` | `120` (1-600), wall-clock timeout for the Runbook child process. |

## Audit logging

| `logging` field | Default | Meaning and range |
| --- | --- | --- |
| `localEnabled` | `true` | Write one local JSONL file per tool run. |
| `localDirectory` | `.ltr-logs` | Safe relative path under the backup or restore working directory. |
| `localRetentionDays` | `30` | Delete only older `ltr-*.jsonl` files from that directory at startup; 1-3650 days. |
| `blobEnabled` | `false` | Append audit records to Blob Storage. Both examples turn this on. |
| `blobContainer` | unset | Required dedicated, pre-created audit container when Blob logging is enabled. It should be separate from backup payloads. |
| `blobPrefix` | `cosmos-ltr/audit` | Safe relative prefix for the audit blobs. |
| `blobFlushIntervalSeconds` | `5` | Normal flush interval; 1-60 seconds. |
| `blobBatchSize` | `256` | Maximum events per append batch; 1-1000. |

Local path: `<workingDirectory>/<localDirectory>/ltr-<operation>-<UTC timestamp>-<runId>.jsonl`.
Blob path: `<blobPrefix>/<cloud>/<yyyy>/<MM>/<dd>/<operation>/ltr-<operation>-<UTC timestamp>-<runId>.jsonl`.
Blob logging uses the selected primary `storage` endpoint (including any backup
job override). For restore it does not use `restore.source.blobEndpoint`.

Treat audit records as restricted. If Blob logging is enabled, grant the
worker or restore identity `Storage Blob Data Contributor` on the audit
container and configure lifecycle/immutability there separately. Flush and
seal happen on normal exit; a hard termination can interrupt the final flush.
Local audit, Blob upload, and seal failures are reported as job failures.

## Restore settings

`restore` is required for `restore --mode Plan|Apply`. The `--config` argument
is mandatory for restore. `Plan` is the default and is read-only. Use
`--log-level` or `COSMOS_LTR_LOG_LEVEL` to override the `Verbose` default. See the
[restore workflow](../README.md#17-restore-planning-and-createonly-execution)
for permissions, target checks, reports, and execution limits.

| Field under `restore` | Default | Meaning |
| --- | --- | --- |
| `source.blobEndpoint`, `source.container` | required | Blob account and container holding the completed backups. |
| `source.account`, `source.month` | required | Select `cosmos-ltr/<account>/<yyyy-MM>/`. Use the source account name under which the set was exported (including a temporary PITR account name if used). The manifest determines the API. |
| `target.accountResourceId`, `target.database` | required | Pre-created target in the same cloud, in a different Cosmos account from the source. |
| `target.containers` | required | Object mapping source container or graph names to distinct target names (1-25 mappings). |
| `managedIdentityClientId` | unset | Restore identity client ID (GUID), independent from the backup identity. `null` uses the normal credential chain. |
| `workingDirectory` | OS temp `cosmos-ltr-restore` | Directory for the local cache, SQLite index, and JSON reports. |
| `writeMode` | `CreateOnly` | `CreateOnly` requires empty targets and is the only mode accepted by Apply. `Upsert` permits a read-only plan for nonempty targets; it does not execute writes. |
| `maxRuPerSecond` | `200` | Client pacing budget for target preflight, writes, and readback; 1-1,000,000. |
| `resume.transferBlockSizeMiB` | `32` | Ranged Blob download buffer; 1-256 MiB. |

Restore does not resume writes or downloads between runs. `resume.enabled`
(`true`), `resume.stateDirectory` (`.ltr-resume`, overridden in the examples),
`resume.leaseDurationSeconds` (`60`, range 15-60), and
`resume.writeConcurrency` (`4`, range 1-64) are accepted with the shared
defaults but do not enable restore checkpointing or parallel writes.
CreateOnly Apply writes sequentially.
