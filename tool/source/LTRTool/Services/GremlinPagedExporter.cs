using System.Text.Json;
using System.Text.Json.Nodes;
using CosmosLab.Common;
using Gremlin.Net.Driver;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed record GremlinQueryPage(JsonElement[] Rows, double RequestCharge);

public sealed record GremlinPageExport(
    LocalRecoveryFile[] Files,
    long ItemCount,
    double RequestCharge,
    IReadOnlyDictionary<string, long> LabelCounts);

public sealed class GremlinPagedExporter
{
    private readonly GremlinQueryExecutor queries;
    private readonly ILogger logger;
    private readonly int configuredPageSize;
    private readonly long configuredMaxPageBytes;

    public GremlinPagedExporter(
        GremlinQueryExecutor queries,
        ILogger logger,
        LtrResumeSettings? resume = null)
    {
        this.queries = queries;
        this.logger = logger;
        var settings = resume ?? new LtrResumeSettings();
        configuredPageSize = settings.GremlinPageSize;
        configuredMaxPageBytes = settings.GremlinMaxPageBytes;
    }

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
        int? pageSize = null,
        BackupCheckpointStore? checkpoints = null,
        CancellationToken cancellationToken = default,
        long? maxUncompressedBytes = null)
    {
        if (kind is not ("vertices" or "edges"))
        {
            throw new ArgumentException("Gremlin export kind must be vertices or edges.");
        }
        var effectivePageSize = pageSize ?? configuredPageSize;
        var effectiveMaxPageBytes =
            maxUncompressedBytes ?? configuredMaxPageBytes;
        if (effectivePageSize is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }
        if (effectiveMaxPageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUncompressedBytes));
        }
        var relativePrefix = $"data/{database}/{graph}/{kind}/";
        var checkpointScope = $"gremlin:{database}:{graph}:{kind}";
        var files = checkpoints is null
            ? []
            : (await checkpoints.GetFilesAsync(relativePrefix, cancellationToken))
                .OrderBy(file => file.RelativePath.Length)
                .ThenBy(file => file.RelativePath, StringComparer.Ordinal).ToList();
        GremlinExportCheckpoint? state = checkpoints is null
            ? null
            : await checkpoints.GetCheckpointAsync<GremlinExportCheckpoint>(
                checkpointScope, cancellationToken: cancellationToken);
        if (checkpoints is not null &&
            (state is null ? files.Count != 0 : !MatchesCheckpoint(
                state, files, relativePrefix, effectivePageSize, effectiveMaxPageBytes)))
        {
            await checkpoints.ResetAsync(checkpointScope, relativePrefix, cancellationToken);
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
        for (; !complete; skip = checked(skip + effectivePageSize))
        {
            var page = await readPageAsync(skip, effectivePageSize);
            if (page.Rows.Length > effectivePageSize || !double.IsFinite(page.RequestCharge) ||
                page.RequestCharge < 0)
            {
                throw new InvalidDataException("The Gremlin page response is invalid.");
            }
            requestCharge += page.RequestCharge;
            if (page.Rows.Length == 0)
            {
                state = new GremlinExportCheckpoint(
                    2,
                    effectivePageSize,
                    effectiveMaxPageBytes,
                    files.Count,
                    skip,
                    itemCount,
                    requestCharge,
                    labelCounts,
                    true);
                if (checkpoints is not null)
                {
                    await checkpoints.SetCheckpointAsync(
                        checkpointScope, state, cancellationToken: cancellationToken);
                }
                complete = true;
                break;
            }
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
                        $"{error.Message} Kind={kind}, skip={skip}, " +
                        $"item={itemCount + 1}.", error);
                }
            }
            var pageFiles = await WriteCheckpointChunksAsync(
                workRoot,
                relativePrefix,
                files.Count,
                normalizedLines,
                page.RequestCharge,
                database,
                graph,
                kind,
                effectiveMaxPageBytes,
                cancellationToken);
            files.AddRange(pageFiles);
            complete = page.Rows.Length < effectivePageSize;
            state = new GremlinExportCheckpoint(
                2,
                effectivePageSize,
                effectiveMaxPageBytes,
                files.Count,
                checked(skip + page.Rows.Length),
                itemCount,
                requestCharge,
                labelCounts,
                complete);
            if (checkpoints is not null)
            {
                await checkpoints.RecordFilesAndCheckpointAsync(
                    pageFiles, checkpointScope, state, cancellationToken: cancellationToken);
            }
            logger.Information(
                "Gremlin export page completed. Database={Database} Graph={Graph} Kind={Kind} " +
                "Skip={Skip} Rows={Rows} CheckpointChunks={CheckpointChunks} " +
                "TotalParts={Parts} RequestCharge={RequestCharge}",
                database, graph, kind, skip, page.Rows.Length,
                pageFiles.Length, files.Count, page.RequestCharge);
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

    private static bool MatchesCheckpoint(
        GremlinExportCheckpoint state,
        IReadOnlyList<LocalRecoveryFile> files,
        string prefix,
        int pageSize,
        long maxPageBytes)
    {
        if (state.SchemaVersion != 2 ||
            state.PageSize != pageSize ||
            state.MaxUncompressedBytes != maxPageBytes ||
            state.NextPart != files.Count ||
            state.NextSkip < 0 ||
            state.NextSkip != state.ItemCount ||
            (!state.Complete && state.NextSkip % pageSize != 0) ||
            !double.IsFinite(state.RequestCharge) || state.RequestCharge < 0 ||
            state.LabelCounts is null || state.LabelCounts.Values.Any(count => count <= 0) ||
            state.LabelCounts.Values.Sum() != state.ItemCount ||
            files.Sum(file => file.ItemCount) != state.ItemCount)
        {
            return false;
        }
        for (var index = 0; index < files.Count; index++)
        {
            if (files[index].RelativePath != PartPath(prefix, index))
            {
                return false;
            }
        }
        return true;
    }

    private static string PartPath(string prefix, int partIndex) =>
        $"{prefix}part-{partIndex + 1:D5}.json.gz";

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
            checkpoints: checkpoints,
            cancellationToken: cancellationToken);

    private async Task<LocalRecoveryFile[]> WriteCheckpointChunksAsync(
        string workRoot,
        string relativePrefix,
        int nextPart,
        IReadOnlyList<string> lines,
        double requestCharge,
        string database,
        string graph,
        string kind,
        long maxUncompressedBytes,
        CancellationToken cancellationToken)
    {
        var chunks = JsonLinePageChunker.Chunk(lines, maxUncompressedBytes);
        var files = new List<LocalRecoveryFile>(chunks.Length);
        for (var index = 0; index < chunks.Length; index++)
        {
            var chunk = chunks[index];
            if (chunk.UncompressedBytes > maxUncompressedBytes)
            {
                logger.Warning(
                    "A single normalized Gremlin record exceeds the configured page-byte target. " +
                    "It will remain unsplit. Database={Database} Graph={Graph} Kind={Kind} " +
                    "UncompressedBytes={UncompressedBytes} ConfiguredMaximum={ConfiguredMaximum}",
                    database, graph, kind, chunk.UncompressedBytes, maxUncompressedBytes);
            }
            var relativePath = PartPath(relativePrefix, nextPart + index);
            var localPath = Path.Combine(
                workRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            await GzipJsonLines.WriteAtomicallyAsync(
                localPath, chunk.Lines, cancellationToken);
            files.Add(await FileIntegrity.CreateRecordAsync(
                relativePath,
                workRoot,
                chunk.Lines.LongLength,
                index == 0 ? requestCharge : 0,
                cancellationToken));
        }
        return [.. files];
    }
}
