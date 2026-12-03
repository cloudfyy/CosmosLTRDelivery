using Azure.Core;
using CosmosLab.Common;
using Serilog;
using Serilog.Context;

namespace CosmosLab.LTRTool;

public sealed class LtrApplication : IAsyncDisposable
{
    private readonly LtrOptions options;
    private readonly ILogger logger;

    public LtrApplication(LtrOptions options, ILogger logger)
    {
        this.options = options;
        this.logger = logger.ForContext<LtrApplication>();
    }

    public async Task<LtrApplicationResult> RunAsync(
        CancellationToken cancellationToken = default)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var runtime = CreateRuntime();
        var cloud = runtime.Cloud;
        var resolution = runtime.Resolution;
        var credential = runtime.Credential;
        var workingDirectory = runtime.WorkingDirectory;
        var resume = runtime.Resume;
        if (runtime.NoSqlChangeFeedMode ==
                CosmosLab.Common.NoSqlChangeFeedMode.AllVersionsAndDeletes &&
            options.ChangeFeedCatchUpSeconds == 0 &&
            resolution.Targets.Any(target => target.Api == LtrApi.NoSql))
        {
            throw new ArgumentException(
                "AllVersionsAndDeletes requires a positive " +
                "--change-feed-catch-up-seconds value.");
        }
        var throttle = new RequestChargeThrottle(options.MaxRuPerSecond, logger);
        var metadata = new CosmosMetadataService(
            new ArmThroughputMetadataService(cloud, credential, logger),
            logger);
        var noSqlExporter = new NoSqlExportService(
            throttle, metadata, resume, runtime.NoSqlChangeFeedMode, logger);
        var gremlinExporter = new GremlinExportService(
            metadata, throttle, resume, logger);
        var finalizer = new RecoverySetFinalizer(logger);
        var results = new List<LtrExportResult>();

