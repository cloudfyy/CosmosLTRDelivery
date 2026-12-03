using System.Text.Json.Nodes;
using CosmosLab.Common;

namespace CosmosLab.LTRTool;

public sealed record RestoreFinding(
    string Severity,
    string Code,
    string Message,
    string? Resource = null,
    string? File = null,
    long? Line = null);

public sealed record RestoreResourcePlan(
    string SourceDatabase,
    string SourceContainer,
    string TargetContainer,
    string[] PartitionKeyPaths,
    long BaseRecords,
    long DeltaRecords,
    long ExpectedDocuments,
    long Vertices,
    long Edges,
    bool? TargetHasData);

public sealed record RestorePlan(
    int SchemaVersion,
    string Operation,
    string Status,
    string RestoreId,
    string CreatedUtc,
    string BackupId,
    string ManifestSha256,
    string SourceAccount,
    string SourceMonth,
    string Api,
    string TargetAccountResourceId,
    string TargetDatabase,
    string WriteMode,
    bool SourceValidated,
    bool TargetValidated,
    bool DataWritten,
    string WorkingDirectory,
    string PlanPath,
    RestoreResourcePlan[] Resources,
    RestoreFinding[] Findings);

public sealed record ValidatedRecoverySet(
    RecoveryManifest Manifest,
    string ManifestSha256,
    IReadOnlyDictionary<string, string> Files);

public sealed record RestoreDataInspection(
    string[] PartitionKeyPaths,
    long BaseRecords,
    long DeltaRecords,
    long ExpectedDocuments,
    long Vertices,
    long Edges,
    bool HasExpiringTtl);

public sealed record RestoreTargetSnapshot(
    bool Exists,
    JsonObject? Metadata,
    bool HasData);

internal sealed record RestoreApplyResult(
    string Operation,
    string Status,
    string RestoreId,
    string PlanPath,
    string ReportPath,
    bool WritesStarted,
    long RecordsCreated,
    int VerifiedResources);

internal sealed record RestoreTargetCounts(long Documents, long Vertices, long Edges);

internal interface IRestoreTargetWriter
{
    Task CreateAsync(
        RestoreResourcePlan resource,
        string kind,
        System.Text.Json.JsonElement record,
        CancellationToken cancellationToken);

    Task<RestoreTargetCounts> CountAsync(
        LtrApi api,
        string targetContainer,
        CancellationToken cancellationToken);
}

public interface IRestoreTargetReader
{
    Task<RestoreTargetSnapshot> ReadAsync(
        RestoreConfiguration configuration,
        LtrApi api,
        string targetContainer,
        CancellationToken cancellationToken);
}
