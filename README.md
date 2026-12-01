# Cosmos DB Long-Term Retention Tool Deployment Guide

## 1. Purpose

This package installs the Cosmos DB Long-Term Retention Tool (`LTRTool`) and an
Azure Automation PowerShell 7.2 runbook on an existing environment. It does not
create or modify a Cosmos DB account, Storage account, Virtual Network, private
endpoint, Automation Account, or Hybrid Runbook Worker. Read-only restore planning
is available; actual restore execution is not yet included.

The package supports:

- Azure Cosmos DB for NoSQL.
- Azure Cosmos DB for Gremlin.
- A monthly full export to an existing Blob container.
- GZIP JSON Lines data files.
- Schema-v2 Gremlin exports with explicit endpoint partition keys and 500-row
  compressed parts for vertices and edges.
- Account, database, container, and graph metadata.
- SHA-256 checksums, item counts, sampled query validation, and a manifest.
- A `STAGING` to `COMPLETED` publication sequence.
- Read-only inventory of completed monthly Recovery Sets.
- Read-only restore planning for pre-created NoSQL and Gremlin targets.
- 13-month completed-set retention by default.
- Optional read-access geo-redundant (`RA-GRS`/`RA-GZRS`) Region B validation.

NoSQL Change Feed is used only to seal a full export. The current sealing mode is
Latest Version and does not capture delete events.

## 2. Package contents

The generated ZIP contains:

| Path | Purpose |
| --- | --- |
| `tool/source/Common/` | Shared `Common` configuration and cloud-environment source. |
| `tool/source/LTRTool/` | Modular C# source for `LTRTool`. |
| `automation/Export-CosmosLTR.ps1` | Thin PowerShell 7.2 Runbook entry point. |
| `automation/CosmosLtrRunbook/` | Embedded wrapper module for process launch and structured logs. |
| `automation/Publish-CosmosRunbooks.ps1` | Generates, validates, publishes, and verifies the standalone Runbook. |
| `automation/Start-CosmosBackup.ps1` | Starts a parameterized Runbook job on a Hybrid Worker. |
| `config/` | NoSQL and Gremlin export and restore-plan configuration examples. |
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
| Gremlin account | Custom Gremlin key reader (`databaseAccounts/listKeys/action`) | Gremlin API has no native Microsoft Entra data-plane authentication. |
| Gremlin account | Custom Cosmos LTR Gremlin metadata reader | Read account/database/graph and throughput metadata through ARM. |
| Backup Blob container | `Storage Blob Data Contributor` | Upload, verify, mark complete, reuse, and delete expired Recovery Sets. |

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
  -StorageContainerName '<backup-container>'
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
  -StorageContainerName '<backup-container>'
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
.\scripts\cosmos\delivery\Build-CosmosLTRDelivery.ps1 `
  -OutputDirectory .\dist\CosmosLTRDelivery `
  -CreateZip `
  -Force
```

This command does not compile or include any binaries. The delivery process:

1. Copies `LTRTool` and `Common` source.
2. Copies Automation Runbook source and publication/start scripts.
3. Copies configuration examples, worker installer, RBAC script, and this guide.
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

Copy one example from `config/` and replace all placeholder values. The shared
`Common` model remains the configuration implementation for this package.

NoSQL minimum:

```json
{
  "cloudName": "AzureChinaCloud",
  "noSql": {
    "endpoint": "https://account.documents.azure.cn/",
    "accountResourceId": "/subscriptions/sub/resourceGroups/rg/providers/Microsoft.DocumentDB/databaseAccounts/account",
    "database": "database",
    "containers": ["container-a", "container-b"]
  },
  "storage": {
    "blobEndpoint": "https://storage.blob.core.chinacloudapi.cn/",
    "containers": ["ltr-backups"],
    "replicaBlobEndpoint": null
  },
  "backup": {
    "managedIdentityClientId": "00000000-0000-0000-0000-000000000000",
    "retentionMonths": 13,
    "workingDirectory": "/mnt/cosmos-ltr",
    "noSqlContainer": "ltr-backups"
  }
}
```

