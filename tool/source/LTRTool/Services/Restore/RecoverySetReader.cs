using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using CosmosLab.Common;
using Serilog;

namespace CosmosLab.LTRTool;

public interface IRecoverySetSource
{
    Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken);
}

public sealed class BlobRecoverySetSource : IRecoverySetSource
{
    private readonly BlobContainerClient container;
    private readonly string prefix;
    private readonly int downloadBufferSize;

    public BlobRecoverySetSource(
        RestoreSourceSettings source,
        TokenCredential credential,
        LtrResumeSettings? resume = null)
    {
        var effectiveResume = resume ?? new LtrResumeSettings();
        effectiveResume.Validate("Restore");
        container = new BlobServiceClient(new Uri(source.BlobEndpoint), credential)
            .GetBlobContainerClient(source.Container);
        prefix = RecoverySetStorage.GetRecoverySetPrefix(source.Account, source.Month);
        downloadBufferSize = effectiveResume.TransferBlockSizeBytes;
    }

    public Task<Stream> OpenReadAsync(
        string relativePath,
        CancellationToken cancellationToken) =>
        container.GetBlobClient($"{prefix}/{relativePath}").OpenReadAsync(
            new BlobOpenReadOptions(allowModifications: false)
            {
                BufferSize = downloadBufferSize
            },
            cancellationToken);
}

public sealed class RecoverySetReader
{
    private readonly IRecoverySetSource source;
    private readonly ILogger logger;
    private static readonly JsonSerializerOptions JsonOptions = new(LtrJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    public RecoverySetReader(IRecoverySetSource source, ILogger logger)
    {
        this.source = source;
        this.logger = logger.ForContext<RecoverySetReader>().ForContext("stage", "sourceDownload");
    }

    public async Task<ValidatedRecoverySet> ReadAsync(
        RestoreConfiguration configuration,
        string workRoot,
        CancellationToken cancellationToken = default)
    {
        logger.Information(
            "Validating completed recovery set. SourceAccount={SourceAccount} Month={Month}",
            configuration.Source.Account, configuration.Source.Month);
        await using (await source.OpenReadAsync("status/COMPLETED", cancellationToken))
        {
        }
        Directory.CreateDirectory(workRoot);
        var manifestPath = await DownloadAsync("manifest.json", workRoot, cancellationToken);
        var manifest = await ReadJsonAsync<RecoveryManifest>(manifestPath, cancellationToken);
        ValidateManifest(manifest, configuration);

        var checksumsPath = await DownloadAsync("checksums.json", workRoot, cancellationToken);
        var checksums = await ReadJsonAsync<ChecksumManifest>(checksumsPath, cancellationToken);
        if (checksums.SchemaVersion != RecoverySetSchema.CurrentVersion)
        {
            throw new InvalidDataException("Unsupported recovery-set checksum schema version.");
        }
        RecoverySetStorage.ValidateChecksums(manifest, checksums);
        var expectedPaths = manifest.Files.Where(file => file.Path != "checksums.json")
            .Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        if (checksums.Files.Select(file => file.Path).Distinct(StringComparer.Ordinal).Count() !=
                checksums.Files.Length ||
            !expectedPaths.SetEquals(checksums.Files.Select(file => file.Path)))
        {
            throw new InvalidDataException(
                "Recovery-set checksums must cover every payload file exactly once.");
        }

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            var path = file.Path == "checksums.json"
                ? checksumsPath
                : await DownloadAsync(file.Path, workRoot, cancellationToken);
            await RecoverySetValidator.ValidateFileAsync(
                new LocalRecoveryFile(file.Path, path, file.ItemCount, file.Bytes,
                    file.Sha256, file.RequestCharge), cancellationToken);
            logger.Information(
                "Recovery file verified. File={File} Bytes={Bytes}", file.Path, file.Bytes);
            files.Add(file.Path, path);
        }
        await using (await source.OpenReadAsync("status/COMPLETED", cancellationToken))
        {
        }
        logger.Information(
            "Recovery-set integrity validation completed. BackupId={BackupId} Files={FileCount} Bytes={Bytes}",
            manifest.BackupId, manifest.Files.Length, manifest.Files.Sum(file => file.Bytes));
        return new ValidatedRecoverySet(
            manifest,
            await FileIntegrity.ComputeSha256Async(manifestPath, cancellationToken),
            files);
    }

