using System.Text.Json;
using System.Text;
using CosmosLab.Common;
using Gremlin.Net.Driver;
using Gremlin.Net.Driver.Messages;
using Serilog;

namespace CosmosLab.LTRTool.Tests;

[TestClass]
public sealed class GremlinRecoveryFormatTests
{
    [TestMethod]
    public void GremlinRetryDelayHonorsSmallServerHintsWithoutRetryingTooFast()
    {
        var delay = GremlinQueryExecutor.CalculateRetryDelay(
            new Dictionary<string, object>
            {
                ["x-ms-retry-after-ms"] = "35"
            },
            "no embedded retry hint",
            1);
        Assert.AreEqual(TimeSpan.FromMilliseconds(250), delay);
    }

    [TestMethod]
    public void GremlinRetryDelayHandlesStructuredAndDiagnosticHints()
    {
        using var document = JsonDocument.Parse("35");
        var attributes = new Dictionary<string, object>
        {
            ["x-ms-retry-after-ms"] = document.RootElement.Clone()
        };
        Assert.AreEqual(
            TimeSpan.FromMilliseconds(250),
            GremlinQueryExecutor.CalculateRetryDelay(
                attributes, "no embedded retry hint", 1));
        Assert.AreEqual(
            TimeSpan.FromMilliseconds(1000),
            GremlinQueryExecutor.CalculateRetryDelay(
                [], "RetryAfterInMs\":\"35\"", 3));
    }

    [TestMethod]
    public void GremlinRetryDelayFallsBackAndCapsInvalidServerHints()
    {
        Assert.AreEqual(
            TimeSpan.FromMilliseconds(1000),
            GremlinQueryExecutor.CalculateRetryDelay(
                new Dictionary<string, object>
                {
                    ["x-ms-retry-after-ms"] = "not-a-number"
                },
                string.Empty,
                3));
        Assert.AreEqual(
            TimeSpan.FromMilliseconds(30_000),
            GremlinQueryExecutor.CalculateRetryDelay(
                new Dictionary<string, object>
                {
                    ["x-ms-retry-after-ms"] = "60000"
                },
                string.Empty,
                1));
    }