Gremlin uses `gremlin.accountResourceId`, `gremlin.hostname`, `database`, and
`graphs`. Use `config.gremlin.example.json`.

The examples default to `AzureChinaCloud`. Use `AzureCloud` only when the target
environment is in global Azure, and replace all endpoint suffixes accordingly.

`backup.workingDirectory` is the worker's local backup staging root, not the Blob
destination. Use an absolute path on the managed data disk and grant the Runbook
execution account write access. Both NoSQL and Gremlin use this setting.

Working-directory precedence, highest first:

1. Runbook `WorkingDirectory` / `OptionsJson.WorkingDirectory`, or the direct CLI
   option `--working-directory`.
2. The worker process environment variable `COSMOS_LTR_WORKING_DIRECTORY`.
3. `backup.workingDirectory` in the configuration file.
4. The existing default: `/var/tmp/cosmos-ltr` through the Runbook, or the OS
   temporary directory's `cosmos-ltr` subdirectory when running LTRTool directly.

Omitting the setting or setting it to `null` retains the fallback behavior;
empty or whitespace-only values are rejected.

Set `replicaBlobEndpoint` only when the Storage account supports read access to
secondary (`RAGRS` or `RAGZRS`) and the worker can resolve/access the secondary
endpoint through private DNS/private endpoint. Set `ReplicaRequired` to `false`
for LRS, ZRS, or GRS where the secondary read endpoint is not available.

Do not put keys, Storage SAS tokens, or connection strings in the configuration.
The tool uses Microsoft Entra managed identity. Gremlin obtains the account key
through ARM `listKeys` at runtime and keeps it in process memory.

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

Each schema-v2 vertex record contains `schemaVersion`, `type`, `id`, `label`,
`partitionKey`, and the complete wire-format `properties` object. Each edge
record contains `schemaVersion`, `type`, `id`, `label`, `properties`, and
explicit `outVertex`/`inVertex` objects. Each endpoint carries its own `id`,
`label`, and `partitionKey`; endpoint ambiguity is not reconstructed from an
ID alone.

The Gremlin exporter requests at most 500 vertices or edges per traversal page,
normalizes and writes each page to a separate GZIP part, then requests the next
page. It does not retain the full graph in process memory. The manifest records
total vertex/edge counts and per-label counts.

Repeat execution in the same month verifies and reuses the existing `COMPLETED`
Recovery Set. It does not overwrite it.

### 11.1 Gremlin monthly PITR workflow status

The current export implementation is not yet the complete temporary-account
PITR workflow from the design brief:

| Design requirement | Current implementation |
| --- | --- |
| Monthly `T` and validate that `T` is restorable | Not implemented. |
| Restore native PITR to a temporary Gremlin account at `T` | Not implemented. The exporter reads the configured account directly. |
| Isolate the temporary account and freeze the dataset | Operator responsibility; no orchestration or account-isolation proof is generated. |
| Export account/database/graph metadata | Implemented. |
| Paged compressed vertex export | Implemented in schema v2 as 500-row GZIP parts. |
| Parallel export by partition/range | Not implemented; v2 pages are currently exported sequentially. |
| Paged edge export with complete endpoints | Implemented in schema v2 with `outVertex`/`inVertex` identities and partition keys. |
| Manifest/checksums and vertex/edge label counts | Implemented. |
| Graph-integrity and critical traversal validation | Restore planning validates endpoint integrity, but export-time `graph-integrity.json` is not implemented. |
| Region B validation | Implemented as RA-GRS/RA-GZRS read-endpoint verification, not an explicit secondary-copy operation managed by this tool. |
| Delete temporary PITR account after Region B validation | Not implemented. |
| 13-month retention | Implemented for completed primary Recovery Sets. |

