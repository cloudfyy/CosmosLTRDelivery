using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class RecoverySetFinalizer
{
    private readonly ILogger logger;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public RecoverySetFinalizer(ILogger logger)
    {
        this.logger = logger.ForContext<RecoverySetFinalizer>();
    }

    public async Task<LtrExportResult> FinalizeAsync(
        AccountExportResult export,
        LtrOptions options,
        string workRoot,
        RecoverySetLocation location,
        CosmosLab.Common.LtrResumeSettings resume,
        BackupBlobOperationLease? operationLease,
        CancellationToken cancellationToken)
    {
        var startedUtc = export.StartedUtc;
        Action? validateOperation = operationLease is null
            ? null
            : operationLease.ThrowIfLost;
        var storage = new RecoverySetStorage(
            export.Target.PrimaryBlobEndpoint,
            export.Target.ReplicaBlobEndpoint,
            export.Credential,
            export.Target.BlobContainerName,
            logger,
            resume,
            validateOperation);
        var stagedFiles = export.Files.ToList();

        var itemCountValid = export.ItemCounts.All(item => item.Value >= 0);
        var checksumValid = stagedFiles.All(file => file.ByteCount >= 0 &&
            file.Sha256.Length == 64);
        if (!itemCountValid || !checksumValid)
        {
            throw new InvalidDataException(
                "Local export validation failed before staging.");
        }

        var checksums = new ChecksumManifest(
            RecoverySetSchema.CurrentVersion,
            location.BackupId,
            stagedFiles.Select(ToRecoveryFile).ToArray());
        var checksumsPath = Path.Combine(workRoot, "checksums.json");
        await File.WriteAllTextAsync(
            checksumsPath,
            JsonSerializer.Serialize(checksums, JsonOptions),
            new UTF8Encoding(false),
            cancellationToken);
        stagedFiles.Add(await FileIntegrity.CreateRecordAsync(
            "checksums.json", workRoot, 1, 0, cancellationToken));

        var initialValidation = new RecoveryValidation(
            ItemCountsValid: true,
            ChecksumsValid: true,
            SampleQueriesValid: true,
            ReplicaValidated: false,
            SampleQueries: export.SampleQueries,
            Warnings: export.Warnings.ToArray());
        var manifest = BuildManifest(
            options,
            export,
            location,
            startedUtc,
            DateTimeOffset.UtcNow,
            stagedFiles,
            initialValidation,
            new ReplicationValidation(
                options.RequireReplica,
                export.Target.ReplicaBlobEndpoint is null ? "NotConfigured" : "Pending",
                export.Target.ReplicaBlobEndpoint?.AbsoluteUri.TrimEnd('/'),
                0,
                0,
                null),
            status: "Staging");
        var validation = await RecoverySetValidator.ValidateAsync(
            manifest, stagedFiles, workRoot, logger, cancellationToken);
        manifest = RecordBackupConsistency(manifest with { Validation = validation }, logger);
        var manifestPath = Path.Combine(workRoot, "manifest.json");
        await WriteManifestAsync(manifestPath, manifest, cancellationToken);
        stagedFiles.Add(await FileIntegrity.CreateRecordAsync(
            "manifest.json", workRoot, 1, 0, cancellationToken));

        await storage.PrepareAsync(
            location, operationLease?.IsNew ?? true, cancellationToken);
        await storage.StageFilesAsync(location, stagedFiles, cancellationToken);
        await storage.PromoteAsync(location, stagedFiles, cancellationToken);

        var replicaValidation = await storage.VerifyReplicaAsync(
            location,
            stagedFiles,
            options.RequireReplica,
            TimeSpan.FromMinutes(10),
            cancellationToken);
        var completedManifest = manifest with
        {
            SealTimeUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Validation = manifest.Validation with
            {
                ReplicaValidated = !options.RequireReplica || replicaValidation.Status == "Verified"
            },
            Replication = replicaValidation,
            Status = "Completed"
        };
        await WriteManifestAsync(manifestPath, completedManifest, cancellationToken);
        var finalManifestFile = await FileIntegrity.CreateRecordAsync(
            "manifest.json", workRoot, 1, 0, cancellationToken);
        await storage.StageFilesAsync(location, [finalManifestFile], cancellationToken);
        await storage.PromoteAsync(location, [finalManifestFile], cancellationToken);
        if (export.Target.ReplicaBlobEndpoint is not null)
        {
            replicaValidation = await storage.VerifyReplicaAsync(
                location,
                [finalManifestFile],
                options.RequireReplica,
                TimeSpan.FromMinutes(10),
                cancellationToken);
        }

        await storage.CompleteAsync(
            location,
            $"Completed {location.BackupId} at {DateTimeOffset.UtcNow:O}{Environment.NewLine}",
            cancellationToken);
        await storage.DeleteExpiredRecoverySetsAsync(
            export.Target.AccountName,
            DateTimeOffset.UtcNow,
            options.RetentionMonths,
            cancellationToken);

        var completedFiles = stagedFiles
            .Where(file => file.RelativePath != "manifest.json")
            .Append(finalManifestFile)
            .ToArray();
        logger.Information(
            "Monthly recovery set {BackupId} is complete for {Account}: {Items} items, {Files} files, {Bytes} bytes",
            location.BackupId, export.Target.AccountName,
            export.ItemCounts.Values.Sum(),
            completedFiles.Length,
            completedFiles.Sum(file => file.ByteCount));
        return new LtrExportResult(
            location.BackupId,
            "Completed",
            location.FinalPrefix,
            export.Target.AccountName,
            export.Target.Api.ToString(),
            export.ItemCounts.Values.Sum(),
            completedFiles.Length,
            completedFiles.Sum(file => file.ByteCount),
            export.Files.Sum(file => file.RequestCharge) +
                export.SampleQueries.Sum(sample => sample.RequestCharge),
            startedUtc.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            location.ManifestPath,
            location.ChecksumsPath);
    }

    internal static RecoveryManifest RecordBackupConsistency(RecoveryManifest manifest, ILogger logger)
    {
        if (manifest.SourceApi != nameof(LtrApi.NoSql))
        {
            return manifest;
        }

        var hasRangeBoundaries = manifest.ChangeFeedPositions.Length != 0;
        var changeFeedBoundary = hasRangeBoundaries ? "PerFeedRange" : "None";
        var accountMetadata = manifest.AccountMetadata.DeepClone().AsObject();
        accountMetadata["backupConsistency"] = new JsonObject
        {
            ["source"] = "ConfiguredAccount",
            ["changeFeedBoundary"] = changeFeedBoundary,
            ["isPointInTimeSnapshot"] = false
        };
        var warning = hasRangeBoundaries
            ? "NoSQL Change Feed positions are independent range boundaries, not a shared point-in-time snapshot."
            : "NoSQL full export was not sealed with Change Feed and is not a point-in-time snapshot.";

        logger.Information(
            "NoSQL backup consistency recorded. SourceAccount={SourceAccount} " +
            "AccountDefaultReadConsistency={AccountDefaultReadConsistency} " +
            "ChangeFeedBoundary={ChangeFeedBoundary} SealedRangeCount={SealedRangeCount}",
            manifest.SourceAccount, accountMetadata["consistency"]?.GetValue<string>(),
            changeFeedBoundary, manifest.ChangeFeedPositions.Length);

        return manifest with
        {
            AccountMetadata = accountMetadata,
            Validation = manifest.Validation with
            {
                Warnings = [.. manifest.Validation.Warnings, warning]
            }
        };
    }

    private static RecoveryManifest BuildManifest(
        LtrOptions options,
        AccountExportResult export,
        RecoverySetLocation location,
        DateTimeOffset startUtc,
        DateTimeOffset sealUtc,
        IReadOnlyList<LocalRecoveryFile> files,
        RecoveryValidation validation,
        ReplicationValidation replication,
        string status)
    {
        var recoveryFiles = files
            .Where(file => file.RelativePath != "manifest.json")
            .Select(ToRecoveryFile)
            .ToArray();
        return new RecoveryManifest(
            RecoverySetSchema.CurrentVersion,
            location.BackupId,
            startUtc.ToString("O", CultureInfo.InvariantCulture),
            sealUtc.ToString("O", CultureInfo.InvariantCulture),
            export.Target.AccountName,
            export.Target.Api.ToString(),
            options.SourceRegion ?? export.ReadableRegions.FirstOrDefault() ?? "unknown",
            options.CloudName,
            "Microsoft.Azure.Cosmos",
            typeof(Microsoft.Azure.Cosmos.CosmosClient).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion ?? "unknown",
            export.AccountMetadata,
            export.DatabaseMetadata,
            export.Containers,
            export.ItemCounts,
            recoveryFiles,
            export.ChangeFeedPositions,
            validation,
            replication,
            status);
    }

    private static RecoveryFile ToRecoveryFile(LocalRecoveryFile file) => new(
        file.RelativePath,
        file.ByteCount,
        file.Sha256,
        file.ItemCount,
        file.RequestCharge);

    private static async Task WriteManifestAsync(
        string path,
        RecoveryManifest manifest,
        CancellationToken cancellationToken) =>
        await File.WriteAllTextAsync(
            path,
            JsonSerializer.Serialize(manifest, JsonOptions),
            new UTF8Encoding(false),
            cancellationToken);

}
