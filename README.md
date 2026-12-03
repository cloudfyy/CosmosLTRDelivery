# Cosmos DB Long-Term Retention Tool Deployment Guide

- [Configuration reference](doc/config.md)
- [Development log](doc/DEVELOPMENT.md)
- [Open work](doc/TODO.md)

## 1. Purpose

This package installs the Cosmos DB Long-Term Retention Tool (`LTRTool`) and an
Azure Automation PowerShell 7.2 runbook on an existing environment. It does not
provision Cosmos DB, Storage, networking, Automation Accounts, or Hybrid
Workers. Restore supports read-only planning and explicit `CreateOnly`
execution against pre-created, isolated empty targets.

The package supports:

- Azure Cosmos DB for NoSQL.
- Azure Cosmos DB for Gremlin.
- A monthly full export to an existing Blob container.
- GZIP JSON Lines data files.
- Schema-v2 Gremlin exports with explicit endpoint partition keys and bounded,
  configurable compressed parts for vertices and edges.
- Account, database, container, and graph metadata.
- SHA-256 checksums, item counts, sampled query validation, and a manifest.
- A `STAGING` to `COMPLETED` publication sequence.
- Read-only inventory of completed monthly Recovery Sets.
- Restore planning and `CreateOnly Apply` for pre-created NoSQL and Gremlin targets.
- 13-month completed-set retention by default.
- Optional read-access geo-redundant (`RA-GRS`/`RA-GZRS`) Region B validation.

NoSQL Change Feed is used to seal a full export. `AllVersionsAndDeletes` is
the default and captures create, replace, and delete events. It requires the
account's Continuous Backup and AVD capability to be enabled; use
`LatestVersion` explicitly for accounts without those capabilities.

## 2. Package contents

The generated ZIP contains:

| Path | Purpose |
| --- | --- |
| `tool/source/Common/` | Shared `Common` configuration and cloud-environment source. |
| `tool/source/LTRTool/` | Modular C# source for `LTRTool`. |
| `tool/source/LTRTool.Tests/` | Focused delivery regression tests, including resume and audit logging. |
| `automation/Export-CosmosLTR.ps1` | Thin PowerShell 7.2 Runbook entry point. |
| `automation/CosmosLtrRunbook/` | Embedded wrapper module for process launch and structured logs. |
| `automation/Publish-CosmosRunbooks.ps1` | Generates, validates, publishes, and verifies the standalone Runbook. |
| `automation/Start-CosmosBackup.ps1` | Starts a parameterized Runbook job on a Hybrid Worker. |
| `config/` | NoSQL and Gremlin backup and restore configuration examples. |
| `doc/` | Configuration reference, development log, and open work. |
| `rbac/Grant-CosmosLTRPermissions.ps1` | Idempotent data-plane, metadata-read, and Storage role setup. |
| `worker/Install-CosmosLTRTool.sh` | Installs a prepared publish output and configuration on Linux. |
| `package.json` | Build metadata. |
| `SHA256SUMS.txt` | Hash manifest for every delivered file. |

## 3. Existing resources required

Provide or confirm:

1. One existing Azure Cosmos DB for NoSQL account, one Gremlin account, or both.
2. The existing database names and container/graph names to export.
3. An existing private Blob container for Recovery Sets.
4. An existing Azure Automation Account that supports PowerShell 7.2 Runbooks.
5. An extension-based Hybrid Runbook Worker V2 group on a Linux VM.
6. A VM system-assigned managed identity enabled for Hybrid Worker registration.
   LTRTool may use that identity or a separate user-assigned identity attached to the VM.
7. Private network connectivity and DNS to Cosmos DB and Blob endpoints when public access is disabled.

The Runbook does not execute Cosmos DB or Storage SDK code in the Automation cloud
sandbox. All SDK work runs on the Hybrid Worker.

## 4. Runtime prerequisites

Install on each Hybrid Worker:

- .NET 10.0.x host/runtime, with current servicing updates.
- PowerShell 7.2.x for the current Runbook definition; review the lifecycle warning in section 4.2.
- Sufficient free disk space for the staging export plus the uploaded files.
- Outbound HTTPS to Azure Resource Manager and the cloud-specific Azure Automation
  Hybrid Worker service endpoints.
- DNS and TCP 443 to:
  - the Cosmos NoSQL document endpoint, when using NoSQL;
  - the Cosmos Gremlin endpoint, when using Gremlin;
  - the primary Blob endpoint;
  - the secondary Blob endpoint only when Region B validation is required.

### 4.1 VM sizing

The tool is an I/O and compression workload, not a database engine. It runs a
bounded number of Feed Ranges/graph traversals in parallel, writes GZIP files to
local staging, verifies SHA-256, and uploads the completed files.