Because the PITR temporary-account stage is absent, v2 pagination is bounded and
recoverable, but a live source account does not provide a fixed monthly snapshot
or transactional graph cut. Do not describe the resulting set as a guaranteed
point-in-time Gremlin recovery point until that orchestration exists.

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
- RU limit, parallelism, timeout, and retention.

Recommended initial RU limits are conservative. Increase only after confirming the
source production workload is not affected.

## 14. 429 and throttling behavior

NoSQL export:

- Uses low-priority queries.
- Limits Feed Range parallelism.
- Applies a token bucket keyed to consumed request units.
- Honors the Cosmos SDK 429 retry policy and SDK `Retry-After` handling.

Gremlin export:

- Reads request charge from status attributes.
- Applies the same token bucket.
- Retries transient/429 responses with `Retry-After` when valid and exponential
  backoff otherwise.
- Uses bounded 500-row `range` pages and streams each page to its own GZIP part.
- Extracts both edge endpoints with labels and partition keys.

ARM metadata reads:

- Retry 429 and transient 5xx responses.
- Honor `Retry-After` when present.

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
| 403 from Blob | Assign `Storage Blob Data Contributor` at the backup container scope. |
| Gremlin 401/403 | Verify `listKeys/action` on the Gremlin account and private Gremlin DNS. |
| Secondary DNS failure | Set `ReplicaRequired=false`, or repair the RAGRS `blob_secondary` private endpoint/DNS. |
| 429s or slow export | Lower `MaxRuPerSecond` and `Parallelism`; confirm `Retry-After` is not missing. |
| Same-month rerun does not create a new set | Expected: the existing completed set is revalidated and reused. |

## 17. Read-only restore planning

The `restore` command currently implements **Plan only**. It does not create
databases/containers, write or delete target data, change policies/throughput,
modify backup blobs, or execute an overwrite. `--mode Apply` is rejected before
configuration loading or Azure access. There is no restore Automation Runbook
yet; run the command directly on the prepared worker.

### 17.1 Configuration

Copy [restore.nosql.example.json](config/restore.nosql.example.json) or
[restore.gremlin.example.json](config/restore.gremlin.example.json) to a local
restore configuration and replace every placeholder. Set the managed identity
client ID to `null` to use the normal credential chain without selecting a
user-assigned identity.

This is a **separate configuration contract** from the export configuration:

| Setting | Meaning |
| --- | --- |
| `source.blobEndpoint`, `source.container` | Read-only access to the existing backup Blob container. |
| `source.account`, `source.month` | Select `cosmos-ltr/<account>/<yyyy-mm>/`; the completed manifest determines the API. |
| `target.accountResourceId`, `target.database` | Existing target account and database in the same Azure cloud. This stage requires a different account from the source. |
| `target.containers` | Explicit source-container-to-target-container or source-graph-to-target-graph mappings. Only mapped resources are planned; ambiguous source names across databases are blocked. |
| `writeMode` | `CreateOnly` requires an empty target. `Upsert` records explicit future whole-record replacement intent and permits planning a nonempty target; it does not execute writes or simulate every item conflict. |
| `workingDirectory` | Local restore cache, disk-backed identity index, and JSON plan root. Defaults to `cosmos-ltr-restore` under the OS temporary directory. |
| `maxRuPerSecond` | Budget for target data-read preflight, using the existing request-charge throttle. |

Target databases and containers/graphs must already exist. Planning checks
partition-key paths/kind/version, unique-key policy, and default TTL; indexing
differences are warnings and are never changed automatically. Actual restore
execution will require a fresh preflight because target state can change.

### 17.2 Permissions and storage

Use the existing private endpoints/DNS and a dedicated managed identity:

- Backup Blob container: `Storage Blob Data Reader`.
- Target NoSQL: data-plane read access (for example `Cosmos DB Built-in Data
  Reader`) plus the ARM metadata/throughput read permissions used by the existing
  metadata reader.
