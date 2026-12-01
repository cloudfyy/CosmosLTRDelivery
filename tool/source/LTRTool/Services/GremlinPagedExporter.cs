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
        CancellationToken cancellationToken = default) =>
        ExportAsync(
            client,
            GremlinRecoveryFormat.BuildVertexQuery,
            row => GremlinRecoveryFormat.NormalizeVertex(row, partitionKeyProperty),
            database, graph, "vertices", workRoot, cancellationToken);

    public Task<GremlinPageExport> ExportEdgesAsync(
        GremlinClient client,
        string partitionKeyProperty,
        string database,
        string graph,
        string workRoot,
        CancellationToken cancellationToken = default) =>
        ExportAsync(
            client,
            (skip, count) => GremlinRecoveryFormat.BuildEdgeQuery(
                partitionKeyProperty, skip, count),
            GremlinRecoveryFormat.NormalizeEdge,
            database, graph, "edges", workRoot, cancellationToken);

    public async Task<GremlinPageExport> ExportAsync(
        string database,
        string graph,
        string kind,
        string workRoot,
        Func<int, int, Task<GremlinQueryPage>> readPageAsync,
        Func<JsonElement, string> normalize,
        int pageSize = DefaultPageSize,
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
        var files = new List<LocalRecoveryFile>();
        var labelCounts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        long itemCount = 0;
        double requestCharge = 0;
        for (var skip = 0; ; skip = checked(skip + pageSize))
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
                break;
            }
            var part = files.Count + 1;
            var relativePath = $"data/{database}/{graph}/{kind}/part-{part:D5}.json.gz";
            var localPath = Path.Combine(
                workRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            await using (var writer = await GzipJsonLines.CreateWriterAsync(
                localPath, cancellationToken))
            {
                foreach (var row in page.Rows)
                {
                    string normalized;
                    try
                    {
                        normalized = normalize(row);
                    }
                    catch (InvalidDataException error)
                    {
                        throw new InvalidDataException(
                            $"{error.Message} Kind={kind}, page={part}, item={itemCount + 1}.",
                            error);
                    }
                    await writer.WriteLineAsync(normalized, cancellationToken);
                    using var record = JsonDocument.Parse(normalized);
                    var label = record.RootElement.GetProperty("label").GetString()!;
                    labelCounts[label] = labelCounts.GetValueOrDefault(label) + 1;
                    itemCount++;
                }
            }
            var recordFile = await FileIntegrity.CreateRecordAsync(
                relativePath, workRoot, page.Rows.LongLength,
                page.RequestCharge, cancellationToken);
            files.Add(recordFile);
            logger.Information(
                "Gremlin export page completed. Database={Database} Graph={Graph} Kind={Kind} " +
                "Part={Part} Skip={Skip} Rows={Rows} Bytes={Bytes} RequestCharge={RequestCharge}",
                database, graph, kind, part, skip, page.Rows.Length,
                recordFile.ByteCount, page.RequestCharge);
            if (page.Rows.Length < pageSize)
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
            cancellationToken);
}
