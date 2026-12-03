using System.Text.Json;
using System.Text.Json.Nodes;
using CosmosLab.Common;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class RestorePlanBuilder(
    RecoverySetReader sourceReader,
    IRestoreTargetReader targetReader,
    ILogger logger)
{
    public async Task<RestorePlan> BuildAsync(
        RestoreConfiguration configuration,
        string workRoot,
        string restoreId,
        CancellationToken cancellationToken = default)
    {
        configuration.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var findings = new List<RestoreFinding>();
        var resources = new List<RestoreResourcePlan>();
        var selected = new List<ContainerRecoveryMetadata>();
        var recoverySet = await sourceReader.ReadAsync(
            configuration, Path.Combine(workRoot, "source"), cancellationToken);
        var manifest = recoverySet.Manifest;
        var api = Enum.Parse<LtrApi>(manifest.SourceApi);
        if (string.Equals(configuration.Source.Account, configuration.Target.AccountName,
                StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new RestoreFinding("Error", "SourceTargetAccountMatch",
                "This planning stage requires a separate target account to prevent accidental in-place recovery."));
        }

        using (var inspector = new RestoreDataInspector(
            Path.Combine(workRoot, "analysis", "identities.db"),
            logger.ForContext("stage", "sourceValidation")))
        {
            foreach (var mapping in configuration.Target.Containers.OrderBy(
                mapping => mapping.Key, StringComparer.Ordinal))
            {
                var matches = manifest.Containers.Where(container =>
                    container.Container == mapping.Key).ToArray();
                if (matches.Length != 1)
                {
                    findings.Add(new RestoreFinding("Error", "SourceSelectionInvalid",
                        "A selected source container/graph is missing or ambiguous across databases.", mapping.Key));
                    continue;
                }
                var container = matches[0];
                try
                {
                    var data = await inspector.InspectAsync(recoverySet, container, cancellationToken);
                    selected.Add(container);
                    resources.Add(new RestoreResourcePlan(
                        container.Database, container.Container, mapping.Value, data.PartitionKeyPaths,
                        data.BaseRecords, data.DeltaRecords, data.ExpectedDocuments,
                        data.Vertices, data.Edges, null));
                    if (data.HasExpiringTtl)
                    {
                        findings.Add(new RestoreFinding("Error", "TtlPolicyRequired",
                            "Expiring TTL requires an explicit preservation/reset policy before restore execution.",
                            mapping.Key));
                    }
                }
                catch (InvalidDataException error)
                {
                    findings.Add(new RestoreFinding("Error", "SourceNotRecoverable",
                        error.Message, mapping.Key));
                    logger.Error(error, "Recovery data is not safely restorable. Container={Container}", mapping.Key);
                }
            }
        }
        var sourceValidated = !findings.Any(finding =>
            finding.Code is "SourceNotRecoverable" or "SourceSelectionInvalid");
        var targetFindingsStart = findings.Count;
        var canReadTarget = sourceValidated &&
            findings.All(finding => finding.Code != "SourceTargetAccountMatch");
        if (canReadTarget)
        {
            for (var index = 0; index < resources.Count; index++)
            {
                var resource = resources[index];
                var target = await targetReader.ReadAsync(
                    configuration, api, resource.TargetContainer, cancellationToken);
                resources[index] = resource with { TargetHasData = target.Exists ? target.HasData : null };
                ValidateTarget(selected[index], resource, target, configuration.WriteMode, findings);
            }
        }
        var targetValidated = canReadTarget &&
            findings.Skip(targetFindingsStart).All(finding => finding.Severity != "Error");

        if (api == LtrApi.NoSql)
        {
            var allVersionsDeletesSealed = manifest.Containers.All(container =>
                container.ChangeFeedSealed &&
                container.ChangeFeedMode == "AllVersionsAndDeletes");
            var coverage = manifest.ChangeFeedPositions.Length == 0
                ? "NoSQL full export was not sealed with Change Feed."
                : "Change Feed positions are independent per-range cursors.";
            if (manifest.Containers.Any(container => container.ChangeFeedMode == "LatestVersion"))
            {
                coverage += " LatestVersion does not capture deletes.";
            }
            findings.Add(allVersionsDeletesSealed
                ? new RestoreFinding("Warning", "NonAtomicSnapshot",
                    "All Versions and Deletes captures create, replace, and delete events. " +
                    "Each Feed Range is sealed independently; the recovery set is not a shared point-in-time snapshot.")
                : new RestoreFinding("Warning", "NotPointInTimeRestore",
                    $"{coverage} Replay represents the exported dataset, not an exact point-in-time snapshot."));
        }
        else
        {
            findings.Add(new RestoreFinding("Warning", "NotPointInTimeRestore",
                "Schema-v2 paged vertex/edge export is not a transactional graph snapshot."));
        }
        if (configuration.WriteMode == RestoreWriteMode.Upsert)
        {
            findings.Add(new RestoreFinding("Warning", "OverwriteExplicitlyRequested",
                "Upsert is recorded as future whole-record replacement intent; extra target data is not deleted. Per-record conflicts and concurrent target writes are not simulated."));
        }
        findings.Add(new RestoreFinding("Warning", "PlanOnly",
            "This command performs read-only preflight. Apply, schema creation, overwrite execution, and resume execution are not implemented."));
        var blocked = findings.Any(finding => finding.Severity == "Error");
        foreach (var finding in findings)
        {
            if (finding.Severity == "Error")
            {
                logger.Error("Restore plan blocked. Code={Code} Resource={Resource} Reason={Reason}",
                    finding.Code, finding.Resource, finding.Message);
            }
            else
            {
                logger.Warning("Restore plan warning. Code={Code} Resource={Resource} Reason={Reason}",
                    finding.Code, finding.Resource, finding.Message);
            }
        }
        return new RestorePlan(
            1, "restorePlan", blocked ? "Blocked" : "Ready", restoreId,
            DateTimeOffset.UtcNow.ToString("O"), manifest.BackupId, recoverySet.ManifestSha256,
            manifest.SourceAccount, configuration.Source.Month, manifest.SourceApi,
            configuration.Target.AccountResourceId, configuration.Target.Database,
            configuration.WriteMode.ToString(), sourceValidated, targetValidated,
            false, workRoot, Path.Combine(workRoot, "plan.json"), [.. resources], [.. findings]);
    }

    private static void ValidateTarget(
        ContainerRecoveryMetadata source,
        RestoreResourcePlan resource,
        RestoreTargetSnapshot target,
        RestoreWriteMode writeMode,
        List<RestoreFinding> findings)
    {
        void Error(string code, string message) =>
            findings.Add(new RestoreFinding("Error", code, message, resource.SourceContainer));

        if (!target.Exists || target.Metadata is null)
        {
            Error("TargetMissing", "The target database/container/graph must already exist.");
            return;
        }
        try
        {
            var targetPaths = RestoreDataInspector.ReadPartitionKeyPaths(target.Metadata);
            if (!resource.PartitionKeyPaths.SequenceEqual(targetPaths, StringComparer.Ordinal) ||
                !JsonNode.DeepEquals(source.ContainerProperties["partitionKey"]?["kind"],
                    target.Metadata["partitionKey"]?["kind"]) ||
                RestoreDataInspector.PartitionVersion(source.ContainerProperties) !=
                    RestoreDataInspector.PartitionVersion(target.Metadata))
            {
                Error("PartitionKeyMismatch", "Target partition-key paths, kind, or version differ from the backup.");
            }
            if (Canonical(source.ContainerProperties["uniqueKeyPolicy"], sortArrays: true) !=
                Canonical(target.Metadata["uniqueKeyPolicy"], sortArrays: true))
            {
                Error("UniqueKeyPolicyMismatch", "Target unique-key policy differs from the backup.");
            }
            if (!JsonNode.DeepEquals(source.ContainerProperties["defaultTtl"], target.Metadata["defaultTtl"]))
            {
                Error("TtlMismatch", "Target default TTL differs from the backup.");
            }
            if (Canonical(source.ContainerProperties["indexingPolicy"]) != Canonical(target.Metadata["indexingPolicy"]))
            {
                findings.Add(new RestoreFinding("Warning", "IndexingPolicyDiffers",
                    "Target indexing policy differs; this planner never changes it.", resource.SourceContainer));
            }
        }
        catch (InvalidDataException error)
        {
            Error("TargetMetadataInvalid", error.Message);
        }
        if (writeMode == RestoreWriteMode.CreateOnly && target.HasData)
        {
            Error("TargetNotEmpty",
                "CreateOnly planning requires an empty target. Select Upsert explicitly to plan a merge.");
        }
    }

    private static string Canonical(JsonNode? value, bool sortArrays = false) => value switch
    {
        JsonObject obj => "{" + string.Join(",", obj.OrderBy(
            property => property.Key, StringComparer.Ordinal).Select(property =>
                JsonSerializer.Serialize(property.Key) + ":" + Canonical(property.Value, sortArrays))) + "}",
        JsonArray array => "[" + string.Join(",", sortArrays
            ? array.Select(item => Canonical(item, true)).Order(StringComparer.Ordinal)
            : array.Select(item => Canonical(item))) + "]",
        null => "null",
        _ => value.ToJsonString(LtrJson.Options)
    };
}
