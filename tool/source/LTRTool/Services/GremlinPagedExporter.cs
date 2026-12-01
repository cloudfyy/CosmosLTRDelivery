using System.Text.Json;
using System.Text.Json.Nodes;
using Gremlin.Net.Driver;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed record GremlinQueryPage(JsonElement[] Rows, double RequestCharge);

public sealed record GremlinPageExport(
    LocalRecoveryFile[] Files,
    long ItemCount,
    double RequestCharge,
    IReadOnlyDictionary<string, long> LabelCounts);

public sealed class GremlinPagedExporter(
    GremlinQueryExecutor queries,
    ILogger logger)
{
    public const int DefaultPageSize = 500;

    public Task<GremlinPageExport> ExportVerticesAsync(
        GremlinClient client,
        string partitionKeyProperty,
        string database,
        string graph,
        string workRoot,
        BackupCheckpointStore? checkpoints = null,
        CancellationToken cancellationToken = default) =>
        ExportAsync(
            client,
            GremlinRecoveryFormat.BuildVertexQuery,
            row => GremlinRecoveryFormat.NormalizeVertex(row, partitionKeyProperty),
            database, graph, "vertices", workRoot, checkpoints, cancellationToken);

    public Task<GremlinPageExport> ExportEdgesAsync(
        GremlinClient client,
        string partitionKeyProperty,
        string database,
        string graph,
        string workRoot,
        BackupCheckpointStore? checkpoints = null,
        CancellationToken cancellationToken = default) =>
        ExportAsync(
            client,
            (skip, count) => GremlinRecoveryFormat.BuildEdgeQuery(
                partitionKeyProperty, skip, count),
            GremlinRecoveryFormat.NormalizeEdge,
            database, graph, "edges", workRoot, checkpoints, cancellationToken);

    public async Task<GremlinPageExport> ExportAsync(
        string database,
        string graph,
        string kind,
        string workRoot,
        Func<int, int, Task<GremlinQueryPage>> readPageAsync,
        Func<JsonElement, string> normalize,
        int pageSize = DefaultPageSize,
        BackupCheckpointStore? checkpoints = null,
        CancellationToken cancellationToken = default)
    {
        if (kind is not ("vertices" or "edges"))
        {
            throw new ArgumentException("Gremlin export kind must be vertices or edges.");
        }
        if (pageSize is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }
        var relativePrefix = $"data/{database}/{graph}/{kind}/";
        var checkpointScope = $"gremlin:{database}:{graph}:{kind}";
        var files = checkpoints is null
            ? []
            : (await checkpoints.GetFilesAsync(relativePrefix, cancellationToken)).ToList();
        GremlinExportCheckpoint? state = checkpoints is null
            ? null
            : await checkpoints.GetCheckpointAsync<GremlinExportCheckpoint>(
                checkpointScope, cancellationToken: cancellationToken);
        if (state is not null &&
            (state.SchemaVersion != 1 ||
             state.PageSize != pageSize ||
             state.NextSkip != state.ItemCount ||
             files.Count != checked((state.ItemCount + pageSize - 1) / pageSize)))
        {
            await checkpoints!.ResetAsync(checkpointScope, relativePrefix, cancellationToken);
            state = null;
            files = [];
        }
        var labelCounts = state?.LabelCounts.ToDictionary(
            entry => entry.Key, entry => entry.Value, StringComparer.Ordinal) ??
            new Dictionary<string, long>(StringComparer.Ordinal);
        long itemCount = state?.ItemCount ?? 0;
        double requestCharge = state?.RequestCharge ?? 0;
        var skip = state?.NextSkip ?? 0;
        var complete = state?.Complete ?? false;
        for (; !complete; skip = checked(skip + pageSize))
        {
            var page = await readPageAsync(skip, pageSize);
            if (page.Rows.Length > pageSize || !double.IsFinite(page.RequestCharge) ||
                page.RequestCharge < 0)
            {
                throw new InvalidDataException("The Gremlin page response is invalid.");
            }
            requestCharge += page.RequestCharge;
            if (page.Rows.Length == 0)
            {
                state = new GremlinExportCheckpoint(
                    1, pageSize, skip, itemCount, requestCharge, labelCounts, true);
                if (checkpoints is not null)
                {
                    await checkpoints.SetCheckpointAsync(
                        checkpointScope, state, cancellationToken: cancellationToken);
                }
                complete = true;
                break;
            }
            var part = files.Count + 1;
            var relativePath = $"{relativePrefix}part-{part:D5}.json.gz";
            var localPath = Path.Combine(
                workRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            var normalizedLines = new List<string>(page.Rows.Length);
            foreach (var row in page.Rows)
            {
                try
                {
                    var normalized = normalize(row);
                    normalizedLines.Add(normalized);
                    using var record = JsonDocument.Parse(normalized);
                    var label = record.RootElement.GetProperty("label").GetString()!;
                    labelCounts[label] = labelCounts.GetValueOrDefault(label) + 1;
                    itemCount++;
                }
                catch (InvalidDataException error)
                {
                    throw new InvalidDataException(
                        $"{error.Message} Kind={kind}, page={part}, " +
                        $"item={itemCount + 1}.", error);
                }
            }
            await GzipJsonLines.WriteAtomicallyAsync(
                localPath, normalizedLines, cancellationToken);
            var recordFile = await FileIntegrity.CreateRecordAsync(
                relativePath, workRoot, page.Rows.LongLength,
                page.RequestCharge, cancellationToken);
            files.Add(recordFile);
            complete = page.Rows.Length < pageSize;
            state = new GremlinExportCheckpoint(
                1,
                pageSize,
                checked(skip + page.Rows.Length),
                itemCount,
                requestCharge,
                labelCounts,
                complete);
            if (checkpoints is not null)
            {
                await checkpoints.RecordFileAndCheckpointAsync(
                    recordFile, checkpointScope, state, cancellationToken: cancellationToken);
            }
            logger.Information(
                "Gremlin export page completed. Database={Database} Graph={Graph} Kind={Kind} " +
                "Part={Part} Skip={Skip} Rows={Rows} Bytes={Bytes} RequestCharge={RequestCharge}",
                database, graph, kind, part, skip, page.Rows.Length,
                recordFile.ByteCount, page.RequestCharge);
            if (complete)
            {
                break;
            }
        }
        logger.Information(
            "Gremlin export stream completed. Database={Database} Graph={Graph} Kind={Kind} " +
            "Parts={Parts} Items={Items} RequestCharge={RequestCharge}",
            database, graph, kind, files.Count, itemCount, requestCharge);
        return new GremlinPageExport([.. files], itemCount, requestCharge, labelCounts);
    }

    private Task<GremlinPageExport> ExportAsync(
        GremlinClient client,
        Func<int, int, string> query,
        Func<JsonElement, string> normalize,
        string database,
        string graph,
        string kind,
        string workRoot,
        BackupCheckpointStore? checkpoints,
        CancellationToken cancellationToken) =>
        ExportAsync(
            database,
            graph,
            kind,
            workRoot,
            async (skip, count) => await queries.SubmitJsonAsync(
                client, query(skip, count), cancellationToken),
            normalize,
            DefaultPageSize,
            checkpoints,
            cancellationToken);
}