- Target Gremlin: ARM account/database/graph/throughput reads and
  `Microsoft.DocumentDB/databaseAccounts/readonlykeys/action`. The planner
  obtains a read-only key in memory and only issues read traversals.

Planning does not need target data-write or schema-write permissions, and it
does not validate that future execution write permissions have been granted.

The plan downloads and verifies the entire selected monthly Recovery Set, even
when only some resources are mapped. Allow space for the downloaded files and
the SQLite identity index. NoSQL documents and Gremlin identities are inspected
using streaming GZIP reads and a disk-backed index rather than loading all
records into memory.

The cache contains backup data and identifiers. Restrict its parent-directory
ACL on Windows; new per-plan directories use owner-only permissions on Linux.
Files are retained after success, failure, or cancellation for inspection.
Review and remove the specific per-plan cache when it is no longer needed.

### 17.3 Run and inspect

```bash
dotnet /opt/cosmos-ltr/publish/LTRTool/LTRTool.dll restore \
  --config /opt/cosmos-ltr/restore.json \
  --mode Plan
```

The command prints the JSON plan and saves
`<workingDirectory>/restore-<timestamp>-<id>/plan.json`. The report includes the
source manifest SHA-256, source/target bindings, record counts, metadata checks,
warnings/errors, and `dataWritten: false`.

- Exit `0`: `Ready` means this read-only preflight passed, **not** that data was
  restored or that execution is available.
- Exit `2`: `Blocked` or invalid command arguments.
- Exit `1`: failed operation, such as a missing/corrupt backup or denied access.
- Exit `130`: cancelled; the staging cache is retained.

Structured Serilog events include `restoreId`, stage, file progress, counts, and
failure reasons. They go to the existing console sink, not a local log file or
Blob. The JSON plan is a local audit report, not a runtime-log sink.

### 17.4 Format limits and next phase

- Only schema-v2 completed Recovery Sets are accepted. Schema v1 is rejected;
  missing completion
  markers, checksum coverage gaps, size/hash/count mismatches, unsafe paths,
  and unknown payload formats are rejected.
- NoSQL planning validates full-export records and Change Feed overlays by
  `id` and partition-key values. LatestVersion does not capture deletes, so the
  result is not an exact point-in-time recovery guarantee.
- Gremlin planning accepts only schema-v2 part files. It validates all vertices
  before edges, vertex/edge label counts, endpoint partition keys, and endpoint
  references. Missing, duplicate, or contradictory identities and unsupported
  wire shapes are blocked rather than guessed.
- Expiring TTL data is blocked until an explicit preservation/reset policy is
  designed. Unsupported partition-path syntax is also blocked.
- Upsert execution, field-level merge semantics, target concurrency control,
  resumable writes, post-write verification, and restore Automation orchestration
  remain for the execution phase. Extra target data will not be implicitly deleted.

Local regression checks (no Azure resources are contacted):

```powershell
Set-Location .\tool\source
dotnet test .\LTRTool.Tests\LTRTool.Tests.csproj --configuration Release
```

The existing `tests/WorkingDirectory.Tests.ps1` checks can also be run with
Pester after building Release; they require PowerShell 7.6 to load .NET 10 assemblies.

## 18. Not included

- Provisioning Cosmos DB, Storage, Automation, VM, VNet, or private endpoints.
- Actual restore writes from Recovery Sets (only read-only planning is implemented).
- Continuous incremental backup.
- NoSQL All Versions and Deletes Change Feed.
- Rehydration of Archive-tier data.
- Recovery of networking, RBAC, or VM state.
- Gremlin PITR orchestration, temporary-account creation/isolation/deletion, and
  a guaranteed transactional graph cut.

Cosmos DB native continuous backup/PITR remains a separate recovery mechanism and
is not replaced by this logical Recovery Set format.
