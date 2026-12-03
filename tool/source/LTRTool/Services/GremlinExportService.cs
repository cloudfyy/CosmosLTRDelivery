using System.Globalization;
using System.Text.Json.Nodes;
using Azure.Core;
using CosmosLab.Common;
using Gremlin.Net.Driver;
using Microsoft.Azure.Cosmos;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class GremlinExportService
{
    private readonly CosmosMetadataService metadata;
    private readonly GremlinPagedExporter pagedExporter;
    private readonly GremlinQueryExecutor queryExecutor;
    private readonly ILogger logger;

    public GremlinExportService(
        CosmosMetadataService metadata,
        RequestChargeThrottle throttle,
        CosmosLab.Common.LtrResumeSettings resume,
        ILogger logger)
    {
        this.metadata = metadata;
        this.logger = logger.ForContext<GremlinExportService>();
        queryExecutor = new GremlinQueryExecutor(throttle, this.logger);
        pagedExporter = new GremlinPagedExporter(
            queryExecutor, this.logger, resume);
    }

    public async Task<AccountExportResult> ExportAsync(
        LtrTarget target,
        LtrOptions options,
        CloudEnvironment cloud,
        TokenCredential credential,
        string workRoot,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        var startedUtc = checkpoints.StartedUtc;
        var key = await cloud.ReadGremlinKeyAsync(
            credential, target.AccountResourceId, readOnly: true, cancellationToken);
        var account = await metadata.ReadAccountAsync(
            null, target, cancellationToken);
        var database = await metadata.ReadDatabaseAsync(
            null, target, cancellationToken);
        var files = new List<LocalRecoveryFile>();
        var containers = new List<ContainerRecoveryMetadata>();
        var samples = new List<SampleQueryValidation>();
        var itemCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        const string warning =
            "Gremlin API containers do not expose NoSQL Feed Range/Change Feed sealing; " +
            "schema-v2 uses paged vertices and edges with explicit endpoint partition keys.";
        var warnings = new[] { warning };

        files.Add(await CheckpointedJsonFile.WriteAsync(
            workRoot, "metadata/account.json", account.Metadata, 0,
            checkpoints, cancellationToken));
        var databaseMetadata = new JsonObject
        {
            [target.DatabaseName] = database.Metadata
        };
        files.Add(await CheckpointedJsonFile.WriteAsync(
            workRoot, "metadata/databases.json", databaseMetadata, database.RequestCharge,
            checkpoints, cancellationToken));

        foreach (var graphName in target.Resources)
        {
            var containerSnapshot = await metadata.ReadContainerAsync(
                null, target, graphName, cancellationToken);
            containerSnapshot.Metadata["feedRangeExportSupported"] = false;
            containerSnapshot.Metadata["changeFeedSealingSupported"] = false;
            files.Add(await CheckpointedJsonFile.WriteAsync(
                workRoot,
                $"metadata/containers/{graphName}.json",
                containerSnapshot.Metadata,
                containerSnapshot.RequestCharge,
                checkpoints,
                cancellationToken));

            var graphResult = await ExportGraphAsync(
                target, key, graphName, options, workRoot,
                containerSnapshot.Metadata, checkpoints, cancellationToken);
            files.AddRange(graphResult.Files);
            itemCounts[$"{target.DatabaseName}/{graphName}"] = graphResult.ItemCount;
            containers.Add(new ContainerRecoveryMetadata(
                target.DatabaseName,
                graphName,
                "Gremlin",
                containerSnapshot.Metadata,
                "NotSupportedForGremlin",
                false,
                graphResult.ItemCount,
                graphResult.RequestCharge,
                graphResult.Statistics));
            samples.Add(graphResult.Sample);
        }

        return new AccountExportResult(
            target,
            credential,
            account.Metadata,
            database.Metadata,
            containers.ToArray(),
            files,
            [],
            samples.ToArray(),
            itemCounts,
            account.ConsistencyLevel,
            account.ReadableRegions,
            warnings,
            startedUtc);
    }

    private async Task<GremlinGraphExportResult> ExportGraphAsync(
        LtrTarget target,
        string key,
        string graphName,
        LtrOptions options,
        string workRoot,
        JsonObject containerMetadata,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        using var client = GremlinQueryExecutor.CreateClient(
            target.DataEndpoint.Host,
            target.DatabaseName, graphName, key);

        var partitionKeyProperty = GremlinRecoveryFormat.PartitionKeyProperty(
            containerMetadata);
        var vertices = await pagedExporter.ExportVerticesAsync(
            client, partitionKeyProperty, target.DatabaseName, graphName,
            workRoot, checkpoints, cancellationToken);
        var edges = await pagedExporter.ExportEdgesAsync(
            client, partitionKeyProperty, target.DatabaseName, graphName,
            workRoot, checkpoints, cancellationToken);
        var sampleRows = await SubmitWithRetryAsync<Dictionary<string, object>>(
            client, $"g.V().limit({Math.Max(1, options.SampleQueryCount)})", cancellationToken);
        var vertexCount = vertices.ItemCount;
        var edgeCount = edges.ItemCount;
        var itemCount = vertexCount + edgeCount;
        var samplePassed = itemCount == 0 ? sampleRows.Count == 0 : sampleRows.Count > 0;
        logger.Information(
            "Completed Gremlin full export for {Database}/{Graph}: {Vertices} vertices and {Edges} edges",
            target.DatabaseName, graphName, vertices.ItemCount, edges.ItemCount);
        return new GremlinGraphExportResult(
            [.. vertices.Files, .. edges.Files],
            itemCount,
            new SampleQueryValidation(
                target.DatabaseName,
                graphName,
                "g.V().limit(sampleCount)",
                sampleRows.Count,
                ReadRequestCharge(sampleRows),
                samplePassed),
            vertices.RequestCharge +
                edges.RequestCharge +
                ReadRequestCharge(sampleRows),
            new GremlinRecoveryStatistics(
                vertexCount,
                edgeCount,
                vertices.LabelCounts.ToDictionary(
                    entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
                edges.LabelCounts.ToDictionary(
                    entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)));
    }

    private Task<ResultSet<T>> SubmitWithRetryAsync<T>(
        GremlinClient client,
        string query,
        CancellationToken cancellationToken) =>
        queryExecutor.SubmitAsync<T>(client, query, cancellationToken);

    private static double ReadRequestCharge<T>(ResultSet<T> result) =>
        GremlinQueryExecutor.ReadRequestCharge(result);

}

public sealed record GremlinGraphExportResult(
    LocalRecoveryFile[] Files,
    long ItemCount,
    SampleQueryValidation Sample,
    double RequestCharge,
    GremlinRecoveryStatistics Statistics);