    private static void ValidateManifest(
        RecoveryManifest manifest,
        RestoreConfiguration configuration)
    {
        if (manifest.SchemaVersion != RecoverySetSchema.CurrentVersion)
        {
            throw new InvalidDataException("Unsupported recovery-set schema version.");
        }
        if (manifest.Status != "Completed" ||
            manifest.SourceAccount != configuration.Source.Account ||
            manifest.Cloud != configuration.CloudName ||
            string.IsNullOrWhiteSpace(manifest.BackupId) ||
            !manifest.BackupId.EndsWith($"-{configuration.Source.Month}", StringComparison.Ordinal) ||
            manifest.SourceApi is not ("NoSql" or "Gremlin"))
        {
            throw new InvalidDataException(
                "Recovery-set identity, cloud, API, month, or completion status does not match.");
        }
        ArgumentNullException.ThrowIfNull(manifest.Validation);
        ArgumentNullException.ThrowIfNull(manifest.Files);
        ArgumentNullException.ThrowIfNull(manifest.Containers);
        ArgumentNullException.ThrowIfNull(manifest.ItemCounts);
        ArgumentNullException.ThrowIfNull(manifest.ChangeFeedPositions);
        if (!manifest.Validation.ItemCountsValid || !manifest.Validation.ChecksumsValid ||
            !manifest.Validation.SampleQueriesValid)
        {
            throw new InvalidDataException("The recovery set did not pass backup validation.");
        }
        if (manifest.Files.Select(file => file.Path).Distinct(StringComparer.Ordinal).Count() !=
                manifest.Files.Length ||
            !manifest.Files.Any(file => file.Path == "checksums.json"))
        {
            throw new InvalidDataException("The recovery-set file list is duplicated or incomplete.");
        }
        foreach (var file in manifest.Files)
        {
            RecoverySetStorage.ValidateRelativePath(file.Path);
            if (file.Path is "manifest.json" or "status/COMPLETED" ||
                file.Bytes < 0 || file.ItemCount < 0 ||
                file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException("Invalid recovery-set file metadata.");
            }
        }
        if (manifest.Containers.Length == 0 ||
            manifest.Containers.Select(container => (container.Database, container.Container))
                .Distinct().Count() != manifest.Containers.Length)
        {
            throw new InvalidDataException("The recovery-set container list is empty or duplicated.");
        }
        foreach (var container in manifest.Containers)
        {
            ArgumentNullException.ThrowIfNull(container.ContainerProperties);
            LabConfiguration.ValidateIdentifier(container.Database, "Backup database");
            LabConfiguration.ValidateIdentifier(container.Container, "Backup container");
            if (container.Api != manifest.SourceApi ||
                !manifest.ItemCounts.TryGetValue(
                    $"{container.Database}/{container.Container}", out var count) ||
                count != container.ItemCount)
            {
                throw new InvalidDataException("The recovery set contains inconsistent API or item-count metadata.");
            }
            if (container.Api == "NoSql")
            {
                var validChangeFeedMode = container.ChangeFeedMode is
                    "NotRequested" or "LatestVersion" or "AllVersionsAndDeletes";
                var modeMatchesSeal = container.ChangeFeedMode == "NotRequested"
                    ? !container.ChangeFeedSealed
                    : container.ChangeFeedSealed;
                if (!validChangeFeedMode || !modeMatchesSeal)
                {
                    throw new InvalidDataException(
                        "The recovery set contains invalid NoSQL Change Feed mode or sealing metadata.");
                }
                if (container.ChangeFeedSealed &&
                    !manifest.ChangeFeedPositions.Any(position =>
                        position.Database == container.Database &&
                        position.Container == container.Container))
                {
                    throw new InvalidDataException(
                        "A sealed NoSQL recovery container is missing Change Feed positions.");
                }
            }
            else if (container.ChangeFeedMode is not
                         ("NotRequested" or "NotSupportedForGremlin") ||
                container.ChangeFeedSealed)
            {
                throw new InvalidDataException(
                    "The recovery set contains invalid Gremlin Change Feed metadata.");
            }
        }
        var hasGremlinChangeFeed = manifest.SourceApi == "Gremlin" &&
            manifest.ChangeFeedPositions.Length != 0;
        if (hasGremlinChangeFeed)
        {
            throw new InvalidDataException(
                "Gremlin recovery sets must not contain Change Feed positions.");
        }
        if (manifest.ChangeFeedPositions.Select(position =>
                (position.Database, position.Container, position.FeedRange))
            .Distinct().Count() != manifest.ChangeFeedPositions.Length)
        {
            throw new InvalidDataException(
                "The recovery set contains duplicate Change Feed positions.");
        }
        foreach (var position in manifest.ChangeFeedPositions)
        {
            var owner = manifest.Containers.SingleOrDefault(container =>
                container.Database == position.Database &&
                container.Container == position.Container);
            if (owner is null || !owner.ChangeFeedSealed ||
                string.IsNullOrWhiteSpace(position.FeedRange) ||
                string.IsNullOrWhiteSpace(position.StartContinuationToken) ||
                string.IsNullOrWhiteSpace(position.EndContinuationToken) ||
                position.ChangeCount < 0 || !double.IsFinite(position.RequestCharge) ||
                position.RequestCharge < 0)
            {
                throw new InvalidDataException(
                    "The recovery set contains an invalid Change Feed position.");
            }
        }
        if (manifest.Files.Any(file => file.Path != "checksums.json" &&
            !file.Path.StartsWith("metadata/", StringComparison.Ordinal) &&
            !manifest.Containers.Any(container =>
                file.Path.StartsWith($"data/{container.Database}/{container.Container}/", StringComparison.Ordinal) ||
                file.Path.StartsWith($"changefeed/{container.Database}/{container.Container}/", StringComparison.Ordinal))))
        {
            throw new InvalidDataException("The recovery set contains an unrecognized payload path.");
        }
    }

    private async Task<string> DownloadAsync(
        string relativePath,
        string workRoot,
        CancellationToken cancellationToken)
    {
        RecoverySetStorage.ValidateRelativePath(relativePath);
        if (relativePath.Contains(':'))
        {
            throw new InvalidDataException("A recovery-set path contains an unsafe drive/stream separator.");
        }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workRoot)) +
            Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(
            root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException("A recovery-set path escapes the staging directory.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        logger.Information("Downloading recovery file. File={File}", relativePath);
        await using var input = await source.OpenReadAsync(relativePath, cancellationToken);
        await using var output = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output, cancellationToken);
        return path;
    }

    private static async Task<T> ReadJsonAsync<T>(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Recovery-set metadata is empty: '{Path.GetFileName(path)}'.");
    }
}