        Directory.CreateDirectory(workingDirectory);
        foreach (var target in resolution.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startedForTarget = DateTimeOffset.UtcNow;
            var backupId = options.BackupId ??
                $"cosmos-{target.AccountName}-{startedForTarget:yyyy-MM}";
            var existingStorage = new RecoverySetStorage(
                target.PrimaryBlobEndpoint,
                target.ReplicaBlobEndpoint,
                credential,
                target.BlobContainerName,
                logger,
                resume);
            var existingLocation = RecoverySetStorage.CreateLocation(
                target.AccountName,
                backupId,
                startedForTarget,
                options.BackupMonth);
            var existing = await existingStorage.ReadCompletedSetAsync(
                existingLocation,
                target,
                options.RequireReplica,
                TimeSpan.FromMinutes(10),
                cancellationToken);
            if (resume.Enabled)
            {
                await existingStorage.CleanupExpiredOperationsAsync(
                    workingDirectory,
                    target.AccountName,
                    DateTimeOffset.UtcNow,
                    resume,
                    cancellationToken);
            }
            if (existing is not null)
            {
                ValidateCompletedChangeFeedMode(target, existing.Manifest, runtime);
                results.Add(existing.Result);
                var completedDescriptor = CreateOperationDescriptor(
                    existingLocation, target, options.CloudName, resume,
                    runtime.NoSqlChangeFeedMode);
                await existingStorage.CleanupCompletedOperationAsync(
                    existingLocation, completedDescriptor, resume, cancellationToken);
                BackupCheckpointStore.TryDeleteIfUnlocked(
                    workingDirectory,
                    resume,
                    completedDescriptor,
                    logger);
                continue;
            }
            var descriptor = CreateOperationDescriptor(
                existingLocation, target, options.CloudName, resume,
                runtime.NoSqlChangeFeedMode);
            var operationLocation = resume.Enabled
                ? existingLocation
                : existingLocation with
                {
                    StagingPrefix =
                        $"{existingLocation.StagingPrefix}/one-shot-{Guid.NewGuid():N}"
                };
            var checkpointBase = resume.Enabled
                ? workingDirectory
                : Path.Combine(
                    workingDirectory,
                    $".ltr-one-shot-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}");
            var checkpointSettings = resume.Enabled
                ? resume
                : resume with
                {
                    Enabled = true,
                    StateDirectory = ".ltr-checkpoint"
                };
            BackupCheckpointStore? checkpoints = null;
            BackupBlobOperationLease? blobLease = null;
            AccountExportResult export;
            var completed = false;
            try
            {
                if (resume.Enabled)
                {
                    blobLease = await existingStorage.AcquireOperationLeaseAsync(
                        existingLocation,
                        descriptor,
                        startedForTarget,
                        resume,
                        cancellationToken);
                }
                var operationStartedUtc = blobLease?.StartedUtc ?? startedForTarget;
                checkpoints = BackupCheckpointStore.Create(
                    checkpointBase,
                    checkpointSettings,
                    descriptor,
                    logger,
                    operationStartedUtc);
                using var backupIdLogContext = LogContext.PushProperty(
                    "backupId", descriptor.BackupId);
                using var operationLogContext = LogContext.PushProperty(
                    "operationFingerprint", checkpoints.Fingerprint);
                var targetWorkRoot = checkpoints.OperationRoot;
                logger.Information(
                    "Starting LTR full export. Account={Account} Api={Api} Database={Database} " +
                    "Containers={Containers} Parallelism={Parallelism} MaxRuPerSecond={MaxRuPerSecond} " +
                    "WorkingDirectory={WorkingDirectory} ResumeEnabled={ResumeEnabled} " +
                    "OperationFingerprint={OperationFingerprint}",
                    target.AccountName, target.Api, target.DatabaseName,
                    target.Resources, options.Parallelism, options.MaxRuPerSecond,
                    workingDirectory, resume.Enabled, checkpoints.Fingerprint);
                export = target.Api switch
                {
                    LtrApi.NoSql => await noSqlExporter.ExportAsync(
                        target, options, credential, targetWorkRoot, checkpoints, cancellationToken),
                    LtrApi.Gremlin => await gremlinExporter.ExportAsync(
                        target, options, cloud, credential, targetWorkRoot, checkpoints, cancellationToken),
                    _ => throw new InvalidOperationException($"Unsupported target API: {target.Api}")
                };
                blobLease?.ThrowIfLost();
                results.Add(await finalizer.FinalizeAsync(
                    export,
                    options,
                    targetWorkRoot,
                    operationLocation,
                    resume,
                    blobLease,
                    cancellationToken));
                blobLease?.ThrowIfLost();
                if (blobLease is not null)
                {
                    await blobLease.CompleteAsync(cancellationToken);
                }
                completed = true;
            }
            finally
            {
                var operationRoot = checkpoints?.OperationRoot;
                if (checkpoints is not null)
                {
                    await checkpoints.DisposeAsync();
                }
                if (blobLease is not null)
                {
                    await blobLease.DisposeAsync();
                }
                if (!resume.Enabled && !completed)
                {
                    await existingStorage.DeleteStagingAsync(
                        operationLocation, CancellationToken.None);
                }
                if ((!resume.Enabled || completed) &&
                    operationRoot is not null &&
                    Directory.Exists(operationRoot))
                {
                    Directory.Delete(operationRoot, recursive: true);
                    logger.Information(
                        "Backup local checkpoint cleaned after completion. OperationRoot={OperationRoot}",
                        operationRoot);
                }
                if (!resume.Enabled && Directory.Exists(checkpointBase))
                {
                    Directory.Delete(checkpointBase, recursive: true);
                }
            }
        }