#### Recommended VM sizes

| Profile | Suggested size | vCPU / RAM | Intended use |
| --- | --- | --- | --- |
| Test / proof of concept | `Standard_B2als_v2` or `Standard_B2as_v2` | 2 / 4 GiB or 2 / 8 GiB, respectively | Small exports, `Parallelism <= 2`, no strict completion SLA. |
| Production default | `Standard_D4as_v5` | 4 / 16 GiB | Recommended for sustained GZIP/verification work without CPU burst-credit limits, `Parallelism 4-8`. |
| Large or deadline-sensitive | `Standard_D8as_v5` | 8 / 32 GiB | Large accounts, many containers/Feed Ranges, `Parallelism 8-16`, tighter export-window targets. |

The reference lab used `Standard_B2als_v2` and `Standard_B2s` for small-data tests
only. `Standard_B2s` is an older Bv1 size; prefer Bsv2/Dasv5 sizes for new
deployments. B-series VMs can exhaust CPU credits during long GZIP and checksum
phases; use D-series when monthly exports must finish predictably.

Specification references: [Basv2-series](https://learn.microsoft.com/azure/virtual-machines/sizes/general-purpose/basv2-series)
and [Dasv5-series](https://learn.microsoft.com/azure/virtual-machines/sizes/general-purpose/dasv5-series).

#### Disk requirements

Use an x86-64 Linux VM with an OS disk of at least 64 GiB. A separate managed data
disk is strongly recommended for production. Mount it to a persistent path and
configure that path as `backup.workingDirectory`, for example `/mnt/cosmos-ltr`.
Use the Runbook's `WorkingDirectory` parameter only for a per-job override.
Do not rely on an ephemeral VM temporary disk.

Working-disk capacity:

```text
Required staging space =
  largest single-account compressed recovery set
  + sealing Change Feed files
  + verification copies
  + 30% safety margin
```

For initial sizing before the first compression test:

| Largest account logical data | Starting VM data disk |
| --- | --- |
| Up to 10 GiB | 128 GiB |
| More than 10 GiB, up to 100 GiB | 256 GiB |
| More than 100 GiB, up to 500 GiB | 512 GiB-1 TiB |
| More than 500 GiB | Approximately 1.5-2x the logical account size, then validate with a pilot export |

Use a Premium SSD class or equivalent managed disk when the export window is
short. The default OS disk alone is not an appropriate staging design for a
large account. LTRTool removes local staging after a successful finalization, so
the 13-month retention copies remain in Blob Storage rather than on the VM.

#### Operational requirements

- one long-lived extension-based Hybrid Worker V2 VM is sufficient;
- VMSS/autoscaling is not required for this stateful single-job workflow;
- avoid Spot/evictable VMs for production Recovery Sets;
- for production, keep a D-series VM running continuously, or start it before the
  backup job and stop it only after completion;
- region/SKU availability and vCPU quota must be checked in the customer region,
  especially for Azure China.

### 4.2 Operating system and software requirements

Use **Ubuntu Server 22.04 LTS, x86-64 (`amd64`)**, with current OS security updates
as the Linux baseline for this package. It matches the default `linux-x64`
publish target, provides Python 3.10, and is listed by both Azure Automation
Hybrid Worker and .NET 10. Validate the actual customer image before deployment.

As of 2026-12-01, the Hybrid Worker supported-OS list does not include Ubuntu
24.04 or 26.04, and its prerequisites exclude Python 3.11 and later. Do not select
a newer Ubuntu release solely because .NET supports it. Other distributions and
custom/hardened images require a separate Hybrid Worker compatibility review.

> **Lifecycle warning:** PowerShell 7.2 reached upstream end of support on
> 2024-11-08. Azure Automation still documents PowerShell 7.2 Hybrid Worker
> compatibility, but this does not restore upstream PowerShell support.
> The current publisher explicitly uses `PowerShell72`; review this legacy
> dependency before production use. Migration to a supported runtime requires
> coordinated publishing and worker changes, not just replacing `pwsh`.

Azure CLI and the Az PowerShell modules are administrator-side dependencies,
not requirements for executing this Runbook on a worker using the VM's managed
identity.

Runtime requirement matrix:

| Component | Hybrid Worker VM | Administrator/operator workstation |
| --- | --- | --- |
| Operating system | Ubuntu Server 22.04 LTS x64 baseline. | A Windows or Linux version supported by the selected PowerShell and .NET tools; it need not match the worker OS. |
| Hybrid Runbook Worker | Extension-based V2, Linux extension version **1.1.11 or later** for PowerShell 7.2. Use a currently serviced extension version and confirm registration in the worker group. | Not required. |
| Python | OS-provided **3.10.x**, including `ctypes`, for the Hybrid Worker host. This package does not run Python runbooks. | Not required. |
| PowerShell | **7.2.x** for the current Automation Runbook wrapper; see the lifecycle warning above. | Scripts require **7.2+**; use a currently supported PowerShell 7 release. Windows PowerShell 5.1 is insufficient. |
| .NET 10 host/runtime | **10.0.x** (`Microsoft.NETCore.App`) to execute `LTRTool.dll`. The SDK and ASP.NET Core runtime are not required. | Source builds require SDK **10.0.404**, or a later **10.0.4xx** patch allowed by [global.json](tool/source/global.json). The SDK is not required just to publish or start a Runbook. |
| Azure CLI (`az`) | **Not required when using the VM's managed identity**. The Runbook launches `LTRTool`, which performs authentication and data access. | Required only for `Grant-CosmosLTRPermissions.ps1`. |


On Ubuntu 22.04, GNU `coreutils` (`realpath`, `install`, and
`cp`), `curl`, `libpam0g`, and the Python host components required by the worker.
The installer requires root or `sudo`; the Runbook execution account must be able
to read the configuration, execute `dotnet`, and write to `WorkingDirectory`.



Compatibility references, checked on 2026-12-01:

- [Hybrid Worker OS and package prerequisites](https://learn.microsoft.com/azure/automation/extension-based-hybrid-runbook-worker-install#prerequisites).
- [Linux Hybrid Worker runtime versions and discovery paths](https://learn.microsoft.com/azure/automation/automation-hrw-run-runbooks#linux-hybrid-worker).
- [.NET installation and native dependencies on Ubuntu](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install?pivots=os-linux-ubuntu-2204).
- [PowerShell support lifecycle](https://learn.microsoft.com/powershell/scripting/install/powershell-support-lifecycle).

### 4.3 Pre-deployment software checks

Validate a Linux Hybrid Worker before publishing:

```bash
cat /etc/os-release
uname -m
python3 --version
python3 -c 'import ctypes'
/path/to/pwsh-7.2 -NoLogo -NoProfile -Command '$PSVersionTable.PSVersion'
/path/to/dotnet --list-runtimes
grep '^powershell_7_2_path=' /etc/environment
command -v bash realpath install cp curl
command -v az || true
systemctl is-active hwd
```

Replace the executable placeholders with the actual installed paths. Use
`--list-runtimes` rather than `--version`: a runtime-only worker does not need
the SDK.

Expected:

- The OS is Ubuntu 22.04 LTS and the architecture is `x86_64`.
- Python reports `3.10.x` and importing `ctypes` succeeds.
- PowerShell reports `7.2.x`.
- `/path/to/dotnet --list-runtimes` includes `Microsoft.NETCore.App 10.0.x`.
- `/etc/environment` contains
  `powershell_7_2_path="/usr/bin/pwsh"` when `/usr/bin/pwsh` is the worker
  PowerShell 7.2 executable.
- The required shell utilities are found.
- `az` may be absent; that is acceptable on the worker.
- `hwd` is `active` when the extension-based Hybrid Worker is healthy.

Also confirm the extension version and successful provisioning in the VM's
extension settings, and V2 registration in the Automation Hybrid Worker group.
An active local `hwd` service alone does not verify these platform requirements.

For Automation Hybrid Worker runtime discovery, set the following Automation
environment/runtime paths as appropriate for the worker:

- PowerShell: `/usr/bin/pwsh`
- .NET: for example `/opt/dotnet/dotnet` or `/usr/bin/dotnet`

Do not install Azure CLI on the Hybrid Worker solely for `LTRTool` operation.
Installing it introduces another credential/client surface without a runtime
requirement in this implementation.

Pass the actual executable paths through `DotNetPath`, `ApplicationPath`, and
`ConfigurationPath` when starting the job. Configure the managed data-disk mount
in `backup.workingDirectory`, or override it through `WorkingDirectory` for an
individual job. The tool's default paths are examples and should not be assumed
on a new worker.

## 5. Identity and permission matrix

### 5.1 Hybrid Worker identity

Recommended: attach a dedicated user-assigned managed identity to the VM and pass
its client ID as `ManagedIdentityClientId`.

The identity requires:

| Target | Required permission | Reason |
| --- | --- | --- |
| NoSQL database | `Cosmos DB Built-in Data Reader` | Read items and initialize NoSQL metadata. |
| NoSQL account | Custom Cosmos LTR NoSQL metadata reader | Read account/database/container and throughput metadata through ARM. |
| Gremlin account | Custom Gremlin read-only key reader (`databaseAccounts/readonlykeys/action`) | Gremlin API has no native Microsoft Entra data-plane authentication. |
| Gremlin account | Custom Cosmos LTR Gremlin metadata reader | Read account/database/graph and throughput metadata through ARM. |
| Backup Blob container | `Storage Blob Data Contributor` | Upload, verify, mark complete, reuse, and delete expired Recovery Sets. |
| Audit log Blob container | `Storage Blob Data Contributor` | Create, append to, and seal per-run audit JSONL blobs. |

The custom metadata roles use `read` operations only. They must not be replaced with
Cosmos data-writer roles for this use case.

Run:

```powershell
.\rbac\Grant-CosmosLTRPermissions.ps1 `
  -SubscriptionId '<subscription-id>' `
  -ResourceGroupName '<resource-group>' `
  -PrincipalId '<managed-identity-principal-object-id>' `
  -Api NoSql `
  -CosmosAccountName '<cosmos-account>' `
  -DatabaseName '<database>' `
  -StorageAccountName '<storage-account>' `
  -StorageContainerName '<backup-container>' `
  -AuditLogContainerName '<audit-log-container>'
```

For Gremlin:

```powershell
.\rbac\Grant-CosmosLTRPermissions.ps1 `
  -SubscriptionId '<subscription-id>' `
  -ResourceGroupName '<resource-group>' `
  -PrincipalId '<managed-identity-principal-object-id>' `
  -Api Gremlin `
  -CosmosAccountName '<gremlin-account>' `
  -StorageAccountName '<storage-account>' `
  -StorageContainerName '<backup-container>' `
  -AuditLogContainerName '<audit-log-container>'
```

Use the managed identity's **principal/object ID**, not its client ID, for RBAC.
The client ID is used by `LTRTool` at runtime.

### 5.2 Automation Account

The Automation Account needs no Cosmos DB or Storage data-plane role for this
implementation. The Hybrid Worker process uses the VM identity.

Human permissions for publication and job operation:

| Action | Permission |
| --- | --- |
| Publish/edit Runbook and schedule | Automation Contributor, or equivalent write permissions. |
| Start/read jobs only | Automation Job Operator. |
| Discover resources in the resource group | Resource Group Reader. |
| Create custom RBAC roles/assignments | Owner, User Access Administrator, or equivalent role-assignment and role-definition permissions. |

If a dedicated Automation Account identity is deliberately used instead of a VM
identity, assign the same data-plane/storage permissions to that identity and test
from a Hybrid Worker. The reference workflow uses the VM identity and leaves the
Automation Account without a managed identity.

## 6. Create the source-only delivery

From the repository:

```powershell
.\Build-CosmosLTRDelivery.ps1 `
  -OutputDirectory .\dist\CosmosLTRDelivery `
  -CreateZip `
  -Force
```

This command does not compile or include any binaries. The delivery process:

1. Copies the already-validated `LTRTool`, `Common`, and `LTRTool.Tests` delivery source.
2. Copies the matching delivery Automation Runbook source and publication/start scripts.
3. Copies configuration examples, worker installer, RBAC script, and documentation.
4. Produces `SHA256SUMS.txt`.

Review the hashes before transfer:

```powershell
Get-Content .\dist\CosmosLTRDelivery\SHA256SUMS.txt
```

The delivered `Build-LTRTool.ps1` compiles the source in the recipient environment.
This can be run on a controlled workstation or build agent:

```powershell
.\Build-LTRTool.ps1 `
  -OutputDirectory .\tool\publish `
  -RuntimeIdentifier linux-x64 `
  -SelfContained:$false
```


## 7. Configure LTRTool

1. Copy the [NoSQL example](config/config.nosql.example.json) or
   [Gremlin example](config/config.gremlin.example.json) to `config/config.json`.
2. Replace placeholders for the source, Blob storage, and managed identity.
   The examples target `AzureChinaCloud`; for global Azure, update the cloud
   setting and endpoint suffixes.
3. Set `backup.workingDirectory` to a writable path on the worker's data disk.
   Remove `restore` if not configuring restore yet. The examples enable Blob
   audit logs; provide a dedicated audit container or disable `logging.blobEnabled`.
4. If there is no secondary read endpoint, set `ReplicaRequired` to `$false`
   for the job (or `--replica-required false` for direct CLI).

See the [configuration reference](doc/config.md) for all fields, defaults,
configuration precedence, and how to enable the default NoSQL Change Feed mode.
Do not put account keys, SAS tokens, or connection strings in the configuration.
For an existing Gremlin deployment, grant the read-only export role before
upgrading; review and revoke the old `listKeys` assignment if it was only used
for export.

## 8. Install on the Linux Hybrid Worker

Compile the source in the recipient environment first. Then transfer the approved
source package and resulting publish output through an internal artifact mechanism.
Extract the package on the worker or transfer host, then:

```bash
cd <extracted-package>
chmod +x ./worker/Install-CosmosLTRTool.sh
sudo DOTNET_PATH=/usr/bin/dotnet \
  ./worker/Install-CosmosLTRTool.sh \
  ./tool/publish \
  ./config/config.json \
  /opt/cosmos-ltr
```

The installer prints the three paths to use in Automation:

- `DotNetPath`
- `ApplicationPath`
- `ConfigurationPath`

Verify:

```bash
/usr/bin/dotnet \
  /opt/cosmos-ltr/publish/LTRTool/LTRTool.dll \
  --help
```

## 9. Validate the published Runbook locally

On an administrator workstation with PowerShell 7.2 and the Az PowerShell modules:

```powershell
az cloud set --name AzureChinaCloud
Connect-AzAccount -Environment AzureChinaCloud
.\automation\Publish-CosmosRunbooks.ps1 -Mode Validate
```

For Azure global, replace `AzureChinaCloud` with `AzureCloud` in both commands.

To create a portal-uploadable file:

```powershell
.\automation\Publish-CosmosRunbooks.ps1 `
  -Mode Generate `
  -OutputDirectory .\portal
```

The generated `Export-CosmosLTR.standalone.ps1` embeds the wrapper module and can
be uploaded directly to an existing Automation Account.

## 10. Publish to Azure Automation

```powershell
.\automation\Publish-CosmosRunbooks.ps1 `
  -Mode Publish `
  -SubscriptionId '<subscription-id>' `
  -ResourceGroupName '<automation-resource-group>' `
  -AutomationAccountName '<automation-account>' `
  -Cloud AzureChinaCloud `
  -LinkMonthlySchedule:$false
```

This:

- creates or updates `Export-CosmosLTR`;
- publishes it as a PowerShell 7.2 Runbook;
- verifies the uploaded content;
- starts no backup job.

To link an existing Automation Schedule, explicitly set:

```powershell
-LinkMonthlySchedule $true `
-ScheduleName '<existing-schedule-name>' `
-HybridWorkerGroupName '<existing-hybrid-worker-group>'
```

The delivery package does not delete any existing Runbook or Schedule. Add or link
new resources explicitly through reviewed change control.

## 11. Start and validate a backup

Example for a NoSQL-only deployment:

```powershell
.\automation\Start-CosmosBackup.ps1 `
  -SubscriptionId '<automation-subscription-id>' `
  -ResourceGroupName '<automation-resource-group>' `
  -AutomationAccountName '<automation-account>' `
  -HybridWorkerGroupName '<worker-group>' `
  -Cloud AzureChinaCloud `
  -Api NoSql `
  -SourceSubscriptionId '<cosmos-subscription-id>' `
  -CosmosResourceGroupName '<cosmos-resource-group>' `
  -AccountName '<cosmos-account>' `
  -DatabaseName '<database>' `
  -NoSqlContainers 'container-a,container-b' `
  -StorageBlobEndpoint 'https://storage.blob.core.chinacloudapi.cn/' `
  -StorageContainerName 'ltr-backups' `
  -ManagedIdentityClientId '<uami-client-id>' `
  -ConfigurationPath '/opt/cosmos-ltr/config.json' `
  -DotNetPath '/usr/bin/dotnet' `
  -ApplicationPath '/opt/cosmos-ltr/publish/LTRTool/LTRTool.dll' `
  -ReplicaRequired $false `
  -LogLevel Verbose `
  -Wait `
  -Confirm:$false
```

This example uses `backup.workingDirectory` from the worker configuration.
Add `-WorkingDirectory '/mnt/another-disk/cosmos-ltr'` for a per-job override.

For Gremlin, use `-Api Gremlin` and `-GremlinGraphs 'graph-a,graph-b'`.

The first successful Recovery Set uses:

```text
cosmos-ltr/<account>/<yyyy-mm>/
  manifest.json
  checksums.json
  metadata/
  data/
  changefeed/
  status/COMPLETED
```

For a Gremlin schema-v2 Recovery Set, the data layout is:

```text
cosmos-ltr/<account>/<yyyy-mm>/
  manifest.json
  checksums.json
  metadata/
    account.json
    databases.json
    containers/<graph>.json
  data/<database>/<graph>/
    vertices/part-00001.json.gz
    vertices/part-00002.json.gz
    edges/part-00001.json.gz
    edges/part-00002.json.gz
  status/COMPLETED
```

Gremlin exports vertices and edges separately. Edge records carry
partition-qualified endpoint identities, and the manifest records vertex,
edge, and per-label counts.

Repeat execution in the same month verifies and reuses the existing `COMPLETED`
Recovery Set. It does not overwrite it.

### 11.1 Gremlin source and PITR

LTRTool reads the configured Gremlin account directly; it does not select a
PITR time or create, isolate, verify, or delete a temporary account. If you
prepare an account with native PITR, configure that account as the source and
keep the graph static throughout export and retries. A live-source Gremlin
export is not a guaranteed point-in-time snapshot.

The archive path and retention use the configured source account name. When
using different temporary account names, manage retention across those account
prefixes separately. Local graph integrity is checked before upload, including
for an externally prepared PITR source.

## 12. Verify Recovery Sets

Read-only inventory on the Hybrid Worker:

```bash
/usr/bin/dotnet \
  /opt/cosmos-ltr/publish/LTRTool/LTRTool.dll \
  inventory \
  --config /opt/cosmos-ltr/config.json \
  --api NoSql
```

Run a separate command for Gremlin to keep Automation/Run Command output below
size limits:

```bash
/usr/bin/dotnet \
  /opt/cosmos-ltr/publish/LTRTool/LTRTool.dll \
  inventory \
  --config /opt/cosmos-ltr/config.json \
  --api Gremlin
```

Inventory verifies primary-region manifest, checksums, byte sizes, and SHA-256. It
also reports Region B as `Verified`, `Unavailable`, or `NotConfigured`.

## 13. Scheduling

Create a monthly Automation Schedule in the existing Automation Account and link it
to `Export-CosmosLTR` with `RunOn=<hybrid-worker-group>`.

Pass the same Options/worker paths used for the manual validation. Schedule
parameters should include:

- API and selected containers/graphs.
- Storage account endpoint/container.
- Managed identity client ID.
- `ReplicaRequired`.
- `ConfigurationPath`, `DotNetPath`, and `ApplicationPath`.
- RU limit, parallelism, timeout, retention, and log level.

Recommended initial RU limits are conservative. Increase only after confirming the
source production workload is not affected.

## 14. 429 and throttling behavior

The RU budget paces the client after responses; it is not an instantaneous
server-side cap. Start conservatively and lower `MaxRuPerSecond` or
`Parallelism` if the source workload sees 429s or degraded latency. NoSQL
uses the SDK retry policy, Gremlin retries transient reads, and ARM metadata
reads retry 429 and transient 5xx. `Retry-After` is honored when available.

With backup resume enabled, retry a failed operation with the same source,
resources, destination, backup ID, month, and paging settings. Do not edit or
rename the checkpoint files. If a NoSQL task already has data but lacks its
original start binding, or loses a full-scan baseline after a range has
sealed, start a fresh operation with a new backup ID. Gremlin resume requires
a static source graph. See the [backup settings](doc/config.md#backup-settings)
and [backup job overrides](doc/config.md#backup-job-overrides).

Staged files are verified and published using same-container server-side
copy. Only a verified set gets `status/COMPLETED`. A failed attempt can retain
local pages and Blob progress when resume is enabled.

### 14.1 NoSQL deletes and Change Feed mode

The default `AllVersionsAndDeletes` captures deletes. `LatestVersion` does
not. For account prerequisites and how to select a mode, see
[NoSQL Change Feed mode](doc/config.md#nosql-change-feed-mode).

Change Feed is collected while the full scans run. An HTTP 304 during the
scan pauses polling for five seconds without sealing the range. When all
ranges in a container have finished scanning, the tool starts final catch-up
from their durable cursors. The export waits for each range to seal, and an
initialization or catch-up timeout blocks publication.

For new NoSQL backups, a live-sample presence mismatch is a warning, not a
substitute for local replay validation. Source-query failures still fail the
operation. With AVD, `CreateOnly Apply` creates the final documents after
local replay; it never sends `DeleteItem` to the target.

### 14.2 NoSQL backup consistency

New NoSQL manifests include `accountMetadata.backupConsistency`:

| Field | Meaning |
| --- | --- |
| `source` | `ConfiguredAccount`: the tool reads the configured account and does not verify that it represents a frozen point in time. |
| `changeFeedBoundary` | `PerFeedRange` if Change Feed positions were recorded, or `None` for a full export without Change Feed sealing. |
| `isPointInTimeSnapshot` | `false` for either mode. A completed export is not a shared point-in-time snapshot. |

`accountMetadata.consistency` is the account's default read consistency when
its metadata was read. Even `Strong` consistency does not put separate range
reads at the same instant.

Each sealed range has its own `changeFeedPositions` entry. The start token
anchors the full scan after the initial HTTP 304; the end token records where
that range's final catch-up reached HTTP 304 after the container's full scans
finished. The delta can also contain changes saved during initialization or
scan-time polling. Final catch-up starts after the same full-scan barrier, but
the ranges can stop at different points. These are opaque cursors, not timestamps.
`startTimeUtc` and `sealTimeUtc` describe the backup operation and manifest
finalization; neither is a recovery point.

If a common time `T` is required, export from a separately verified fixed-time
source, such as a frozen, isolated account restored with native PITR where
supported. LTRTool does not create or verify that source.

## 15. Operational controls

- Do not enable public network access solely for LTRTool. Use existing private
  endpoints and private DNS.
- Keep shared-key access disabled on Storage. Use Microsoft Entra managed identity.
- Keep the backup container private.
- Use `Storage Blob Data Reader` for operators who need download/read-only access.
- Use a dedicated managed identity; do not reuse an identity with broad Contributor
  or Owner permissions.
- Monitor Automation job failures and Recovery Set `COMPLETED` markers.
- Treat `COMPLETED` plus successful primary validation as the minimum local validity
  condition. Require Region B `Verified` when the recovery design depends on it.

## 16. Troubleshooting

| Symptom | Check |
| --- | --- |
| Job fails before writing logs | Confirm PowerShell 7.2 runtime and Hybrid Worker registration. |
| `dotnet host was not found` | Pass the worker's real `DotNetPath`. |
| `LTRTool application was not found` | Pass the real `ApplicationPath` and verify the file exists. |
| 403 from Cosmos `offers` or throughput reads | Assign the custom metadata-reader role to the Hybrid Worker identity. |
| 403 from Blob | Assign `Storage Blob Data Contributor` at the relevant backup and audit-container scopes. |
| `Audit logging flush failed` | Restore audit-container access/network connectivity; review the retained local `.ltr-logs` JSONL file and rerun. |
| Gremlin export 401/403 | Verify `readonlykeys/action` on the Gremlin account and private Gremlin DNS. |
| Secondary DNS failure | Set `ReplicaRequired=false`, or repair the RAGRS `blob_secondary` private endpoint/DNS. |
| 429s or slow export | Lower `MaxRuPerSecond` and `Parallelism`; confirm `Retry-After` is not missing. |
| Same-month rerun does not create a new set | Expected: the existing completed set is revalidated and reused. |

## 17. Restore planning and CreateOnly execution

**Plan** is the default and is read-only. Explicit **Apply** runs the same
preflight and then creates records in pre-created, empty targets in a separate,
isolated account. It requires `CreateOnly`. Neither mode creates resources,
changes policies or throughput, modifies backup blobs, or overwrites or deletes
target data. Run the command directly on the prepared worker; there is no
restore Automation Runbook.

### 17.1 Configuration

Backup and restore use the same `config.json`. Fill in the
[restore settings](doc/config.md#restore-settings) with the completed Blob
backup, the identity, and the source-to-target mappings.

Target databases and containers/graphs must already exist. Planning checks
partition-key paths/kind/version, unique-key policy, and default TTL; indexing
differences are warnings and are never changed automatically. Apply always
reruns preflight, including the empty-target checks. Keep the target isolated
from applications and other restore jobs throughout Apply.

### 17.2 Permissions and storage

Use the existing private endpoints/DNS and a dedicated managed identity:

- Backup Blob container: `Storage Blob Data Reader`.
- Target NoSQL: data-plane read access (for example `Cosmos DB Built-in Data
  Reader`) plus the ARM metadata/throughput read permissions used by the existing
  metadata reader.
- Target Gremlin: ARM account/database/graph/throughput reads and
  `Microsoft.DocumentDB/databaseAccounts/readonlykeys/action`. The planner
  obtains a read-only key in memory and only issues read traversals.

Planning does not need target data-write permissions. In addition to preflight
permissions, Apply needs NoSQL data-plane item-create and query rights scoped to
the target containers (for example a scoped `Cosmos DB Built-in Data Contributor`).
Gremlin Apply needs `Microsoft.DocumentDB/databaseAccounts/listKeys/action`
on the isolated target account to obtain a writable key. Do not assign that
permission to the backup exporter, which needs only a read-only key.

Preflight downloads and verifies the entire selected monthly Recovery Set, even
when only some resources are mapped. Allow space for the downloaded files and
the SQLite identity index. NoSQL documents and Gremlin identities are inspected
using streaming GZIP reads and a disk-backed index rather than loading all
records into memory. `resume.transferBlockSizeMiB` controls the Azure Blob
stream's ranged-download buffer. Apply also stores prepared records in the
local SQLite index before writing; allow space for the uncompressed records
and database overhead. Apply removes its temporary index when the run exits
normally. Download offsets and completed-file checkpoints are not persisted.

The cache contains backup data and identifiers. Restrict its parent-directory
ACL on Windows; new per-run directories use owner-only permissions on Linux.
Downloaded files and reports are retained for inspection. Review and remove
the specific run directory when it is no longer needed.

### 17.3 Run and inspect

```bash
dotnet /opt/cosmos-ltr/publish/LTRTool/LTRTool.dll restore \
  --config /opt/cosmos-ltr/config.json \
  --mode Plan
```

Plan prints the JSON plan and saves
`<workingDirectory>/restore-<timestamp>-<id>/plan.json`. The report includes the
source manifest SHA-256, source/target bindings, record counts, metadata checks,
warnings/errors, and `dataWritten: false`. To execute against the validated
empty targets, run the same command with `--mode Apply`. Apply creates all
vertices of each Gremlin graph before creating its edges, preserving the
vertex and edge IDs and partition-qualified endpoint lookups. Its readback
checks the document or vertex/edge counts before reporting `Completed`.
Apply retains the preflight plan and a separate `apply.json` with the number
of confirmed creates, verified resources, and whether writes were attempted.
Counts alone do not verify every value or application query.

- Exit `0`: `Ready` is a passed read-only plan; `Completed` is a completed and
  count-verified Apply.
- Exit `2`: `Blocked` or invalid command arguments.
- Exit `1`: failed operation, such as a missing/corrupt backup or denied access.
- Exit `130`: cancelled; the staging cache is retained.

If Apply fails or is cancelled after `writesStarted` is true, the target can
contain partial data even if no successful response was acknowledged. Apply
does not roll back or resume into that target. Inspect the report and use a
fresh empty target for the next attempt.

Structured Serilog events include `restoreId`, stage, file progress, counts, and
failure reasons. They are emitted to the console, the configured local audit
JSONL file, and the configured Blob audit container. The JSON plan remains a
restore decision report, not a runtime-log sink.

### 17.4 Format and execution limits

- Only schema-v2 completed Recovery Sets are accepted. Schema v1 is rejected;
  missing completion
  markers, checksum coverage gaps, size/hash/count mismatches, unsafe paths,
  and unknown payload formats are rejected.
- NoSQL planning validates full-export records and Change Feed overlays by
  `id` and partition-key values. LatestVersion omits deletes;
  AllVersionsAndDeletes replays delete identities for validation. Neither mode
  is described as an account-wide transactional snapshot.
- Gremlin planning accepts only schema-v2 part files. It validates all vertices
  before edges, vertex/edge label counts, endpoint partition keys, and endpoint
  references. Missing, duplicate, or contradictory identities and unsupported
  wire shapes are blocked rather than guessed.
- Gremlin Apply restores supported scalar vertex properties, list-cardinality
  vertex values and their meta-properties. Edge properties must have a single
  scalar value (directly or in a singleton `valueMap` array). Unsupported write
  shapes are rejected before creating records.
- Expiring TTL data is blocked until an explicit preservation/reset policy is
  designed. Unsupported partition-path syntax is also blocked.
- Upsert, field-level merge, concurrent restores, resumable writes, and restore
  Automation orchestration are not implemented. Platform-managed NoSQL fields
  (`_rid`, `_self`, `_etag`, `_attachments`, `_ts`) are not copied as user data.

### 17.5 Isolated Azure restore drill

1. Select a completed backup and create a separate, empty target with matching
   partitioning and policies. Give a dedicated test identity the permissions
   above and prevent other writers. Run `Plan` and inspect the source/target
   bindings and expected counts.
2. Run `Apply` with the same configuration. Require `Completed` in `apply.json`
   and confirm every mapped resource was verified. Independently point-read
   selected NoSQL identities and values (including an AVD delete test) or run
   partition-qualified Gremlin traversals to verify vertices, edge endpoints and
   properties. Compare critical queries against the expected data.
3. Keep the plan and Apply report separate from the backup's checksum report.
   Record the Azure cloud, SDK version, and drill results. Dispose of the test
   target using its own approved cleanup procedure.

## 18. Not included

- Provisioning Cosmos DB, Storage, Automation, VM, VNet, or private endpoints.
- Restore overwrite, rollback, and write resumption.
- Continuous incremental backup.
- Rehydration of Archive-tier data.
- Recovery of networking, RBAC, or VM state.
- Gremlin PITR orchestration, temporary-account creation/isolation/deletion, and
  a guaranteed transactional graph cut.

Cosmos DB native continuous backup/PITR remains a separate recovery mechanism and
is not replaced by this logical Recovery Set format.
