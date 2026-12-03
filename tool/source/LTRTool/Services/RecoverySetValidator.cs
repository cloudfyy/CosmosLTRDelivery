using System.Text.Json.Nodes;
using Serilog;
using Serilog.Events;

namespace CosmosLab.LTRTool;

public static class RecoverySetValidator
{
    public const string SampleQueryModeProperty = "sampleQueryValidationMode";
    public const string LiveSourceObservationMode = "LiveSourceObservation";

    public static async Task<RecoveryValidation> ValidateAsync(
        RecoveryManifest manifest,
        IReadOnlyList<LocalRecoveryFile> files,
        string workRoot,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var validationLogger = logger.ForContext(typeof(RecoverySetValidator))
            .ForContext("stage", "backupValidation");
        try
        {
            await ValidateAsync(files, manifest.Containers, cancellationToken);
            var warnings = manifest.Validation.Warnings.ToList();
            foreach (var sample in manifest.Validation.SampleQueries)
            {
                var container = manifest.Containers.SingleOrDefault(container =>
                    container.Database == sample.Database &&
                    container.Container == sample.Container) ??
                    throw new InvalidDataException(
                        "A sample query references an unknown recovery resource.");
                if (!IsLiveSourceObservation(container))
                {
                    if (!sample.Passed)
                    {
                        throw new InvalidDataException(
                            $"Sample-query validation failed for {sample.Database}/{sample.Container}.");
                    }
                    continue;
                }

                warnings.Add(
                    "NoSQL live-source sample comparisons are observations, not proof of backup state. " +
                    "Backup integrity was checked by local identity/delete replay.");
                validationLogger.Write(
                    sample.Passed ? LogEventLevel.Debug : LogEventLevel.Warning,
                    "Live NoSQL source sample recorded as an observation. " +
                    "Database={Database} Container={Container} BaseRecords={BaseRecords} " +
                    "ResultCount={ResultCount} BaselinePresenceMatches={BaselinePresenceMatches} " +
                    "ValidationMode={ValidationMode}",
                    sample.Database, sample.Container, container.ItemCount,
                    sample.ResultCount, sample.Passed, LiveSourceObservationMode);
            }

            if (manifest.Containers.Length != 0)
            {
                var localFiles = files.ToDictionary(
                    file => file.RelativePath, file => file.LocalPath, StringComparer.Ordinal);
                var validationRoot = Path.Combine(
                    workRoot, ".validation", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(validationRoot);
                try
                {
                    using var inspector = new RestoreDataInspector(
                        Path.Combine(validationRoot, "identities.sqlite3"), validationLogger);
                    foreach (var container in manifest.Containers)
                    {
                        var inspection = await inspector.InspectBackupAsync(
                            manifest, localFiles, container, cancellationToken);
                        if (container.Api == nameof(LtrApi.Gremlin))
                        {
                            validationLogger.Information(
                                "Gremlin backup graph validated before publication. " +
                                "BackupId={BackupId} Database={Database} Graph={Graph} " +
                                "Vertices={VertexCount} Edges={EdgeCount}",
                                manifest.BackupId, container.Database, container.Container,
                                inspection.Vertices, inspection.Edges);
                            continue;
                        }

                        validationLogger.Information(
                            "NoSQL backup replay validated before publication. " +
                            "BackupId={BackupId} Database={Database} Container={Container} " +
                            "BaseRecords={BaseRecords} DeltaRecords={DeltaRecords} " +
                            "ExpectedDocuments={ExpectedDocuments}",
                            manifest.BackupId, container.Database, container.Container,
                            inspection.BaseRecords, inspection.DeltaRecords,
                            inspection.ExpectedDocuments);
                    }
                }
                finally
                {
                    Directory.Delete(validationRoot, recursive: true);
                }
            }
            return manifest.Validation with
            {
                ItemCountsValid = true,
                ChecksumsValid = true,
                SampleQueriesValid = true,
                Warnings = warnings.Distinct(StringComparer.Ordinal).ToArray()
            };
        }
        catch (InvalidDataException error)
        {
            validationLogger.Error(
                error, "Backup source validation failed before publication. BackupId={BackupId}",
                manifest.BackupId);
            throw;
        }
    }

    public static async Task ValidateAsync(
        IReadOnlyList<LocalRecoveryFile> files,
        IReadOnlyList<ContainerRecoveryMetadata> containers,
        CancellationToken cancellationToken = default)
    {
        foreach (var file in files)
        {
            await ValidateFileAsync(file, cancellationToken);
        }

        foreach (var container in containers)
        {
            var prefix = $"data/{container.Database}/{container.Container}/";
            var exportedCount = files
                .Where(file => file.RelativePath.StartsWith(prefix, StringComparison.Ordinal))
                .Sum(file => file.ItemCount);
            if (exportedCount != container.ItemCount)
            {
                throw new InvalidDataException(
                    $"Exported item-count validation failed for " +
                    $"'{container.Database}/{container.Container}': expected {container.ItemCount}, " +
                    $"found {exportedCount}.");
            }
        }

    }

    public static async Task ValidateFileAsync(
        LocalRecoveryFile file,
        CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(file.LocalPath);
        if (!info.Exists || info.Length != file.ByteCount)
        {
            throw new InvalidDataException(
                $"Local file validation failed for '{file.RelativePath}'.");
        }
        var hash = await FileIntegrity.ComputeSha256Async(file.LocalPath, cancellationToken);
        if (!string.Equals(hash, file.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Local hash validation failed for '{file.RelativePath}'.");
        }
    }

    private static bool IsLiveSourceObservation(ContainerRecoveryMetadata container)
    {
        if (!container.ContainerProperties.TryGetPropertyValue(
                SampleQueryModeProperty, out var value))
        {
            return false;
        }
        if (container.Api != "NoSql" ||
            value is not JsonValue modeValue ||
            !modeValue.TryGetValue<string>(out var mode) ||
            mode != LiveSourceObservationMode)
        {
            throw new InvalidDataException(
                $"Unsupported sample-query validation mode for {container.Database}/{container.Container}.");
        }
        return true;
    }
}