    [TestMethod]
    public void VertexNormalizationPreservesMultiPropertiesAndMetaProperties()
    {
        const string raw = """
            {
              "id":"v1",
              "label":"person",
              "_partition":"p1",
              "properties":{
                "pk":[{"value":"p1"}],
                "name":[
                  {"value":"Ada","properties":{"source":"imported"}},
                  {"value":"Ada Lovelace"}
                ],
                "active":[{"value":true}]
              }
            }
            """;

        var normalized = GremlinRecoveryFormat.NormalizeVertex(Json(raw), "pk");

        using var record = JsonDocument.Parse(normalized);
        Assert.AreEqual(RecoverySetSchema.CurrentVersion,
            record.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("vertex", record.RootElement.GetProperty("type").GetString());
        Assert.AreEqual("p1", record.RootElement.GetProperty("partitionKey").GetString());
        Assert.AreEqual(2, record.RootElement.GetProperty("properties")
            .GetProperty("name").GetArrayLength());
        Assert.AreEqual("imported", record.RootElement.GetProperty("properties")
            .GetProperty("name")[0].GetProperty("properties").GetProperty("source").GetString());
    }

    [TestMethod]
    public void EdgeNormalizationCarriesBothEndpointIdentities()
    {
        const string projection = """
            {
              "id":"e1","label":"knows","properties":{"weight":[2]},
              "outId":"v1","outLabel":"person","outPartition":"p1",
              "inId":"v2","inLabel":"person","inPartition":"p2"
            }
            """;

        var normalized = GremlinRecoveryFormat.NormalizeEdge(Json(projection));

        using var record = JsonDocument.Parse(normalized);
        Assert.AreEqual("edge", record.RootElement.GetProperty("type").GetString());
        Assert.AreEqual("v1",
            record.RootElement.GetProperty("outVertex").GetProperty("id").GetString());
        Assert.AreEqual("p1",
            record.RootElement.GetProperty("outVertex").GetProperty("partitionKey").GetString());
        Assert.AreEqual("v2",
            record.RootElement.GetProperty("inVertex").GetProperty("id").GetString());
        Assert.AreEqual("p2",
            record.RootElement.GetProperty("inVertex").GetProperty("partitionKey").GetString());
    }

    [TestMethod]
    public async Task GraphSonPageConversionPreservesNestedPropertiesAndWireFieldNames()
    {
        var properties = new Dictionary<string, object>
        {
            ["Name"] = new[] { new { value = "Ada", properties = new { source = "imported" } } }
        };
        var row = new Dictionary<string, object>
        {
            ["id"] = "v1", ["label"] = "person", ["_partition"] = "p1",
            ["properties"] = properties
        };
        using var client = new StaticGremlinClient(new ResultSet<Dictionary<string, object>>(
            [row], new Dictionary<string, object> { ["x-ms-request-charge"] = 1.25 }));
        using var logger = new LoggerConfiguration().CreateLogger();
        var executor = new GremlinQueryExecutor(new RequestChargeThrottle(1000, logger), logger);

        var page = await executor.SubmitJsonAsync(client, "g.V().limit(1)", CancellationToken.None);
        var record = Json(GremlinRecoveryFormat.NormalizeVertex(page.Rows.Single(), "pk"));

        Assert.AreEqual(1.25, page.RequestCharge);
        Assert.AreEqual("p1", record.GetProperty("partitionKey").GetString());
        var value = record.GetProperty("properties").GetProperty("Name")[0];
        Assert.AreEqual("Ada", value.GetProperty("value").GetString());
        Assert.AreEqual("imported", value.GetProperty("properties").GetProperty("source").GetString());
    }

    private sealed class StaticGremlinClient(ResultSet<Dictionary<string, object>> rows) : IGremlinClient
    {
        public Task<ResultSet<T>> SubmitAsync<T>(RequestMessage requestMessage) =>
            Task.FromResult(rows is ResultSet<T> result
                ? result
                : throw new InvalidOperationException("The test only returns GraphSON objects."));

        public void Dispose()
        {
        }
    }

    [TestMethod]
    public void ConflictingVertexPartitionKeysAreRejected()
    {
        const string raw = """
            {
              "id":"v1","label":"person","_partition":"p1",
              "properties":{"pk":[{"value":"p2"}]}
            }
            """;

        var error = Assert.Throws<InvalidDataException>(() =>
            GremlinRecoveryFormat.NormalizeVertex(Json(raw), "pk"));
        Assert.Contains("disagree", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public void EdgeQueryCollectsSourceAndTargetPartitionKeys()
    {
        var query = GremlinRecoveryFormat.BuildEdgeQuery("partition-key", 500, 500);

        Assert.Contains("g.E().range(500,1000)", query, StringComparison.Ordinal);
        Assert.Contains(".by(outV().values(\"partition-key\"))", query, StringComparison.Ordinal);
        Assert.Contains(".by(inV().values(\"partition-key\"))", query, StringComparison.Ordinal);
        Assert.Contains("outId", query, StringComparison.Ordinal);
        Assert.Contains("inId", query, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task PagedExporterWritesBoundedCompressedPartsAndLabelCounts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gremlin-page-tests-{Guid.NewGuid():N}");
        using var logger = new LoggerConfiguration().CreateLogger();
        var exporter = new GremlinPagedExporter(
            new GremlinQueryExecutor(new RequestChargeThrottle(10_000, logger), logger), logger);
        var offsets = new List<int>();
        var rows = new[]
        {
            RawVertex("v1", "person", "p1"),
            RawVertex("v2", "person", "p2"),
            RawVertex("v3", "project", "p3")
        };
        try
        {
            var result = await exporter.ExportAsync(
                "db",
                "graph",
                "vertices",
                root,
                (skip, count) =>
                {
                    offsets.Add(skip);
                    return Task.FromResult(new GremlinQueryPage(
                        rows.Skip(skip).Take(count).ToArray(), 0.5));
                },
                row => GremlinRecoveryFormat.NormalizeVertex(row, "pk"),
                pageSize: 2);

            CollectionAssert.AreEqual(new[] { 0, 2 }, offsets);
            Assert.HasCount(2, result.Files);
            Assert.AreEqual(3L, result.ItemCount);
            Assert.AreEqual(2L, result.LabelCounts["person"]);
            Assert.AreEqual(1L, result.LabelCounts["project"]);
            Assert.AreEqual("data/db/graph/vertices/part-00001.json.gz",
                result.Files[0].RelativePath);
            var lines = (await GzipJsonLines.ReadAsync(result.Files[0].LocalPath))
                .Concat(await GzipJsonLines.ReadAsync(result.Files[1].LocalPath)).ToArray();
            Assert.HasCount(3, lines);
            Assert.IsTrue(lines.All(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.GetProperty("schemaVersion").GetInt32() ==
                    RecoverySetSchema.CurrentVersion;
            }));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task PagedExporterSplitsAQueryResponseAtConfiguredByteTarget()
    {
        var root = Path.Combine(
            Path.GetTempPath(), $"gremlin-byte-page-tests-{Guid.NewGuid():N}");
        using var logger = new LoggerConfiguration().CreateLogger();
        var rows = new[]
        {
            RawVertex("v1", "person", "p1"),
            RawVertex("v2", "person", "p2"),
            RawVertex("v3", "person", "p3")
        };
        var normalized = rows.Select(row =>
            GremlinRecoveryFormat.NormalizeVertex(row, "pk")).ToArray();
        var maxBytes = normalized.Max(line =>
            Encoding.UTF8.GetByteCount(line + Environment.NewLine));
        var exporter = new GremlinPagedExporter(
            new GremlinQueryExecutor(
                new RequestChargeThrottle(10_000, logger), logger),
            logger,
            new LtrResumeSettings(
                GremlinPageSize: 2,
                GremlinMaxPageBytesMiB: 1));
        var offsets = new List<int>();
        try
        {
            var result = await exporter.ExportAsync(
                "db",
                "graph",
                "vertices",
                root,
                (skip, count) =>
                {
                    offsets.Add(skip);
                    return Task.FromResult(new GremlinQueryPage(
                        rows.Skip(skip).Take(count).ToArray(), 0.5));
                },
                row => GremlinRecoveryFormat.NormalizeVertex(row, "pk"),
                maxUncompressedBytes: maxBytes);

            CollectionAssert.AreEqual(new[] { 0, 2 }, offsets);
            Assert.HasCount(3, result.Files);
            Assert.AreEqual(3L, result.ItemCount);
            Assert.IsTrue(result.Files.All(file => file.ItemCount == 1));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static JsonElement RawVertex(string id, string label, string partition)
    {
        var json = JsonSerializer.Serialize(new
        {
            id,
            label,
            type = "vertex",
            _partition = partition,
            properties = new { pk = new[] { new { value = partition } } }
        });
        return Json(json);
    }

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }
}