        return new LtrApplicationResult(
            "Completed",
            startedUtc.ToString("O"),
            DateTimeOffset.UtcNow.ToString("O"),
            results.ToArray());
    }

    public async Task<LtrInventoryResult> InventoryAsync(
        CancellationToken cancellationToken = default)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var runtime = CreateRuntime();
        var results = new List<RecoverySetInventoryItem>();
        foreach (var target in runtime.Resolution.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var storage = new RecoverySetStorage(
                target.PrimaryBlobEndpoint,
                target.ReplicaBlobEndpoint,
                runtime.Credential,
                target.BlobContainerName,
                logger);
            results.AddRange(await storage.InventoryAsync(
                target,
                options.BackupMonth,
                options.Api != LtrApi.Both,
                requireReplica: false,
                TimeSpan.FromMinutes(10),
                cancellationToken));
        }
        return new LtrInventoryResult(
            "Completed",
            startedUtc.ToString("O"),
            DateTimeOffset.UtcNow.ToString("O"),
            [.. results]);
    }

    private LtrRuntimeContext CreateRuntime()
    {
        var configuration = LtrConfiguration.Load(options.ConfigurationPath);
        if (!string.Equals(configuration.CloudName, options.CloudName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The configuration cloud '{configuration.CloudName}' does not match '{options.CloudName}'.");
        }
        var cloud = CloudEnvironment.For(options.CloudName);
        var resolution = new LtrTargetResolver().Resolve(options, configuration);
        var credential = cloud.CreateCredential(
            options.ManagedIdentityClientId ?? configuration.Backup?.ManagedIdentityClientId);
        return new LtrRuntimeContext(
            cloud,
            resolution,
            credential,
            options.ResolveWorkingDirectory(configuration),
            configuration.Backup?.Resume ?? new CosmosLab.Common.LtrResumeSettings(),
            configuration.Backup?.NoSqlChangeFeedMode ??
                NoSqlChangeFeedMode.AllVersionsAndDeletes);
    }

    private void ValidateCompletedChangeFeedMode(
        LtrTarget target,
        RecoveryManifest manifest,
        LtrRuntimeContext runtime)
    {
        if (target.Api != LtrApi.NoSql || options.ChangeFeedCatchUpSeconds == 0)
        {
            return;
        }
        var expected = runtime.NoSqlChangeFeedMode.ToString();
        if (manifest.Containers.Any(container =>
                container.ChangeFeedMode != expected ||
                !container.ChangeFeedSealed))
        {
            throw new InvalidOperationException(
                $"The completed recovery set uses a different or unsealed NoSQL Change Feed mode. " +
                $"Expected={expected}. BackupId={manifest.BackupId}. " +
                "Use a new backup ID or an explicit recovery month for the new mode.");
        }
    }

    private static BackupOperationDescriptor CreateOperationDescriptor(
        RecoverySetLocation location,
        LtrTarget target,
        string cloudName,
        CosmosLab.Common.LtrResumeSettings resume,
        NoSqlChangeFeedMode noSqlChangeFeedMode)
    {
        var sourceCheckpointProfile = target.Api == LtrApi.NoSql
            ? noSqlChangeFeedMode == NoSqlChangeFeedMode.LatestVersion
                ? $"NoSql|pageSize={resume.NoSqlPageSize}|maxPageBytes={resume.NoSqlMaxPageBytes}"
                : $"NoSql|changeFeedMode=AllVersionsAndDeletes|" +
                  $"pageSize={resume.NoSqlPageSize}|maxPageBytes={resume.NoSqlMaxPageBytes}"
            : $"Gremlin|schema=2|pageSize={resume.GremlinPageSize}|" +
              $"maxPageBytes={resume.GremlinMaxPageBytes}";
        return new BackupOperationDescriptor(
            RecoverySetSchema.CurrentVersion,
            location.BackupId,
            location.Month,
            target.Api.ToString(),
            target.AccountName,
            target.AccountResourceId,
            target.DataEndpoint,
            target.DatabaseName,
            target.Resources,
            target.PrimaryBlobEndpoint,
            target.BlobContainerName,
            cloudName,
            sourceCheckpointProfile);
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}

public sealed record LtrApplicationResult(
    string Status,
    string StartedUtc,
    string CompletedUtc,
    LtrExportResult[] RecoverySets);

public sealed record LtrRuntimeContext(
    CloudEnvironment Cloud,
    TargetResolution Resolution,
    TokenCredential Credential,
    string WorkingDirectory,
    CosmosLab.Common.LtrResumeSettings Resume,
    NoSqlChangeFeedMode NoSqlChangeFeedMode);
