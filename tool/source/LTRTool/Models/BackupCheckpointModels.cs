using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CosmosLab.LTRTool;

public sealed record BackupOperationDescriptor(
    int SchemaVersion,
    string BackupId,
    string Month,
    string Api,
    string AccountName,
    string AccountResourceId,
    Uri DataEndpoint,
    string DatabaseName,
    string[] Resources,
    Uri StorageBlobEndpoint,
    string StorageContainer,
    string CloudName,
    string SourceCheckpointProfile)
{
    [JsonIgnore]
    public string Fingerprint
    {
        get
        {
            var normalized = this with
            {
                Resources = [.. Resources.OrderBy(
                    resource => resource, StringComparer.Ordinal)]
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, LtrJson.Options);
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
    }
}

public sealed record RecoverySetOperationCheckpoint(
    int SchemaVersion,
    string BackupId,
    string Fingerprint,
    string AccountName,
    string Api,
    string StartedUtc);

public sealed record BackupCheckpointFile(
    string RelativePath,
    long ByteCount,
    long ItemCount,
    string Sha256,
    double RequestCharge);

public sealed record NoSqlPageCheckpoint(
    int SchemaVersion,
    string FeedRangeJson,
    int PageSize,
    long MaxUncompressedBytes,
    string? ContinuationToken,
    int NextPage,
    long ItemCount,
    double RequestCharge,
    bool Complete);

public sealed record NoSqlChangeFeedCheckpoint(
    int SchemaVersion,
    int PageSize,
    long MaxUncompressedBytes,
    string? ChangeFeedMode,
    string StartContinuationToken,
    string? EndContinuationToken,
    int NextPage,
    long ItemCount,
    double RequestCharge,
    bool Complete);

public sealed record NoSqlChangeFeedStartCheckpoint(
    int SchemaVersion,
    int PageSize,
    long MaxUncompressedBytes,
    string? ChangeFeedMode,
    string FeedRangeJson,
    string ContinuationToken,
    int NextPage,
    long ItemCount,
    double RequestCharge,
    bool Complete);

public sealed record NoSqlChangeFeedBindingCheckpoint(
    int SchemaVersion,
    string ChangeFeedMode,
    string FeedRangeJson,
    string StartContinuationToken);

public sealed record GremlinExportCheckpoint(
    int SchemaVersion,
    int PageSize,
    long MaxUncompressedBytes,
    int NextPart,
    int NextSkip,
    long ItemCount,
    double RequestCharge,
    Dictionary<string, long> LabelCounts,
    bool Complete);
