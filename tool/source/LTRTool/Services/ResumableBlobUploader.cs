using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed record BlobUploadPlan(
    long BlockSize,
    int BlockCount,
    string[] BlockIds);

public sealed class ResumableBlobUploader(
    int blockSizeMiB,
    ILogger logger,
    Action? validateOperation = null)
{
    public const int MaximumBlockCount = 50_000;
    private const long MiB = 1024L * 1024;
    private static readonly TimeSpan CopyTimeout = TimeSpan.FromMinutes(10);
    private readonly ILogger logger = logger.ForContext<ResumableBlobUploader>();

    public static BlobUploadPlan CreatePlan(string sha256, long byteCount, int blockSizeMiB)
    {
        if (byteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }
        if (blockSizeMiB is < 1 or > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(blockSizeMiB));
        }
        var requestedBlockSize = checked(blockSizeMiB * MiB);
        var minimumBlockSize = byteCount == 0
            ? 1
            : checked((byteCount + MaximumBlockCount - 1) / MaximumBlockCount);
        var blockSize = Math.Max(requestedBlockSize, minimumBlockSize);
        if (blockSize > 256 * MiB)
        {
            throw new InvalidDataException(
                $"The file requires blocks larger than the configured 256 MiB safety limit: {byteCount} bytes.");
        }
        var blockCount = byteCount == 0
            ? 0
            : checked((int)((byteCount + blockSize - 1) / blockSize));
        var blockIds = new string[blockCount];
        for (var index = 0; index < blockCount; index++)
        {
            var material = Encoding.UTF8.GetBytes(
                $"{sha256}:{index:D8}:{blockSize}");
            blockIds[index] = Convert.ToBase64String(SHA256.HashData(material));
        }
        return new BlobUploadPlan(blockSize, blockCount, blockIds);
    }

    public async Task UploadAsync(
        BlobContainerClient container,
        string blobName,
        LocalRecoveryFile file,
        CancellationToken cancellationToken)
    {
        RecoverySetStorage.ValidateRelativePath(blobName);
        var info = new FileInfo(file.LocalPath);
        if (!info.Exists || info.Length != file.ByteCount)
        {
            throw new InvalidDataException(
                $"Local upload source changed for '{file.RelativePath}'.");
        }
        var localHash = await FileIntegrity.ComputeSha256Async(
            file.LocalPath, cancellationToken);
        if (!string.Equals(localHash, file.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Local upload source hash changed for '{file.RelativePath}'.");
        }

        var blob = container.GetBlockBlobClient(blobName);
        if (await MatchesCommittedBlobAsync(blob, file, cancellationToken))
        {
            logger.Information(
                "Blob upload resumed as complete. File={File} Blob={Blob} Bytes={Bytes}",
                file.RelativePath, blobName, file.ByteCount);
            return;
        }

        var plan = CreatePlan(file.Sha256, file.ByteCount, blockSizeMiB);
        var stagedBlocks = await ReadStagedBlockIdsAsync(blob, cancellationToken);
        if (file.ByteCount > 0)
        {
            await using var source = new FileStream(
                file.LocalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            for (var index = 0; index < plan.BlockIds.Length; index++)
            {
                validateOperation?.Invoke();
                var blockId = plan.BlockIds[index];
                if (stagedBlocks.Contains(blockId))
                {
                    logger.Information(
                        "Blob block resumed from server checkpoint. File={File} Block={Block}/{Blocks} Bytes={Bytes}",
                        file.RelativePath, index + 1, plan.BlockIds.Length, file.ByteCount);
                    continue;
                }
                var offset = checked(index * plan.BlockSize);
                var length = (int)Math.Min(plan.BlockSize, file.ByteCount - offset);
                source.Position = offset;
                var buffer = new byte[length];
                await source.ReadExactlyAsync(buffer, cancellationToken);
                await using var block = new MemoryStream(buffer, writable: false);
                await blob.StageBlockAsync(
                    blockId,
                    block,
                    MD5.HashData(buffer),
                    conditions: null,
                    progressHandler: null,
                    cancellationToken);
                logger.Information(
                    "Blob block checkpointed. File={File} Block={Block}/{Blocks} BlockBytes={BlockBytes}",
                    file.RelativePath, index + 1, plan.BlockIds.Length, length);
            }
        }

        validateOperation?.Invoke();
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ltrsha256"] = file.Sha256,
            ["ltrbytecount"] = file.ByteCount.ToString(CultureInfo.InvariantCulture),
            ["ltritemcount"] = file.ItemCount.ToString(CultureInfo.InvariantCulture),
            ["ltrschemaversion"] = RecoverySetSchema.CurrentVersion
                .ToString(CultureInfo.InvariantCulture)
        };
        await blob.CommitBlockListAsync(
            plan.BlockIds,
            new BlobHttpHeaders { ContentType = ContentType(file.RelativePath) },
            metadata,
            conditions: null,
            accessTier: null,
            cancellationToken);
        validateOperation?.Invoke();
        if (!await MatchesCommittedBlobAsync(blob, file, cancellationToken))
        {
            throw new InvalidDataException(
                $"Blob upload commit did not match local metadata for '{file.RelativePath}'.");
        }
        logger.Information(
            "Blob upload committed. File={File} Blob={Blob} Blocks={Blocks} Bytes={Bytes} Sha256={Sha256}",
            file.RelativePath, blobName, plan.BlockIds.Length, file.ByteCount, file.Sha256);
    }

    internal async Task PromoteAsync(
        BlobContainerClient container,
        string stagedName,
        string finalName,
        LocalRecoveryFile file,
        CancellationToken cancellationToken)
    {
        RecoverySetStorage.ValidateRelativePath(stagedName);
        RecoverySetStorage.ValidateRelativePath(finalName);
        var source = container.GetBlobClient(stagedName);
        var destination = container.GetBlobClient(finalName);
        validateOperation?.Invoke();
        var current = await ReadPropertiesIfFoundAsync(destination, cancellationToken);
        if (current is not null && current.CopyStatus == CopyStatus.Pending)
        {
            if (current.CopySource != source.Uri || string.IsNullOrEmpty(current.CopyId))
            {
                throw new InvalidDataException(
                    $"A pending copy of '{file.RelativePath}' is not tied to this staging blob.");
            }
            current = await WaitForCopyAsync(destination, current.CopyId, file.RelativePath, cancellationToken);
        }
        validateOperation?.Invoke();
        if (current is not null && MatchesCommittedBlob(current, file))
        {
            logger.Information(
                "Blob publication resumed as complete. File={File} Blob={Blob} Bytes={Bytes}",
                file.RelativePath, finalName, file.ByteCount);
            return;
        }

        var staged = (await source.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
        if (!MatchesCommittedBlob(staged, file))
        {
            throw new InvalidDataException(
                $"Staged blob no longer matches the verified upload for '{file.RelativePath}'.");
        }
        validateOperation?.Invoke();
        var operation = await destination.StartCopyFromUriAsync(
            source.Uri,
            new BlobCopyFromUriOptions
            {
                SourceConditions = new BlobRequestConditions { IfMatch = staged.ETag },
                DestinationConditions = current is null
                    ? new BlobRequestConditions { IfNoneMatch = ETag.All }
                    : new BlobRequestConditions { IfMatch = current.ETag }
            },
            cancellationToken);
        var copied = await WaitForCopyAsync(destination, operation.Id, file.RelativePath, cancellationToken);
        validateOperation?.Invoke();
        if (copied.CopyStatus != CopyStatus.Success || !MatchesCommittedBlob(copied, file))
        {
            throw new InvalidDataException(
                $"Server-side copy of '{file.RelativePath}' did not verify (status: {copied.CopyStatus}).");
        }
        logger.Information(
            "Blob published by server-side copy. File={File} Blob={Blob} Bytes={Bytes}",
            file.RelativePath, finalName, file.ByteCount);
    }

    private async Task<BlobProperties> WaitForCopyAsync(
        BlobClient destination,
        string copyId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(CopyTimeout);
        try
        {
            while (true)
            {
                validateOperation?.Invoke();
                var current = (await destination.GetPropertiesAsync(cancellationToken: deadline.Token)).Value;
                if (current.CopyId != copyId)
                {
                    throw new InvalidDataException(
                        $"The server-side copy of '{relativePath}' changed during publication.");
                }
                if (current.CopyStatus != CopyStatus.Pending)
                {
                    return current;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Server-side copy of '{relativePath}' did not finish within {CopyTimeout.TotalMinutes} minutes.");
        }
    }

    private static async Task<HashSet<string>> ReadStagedBlockIdsAsync(
        BlockBlobClient blob,
        CancellationToken cancellationToken)
    {
        try
        {
            var list = await blob.GetBlockListAsync(
                BlockListTypes.All,
                snapshot: null,
                conditions: null,
                cancellationToken);
            return list.Value.CommittedBlocks
                .Concat(list.Value.UncommittedBlocks)
                .Select(block => block.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private static async Task<bool> MatchesCommittedBlobAsync(
        BlockBlobClient blob,
        LocalRecoveryFile file,
        CancellationToken cancellationToken)
    {
        var properties = await ReadPropertiesIfFoundAsync(blob, cancellationToken);
        return properties is not null && MatchesCommittedBlob(properties, file);
    }

    internal static bool IsCommitted(BlobProperties properties) =>
        properties.CopyStatus == default || properties.CopyStatus == CopyStatus.Success;

    internal static bool MatchesCommittedBlob(BlobProperties properties, LocalRecoveryFile file) =>
        IsCommitted(properties) && properties.ContentLength == file.ByteCount &&
        properties.Metadata.TryGetValue("ltrsha256", out var sha256) &&
        string.Equals(sha256, file.Sha256, StringComparison.Ordinal) &&
        properties.Metadata.TryGetValue("ltrbytecount", out var byteCount) &&
        byteCount == file.ByteCount.ToString(CultureInfo.InvariantCulture);

    private static async Task<BlobProperties?> ReadPropertiesIfFoundAsync(
        BlobBaseClient blob,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
            return null;
        }
    }

    private static string ContentType(string relativePath) =>
        relativePath.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)
            ? "application/gzip"
            : relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? "application/json"
                : "application/octet-stream";
}
