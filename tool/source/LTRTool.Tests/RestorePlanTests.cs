using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CosmosLab.Common;
using Microsoft.Azure.Cosmos;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CosmosLab.LTRTool.Tests;

[TestClass]
public sealed class RestorePlanTests
{
    [TestMethod]
    public async Task NoSqlPlanPersistsReportAndCountsDeltaOverlayByIdentity()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one","value":"never-log-this-value"}"""],
            ["""{"id":"a","pk":"one","value":2}""", """{"id":"b","pk":"one"}"""]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Ready", plan.Status);
        Assert.IsTrue(plan.SourceValidated);
        Assert.IsTrue(plan.TargetValidated);
        Assert.IsFalse(plan.DataWritten);
        Assert.AreEqual(1L, plan.Resources.Single().BaseRecords);
        Assert.AreEqual(2L, plan.Resources.Single().DeltaRecords);
        Assert.AreEqual(2L, plan.Resources.Single().ExpectedDocuments);
        Assert.IsTrue(plan.Findings.Any(finding => finding.Code == "NotPointInTimeRestore"));
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(plan.PlanPath));
        Assert.AreEqual("restorePlan", report.RootElement.GetProperty("operation").GetString());
        Assert.IsFalse(report.RootElement.GetProperty("dataWritten").GetBoolean());
        Assert.AreEqual(plan.RestoreId, report.RootElement.GetProperty("restoreId").GetString());
        Assert.IsTrue(fixture.Events.Events.Any(item => item.Properties.ContainsKey("restoreId")));
        Assert.IsTrue(fixture.Events.Events.Any(item => item.Properties.ContainsKey("stage")));
        Assert.IsFalse(string.Join("\n", fixture.Events.Events.Select(item => item.RenderMessage()))
            .Contains("never-log-this-value", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AllVersionsAndDeletesPlanReplaysDeleteIdentity()
    {
        using var fixture = PlanFixture.NoSql(
            [
                """{"id":"a","pk":"one","value":1}""",
                """{"id":"b","pk":"two","value":1}"""
            ],
            [
                """{"current":{"id":"a","pk":"one","value":2},"metadata":{"operationType":"replace","lsn":11}}""",
                """{"metadata":{"operationType":"delete","lsn":12,"id":"b","partitionKey":{"pk":"two"}}}""",
                """{"current":{"id":"c","pk":"three","value":1},"metadata":{"operationType":"create","lsn":13}}"""
            ]);
        fixture.ReplaceManifest(fixture.Manifest with
        {
            Containers =
            [
                fixture.Manifest.Containers[0] with
                {
                    ChangeFeedMode = "AllVersionsAndDeletes",
                    ChangeFeedSealed = true
                }
            ]
        });

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Ready", plan.Status);
        Assert.AreEqual(2L, plan.Resources.Single().BaseRecords);
        Assert.AreEqual(3L, plan.Resources.Single().DeltaRecords);
        Assert.AreEqual(2L, plan.Resources.Single().ExpectedDocuments);
        Assert.IsFalse(plan.Findings.Any(finding =>
            finding.Code == "NotPointInTimeRestore"));
        Assert.IsTrue(plan.Findings.Any(finding =>
            finding.Code == "NonAtomicSnapshot"));
    }

    [TestMethod]
    public async Task ApplyCreatesOnlyFinalNoSqlRecordsAndVerifiesReadback()
    {
        using var fixture = PlanFixture.NoSql(
            [
                """{"id":"a","tenant":"t","user":null,"value":1}""",
                """{"id":"b","tenant":"t","user":"u"}"""
            ],
            [
                """{"current":{"id":"a","tenant":"t","user":null,"value":2,"_etag":"old"},"metadata":{"operationType":"replace","lsn":11}}""",
                """{"metadata":{"operationType":"delete","lsn":12,"id":"b","partitionKey":{"tenant":"t","user":"u"}}}""",
                """{"current":{"id":"c","tenant":"t"},"metadata":{"operationType":"create","lsn":13}}"""
            ],
            paths: ["/tenant", "/user"],
            changeFeedMode: NoSqlChangeFeedMode.AllVersionsAndDeletes);
        var target = new RecordingRestoreWriter();

        var result = await fixture.ApplyAsync(target);

        Assert.AreEqual("Completed", result.Status);
        Assert.AreEqual(2L, result.RecordsCreated);
        Assert.AreEqual(1, result.VerifiedResources);
        var items = target.Records.ToDictionary(
            row => row.Record.GetProperty("id").GetString()!, row => row.Record);
        CollectionAssert.AreEquivalent(new[] { "a", "c" }, items.Keys.ToArray());
        Assert.AreEqual(2, items["a"].GetProperty("value").GetInt32());
        Assert.AreEqual(new PartitionKeyBuilder().Add("t").AddNullValue().Build(),
            RestoreTargetWriter.BuildPartitionKey(items["a"], ["/tenant", "/user"]));
        Assert.AreEqual(new PartitionKeyBuilder().Add("t").AddNoneType().Build(),
            RestoreTargetWriter.BuildPartitionKey(items["c"], ["/tenant", "/user"]));
        using var body = RestoreTargetWriter.CreateDocumentBody(items["a"]);
        using var document = await JsonDocument.ParseAsync(body);
        Assert.IsFalse(document.RootElement.TryGetProperty("_etag", out _));
        Assert.IsTrue(File.Exists(result.PlanPath));
        Assert.IsTrue(File.Exists(result.ReportPath));
    }

    [TestMethod]
    public async Task ApplyCreatesGremlinVerticesBeforeCrossPartitionEdges()
    {
        using var fixture = PlanFixture.Gremlin(
            [Vertex("same", "p1"), Vertex("same", "p2")],
            [Edge("edge", "same", "p1", "same", "p2")]);
        var target = new RecordingRestoreWriter();

        var result = await fixture.ApplyAsync(target);

        Assert.AreEqual("Completed", result.Status);
        CollectionAssert.AreEqual(new[] { "vertex", "vertex", "edge" },
            target.Records.Select(row => row.Kind).ToArray());
        var vertex = GremlinRestoreMutation.Build(target.Records[0].Record, "vertex", "/pk");
        Assert.Contains(".property(list,", vertex.Query, StringComparison.Ordinal);
        var edge = GremlinRestoreMutation.Build(target.Records[2].Record, "edge", "/pk");
        Assert.Contains(".to(g.V([", edge.Query, StringComparison.Ordinal);
        Assert.AreEqual("p1", edge.Bindings["v0"]);
        Assert.AreEqual("p2", edge.Bindings["v4"]);
        Assert.Contains("edge", edge.Bindings.Values);
        Assert.IsFalse(edge.Query.Contains("same", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ApplyDoesNotWriteToNonemptyTargets()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.Target.HasData = true;
        var writer = new RecordingRestoreWriter();

        var result = await fixture.ApplyAsync(writer);

        Assert.AreEqual("Blocked", result.Status);
        Assert.IsFalse(result.WritesStarted);
        Assert.IsEmpty(writer.Records);
        Assert.AreEqual(0, writer.CountCalls);
    }

    [TestMethod]
    public async Task ApplyRejectsUnsupportedGremlinWriteShapeBeforeAnyCreate()
    {
        var edge = JsonNode.Parse(Edge("edge", "a", "p1", "b", "p2"))!.AsObject();
        edge["properties"]!["weight"] = new JsonArray(1, 2);
        using var fixture = PlanFixture.Gremlin(
            [Vertex("a", "p1"), Vertex("b", "p2")], [edge.ToJsonString()]);
        var writer = new RecordingRestoreWriter();

        var result = await fixture.ApplyAsync(writer);

        Assert.AreEqual("Blocked", result.Status);
        Assert.IsFalse(result.WritesStarted);
        Assert.IsEmpty(writer.Records);
        Assert.AreEqual(0, fixture.Target.Calls);
        var plan = await File.ReadAllTextAsync(result.PlanPath);
        Assert.Contains("one value per edge property", plan, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ApplyRejectsUpsertBeforeReadingTheBackup()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.Configuration = fixture.Configuration with { WriteMode = RestoreWriteMode.Upsert };
        var writer = new RecordingRestoreWriter();

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.ApplyAsync(writer));

        Assert.IsEmpty(fixture.Source.Reads);
        Assert.IsEmpty(writer.Records);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ApplyRecordsFailureAfterWritesOrReadbackMismatch(bool failCreate)
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one"}""", """{"id":"b","pk":"one"}"""]);
        var writer = new RecordingRestoreWriter
        {
            FailAfter = failCreate ? 1 : null,
            OverrideDocumentCount = failCreate ? null : 1
        };
        if (failCreate)
        {
            await Assert.ThrowsAsync<IOException>(() => fixture.ApplyAsync(writer));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ApplyAsync(writer));
        }

        var reportFile = Directory.GetFiles(
            fixture.Configuration.WorkingDirectory!, "apply.json", SearchOption.AllDirectories).Single();
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(reportFile));
        Assert.AreEqual("Failed", report.RootElement.GetProperty("status").GetString());
        Assert.IsTrue(report.RootElement.GetProperty("writesStarted").GetBoolean());
        Assert.AreEqual(expected: failCreate ? 1L : 2L,
            actual: report.RootElement.GetProperty("recordsCreated").GetInt64());
        Assert.AreEqual(0, report.RootElement.GetProperty("verifiedResources").GetInt32());
    }

    [TestMethod]
    [DataRow(NoSqlChangeFeedMode.AllVersionsAndDeletes, "PerFeedRange", "NonAtomicSnapshot")]
    [DataRow(NoSqlChangeFeedMode.LatestVersion, "PerFeedRange", "NotPointInTimeRestore")]
    [DataRow(null, "None", "NotPointInTimeRestore")]
    public async Task NoSqlManifestRecordsActualChangeFeedBoundariesWithoutClaimingPointInTime(
        NoSqlChangeFeedMode? mode, string expectedBoundary, string expectedWarning)
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one"}"""],
            mode is null ? null : [],
            changeFeedMode: mode ?? NoSqlChangeFeedMode.LatestVersion);
        var original = fixture.Manifest;
        original.AccountMetadata["consistency"] = "Strong";

        fixture.RecordBackupConsistency();

        Assert.IsFalse(original.AccountMetadata.ContainsKey("backupConsistency"));
        using var document = JsonDocument.Parse(fixture.Source.Files["manifest.json"]);
        var root = document.RootElement;
        var account = root.GetProperty("accountMetadata");
        Assert.AreEqual("Strong", account.GetProperty("consistency").GetString());
        var contract = account.GetProperty("backupConsistency");
        Assert.AreEqual("ConfiguredAccount", contract.GetProperty("source").GetString());
        Assert.AreEqual(expectedBoundary, contract.GetProperty("changeFeedBoundary").GetString());
        Assert.IsFalse(contract.GetProperty("isPointInTimeSnapshot").GetBoolean());
        var positions = root.GetProperty("changeFeedPositions");
        if (mode is null)
        {
            Assert.AreEqual(0, positions.GetArrayLength());
        }
        else
        {
            var position = positions.EnumerateArray().Single();
            Assert.AreEqual("range", position.GetProperty("feedRange").GetString());
            Assert.AreEqual("start", position.GetProperty("startContinuationToken").GetString());
            Assert.AreEqual("end", position.GetProperty("endContinuationToken").GetString());
        }
        Assert.Contains("point-in-time snapshot", fixture.Manifest.Validation.Warnings.Single(),
            StringComparison.Ordinal);
        var audit = fixture.Events.Events.Single();
        Assert.AreEqual(new ScalarValue("Strong"), audit.Properties["AccountDefaultReadConsistency"]);
        Assert.AreEqual(new ScalarValue(expectedBoundary), audit.Properties["ChangeFeedBoundary"]);
        Assert.AreEqual(new ScalarValue(positions.GetArrayLength()), audit.Properties["SealedRangeCount"]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Ready", plan.Status);
        var finding = plan.Findings.Single(item => item.Code == expectedWarning);
        if (mode is null)
        {
            Assert.Contains("not sealed with Change Feed", finding.Message, StringComparison.Ordinal);
        }
        else if (mode == NoSqlChangeFeedMode.LatestVersion)
        {
            Assert.Contains("does not capture deletes", finding.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("sealed independently", finding.Message, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public async Task AllVersionsAndDeletesPlanUsesHierarchicalDeleteKeys()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","tenant":"one","user":"two"}"""],
            [
                """{"metadata":{"operationType":"delete","lsn":12,"id":"a","partitionKey":{"tenant":"one","user":"two"}}}"""
            ],
            ["/tenant", "/user"]);
        fixture.ReplaceManifest(fixture.Manifest with
        {
            Containers =
            [
                fixture.Manifest.Containers[0] with
                {
                    ChangeFeedMode = "AllVersionsAndDeletes",
                    ChangeFeedSealed = true
                }
            ]
        });

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Ready", plan.Status);
        Assert.AreEqual(0L, plan.Resources.Single().ExpectedDocuments);
    }

    [TestMethod]
    public async Task MalformedAllVersionsAndDeletesEventBlocksRestorePlanning()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one"}"""],
            ["""{"metadata":{"operationType":"delete","lsn":12,"partitionKey":{"pk":"one"}}}"""]);
        fixture.ReplaceManifest(fixture.Manifest with
        {
            Containers =
            [
                fixture.Manifest.Containers[0] with
                {
                    ChangeFeedMode = "AllVersionsAndDeletes",
                    ChangeFeedSealed = true
                }
            ]
        });

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.IsFalse(plan.SourceValidated);
        Assert.IsTrue(plan.Findings.Any(finding =>
            finding.Code == "SourceNotRecoverable" &&
            finding.Message.Contains("metadata.id", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AllVersionsAndDeletesTtlDeleteRequiresRestorePolicy()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one","ttl":60}"""],
            [
                """{"metadata":{"operationType":"delete","lsn":12,"timeToLiveExpired":true,"id":"a","partitionKey":{"pk":"one"}}}"""
            ]);
        fixture.ReplaceManifest(fixture.Manifest with
        {
            Containers =
            [
                fixture.Manifest.Containers[0] with
                {
                    ChangeFeedMode = "AllVersionsAndDeletes",
                    ChangeFeedSealed = true
                }
            ]
        });

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.AreEqual(0L, plan.Resources.Single().ExpectedDocuments);
        Assert.IsTrue(plan.Findings.Any(finding =>
            finding.Code == "TtlPolicyRequired"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoSqlBackupValidatesReplayDespiteLiveSourcePresenceChanges(bool deleteAll)
    {
        using var fixture = PlanFixture.NoSql(
            deleteAll
                ? ["""{"id":"a","pk":"one","value":"never-log-backup-value"}"""]
                : [],
            deleteAll
                ? ["""{"metadata":{"operationType":"delete","lsn":12,"id":"a","partitionKey":{"pk":"one"}}}"""]
                : ["""{"current":{"id":"a","pk":"one","value":"never-log-backup-value"},"metadata":{"operationType":"create","lsn":12}}"""],
            changeFeedMode: NoSqlChangeFeedMode.AllVersionsAndDeletes);
        var expectedDocuments = deleteAll ? 0L : 1L;
        SetSourceSample(fixture, expectedDocuments, observation: true);
        Assert.IsFalse(fixture.Manifest.Validation.SampleQueries.Single().Passed);

        var validation = await fixture.ValidateBackupAsync();

        Assert.IsTrue(validation.SampleQueriesValid);
        Assert.IsFalse(validation.SampleQueries.Single().Passed);
        Assert.IsNotEmpty(validation.Warnings);
        var replay = fixture.Events.Events.Single(item =>
            item.MessageTemplate.Text.StartsWith(
                "NoSQL backup replay validated", StringComparison.Ordinal));
        Assert.AreEqual(
            new ScalarValue(expectedDocuments), replay.Properties["ExpectedDocuments"]);
        Assert.IsTrue(fixture.Events.Events.Any(item => item.Level == LogEventLevel.Warning));
        Assert.IsFalse(string.Join("\n", fixture.Events.Events.Select(item => item.RenderMessage()))
            .Contains("never-log-backup-value", StringComparison.Ordinal));

        fixture.ReplaceManifest(fixture.Manifest with { Validation = validation });
        var plan = await fixture.RunAsync();
        Assert.AreEqual("Ready", plan.Status);
        Assert.AreEqual(expected: expectedDocuments, actual: plan.Resources.Single().ExpectedDocuments);
    }

    [TestMethod]
    public async Task NoSqlBackupRejectsMalformedDeltaAndCleansValidationIndex()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one"}"""],
            ["""{"metadata":{"operationType":"delete","lsn":12,"partitionKey":{"pk":"one"}}}"""],
            changeFeedMode: NoSqlChangeFeedMode.AllVersionsAndDeletes);
        SetSourceSample(fixture, 0, observation: true);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.ValidateBackupAsync());

        Assert.Contains("metadata.id", error.Message, StringComparison.Ordinal);
        Assert.IsTrue(fixture.Events.Events.Any(item => item.Level == LogEventLevel.Error));
        Assert.HasCount(
            0, Directory.GetFiles(fixture.BackupWorkRoot, "*.sqlite3", SearchOption.AllDirectories));
    }

    [TestMethod]
    public async Task NoSqlBackupRejectsDuplicateFullExportIdentities()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one"}""", """{"id":"a","pk":"one","value":2}"""]);
        SetSourceSample(fixture, 1, observation: true);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.ValidateBackupAsync());

        Assert.Contains("Duplicate id and partition key", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task NoSqlBackupRejectsDeltaCountMismatch()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"a","pk":"one"}"""],
            ["""{"current":{"id":"b","pk":"two"},"metadata":{"operationType":"create","lsn":12}}"""],
            changeFeedMode: NoSqlChangeFeedMode.AllVersionsAndDeletes);
        fixture.ReplaceManifest(fixture.Manifest with
        {
            ChangeFeedPositions =
            [
                fixture.Manifest.ChangeFeedPositions[0] with { ChangeCount = 2 }
            ]
        });
        SetSourceSample(fixture, 1, observation: true);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.ValidateBackupAsync());

        Assert.Contains("NoSQL record counts disagree", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(LtrApi.NoSql)]
    [DataRow(LtrApi.Gremlin)]
    public async Task BackupValidationStillRejectsLegacyAndGremlinSampleFailures(LtrApi api)
    {
        using var fixture = api == LtrApi.NoSql
            ? PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ])
            : PlanFixture.Gremlin([Vertex("a", "one")], []);
        SetSourceSample(fixture, 0, observation: false);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.ValidateBackupAsync());

        Assert.Contains("Sample-query validation failed", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task GremlinBackupValidatesCrossPartitionEdgesWithoutAnArmPartitionKeyVersion()
    {
        using var fixture = PlanFixture.Gremlin(
            [Vertex("a", "p1"), Vertex("b", "p2"), Vertex("b", "p3")],
            [Edge("ab", "a", "p1", "b", "p3")]);
        var partitionKey = fixture.Manifest.Containers[0].ContainerProperties["partitionKey"]!.AsObject();
        partitionKey.Remove("version");
        SetSourceSample(fixture, 1, observation: false);

        var validation = await fixture.ValidateBackupAsync();

        Assert.IsTrue(validation.ItemCountsValid);
        var audit = fixture.Events.Events.Single(item => item.MessageTemplate.Text.StartsWith(
            "Gremlin backup graph validated", StringComparison.Ordinal));
        Assert.AreEqual(new ScalarValue("source"), audit.Properties["Graph"]);
        Assert.AreEqual(new ScalarValue(3L), audit.Properties["VertexCount"]);
        Assert.AreEqual(new ScalarValue(1L), audit.Properties["EdgeCount"]);
        var inspected = fixture.Events.Events.Single(item => item.MessageTemplate.Text.StartsWith(
            "Recovery records inspected", StringComparison.Ordinal));
        Assert.AreEqual(new ScalarValue("backupValidation"), inspected.Properties["stage"]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        var finding = plan.Findings.Single(item => item.Code == "SourceNotRecoverable");
        Assert.Contains("Partition-key version", finding.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("missing endpoint", "references a missing vertex")]
    [DataRow("wrong partition", "references a missing vertex")]
    [DataRow("duplicate vertex", "Duplicate Gremlin vertex identity")]
    [DataRow("duplicate edge", "Duplicate Gremlin edge identity")]
    [DataRow("missing endpoint key", "omitted field 'partitionKey'")]
    public async Task GremlinBackupRejectsInvalidGraphRecordsBeforePublication(
        string damage, string expectedError)
    {
        var a = Vertex("a", "p1");
        var b = Vertex("b", "p2");
        var ab = Edge("ab", "a", "p1", "b", "p2");
        var vertices = damage switch
        {
            "missing endpoint" => [a],
            "duplicate vertex" => [a, b, b],
            _ => new[] { a, b }
        };
        var edges = damage switch
        {
            "wrong partition" => [Edge("ab", "a", "p1", "b", "wrong-partition")],
            "duplicate edge" => [ab, ab],
            "missing endpoint key" => [WithoutEndpointKey(ab)],
            _ => new[] { ab }
        };
        using var fixture = PlanFixture.Gremlin(vertices, edges);
        SetSourceSample(fixture, 1, observation: false);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateBackupAsync());

        Assert.Contains(expectedError, error.Message, StringComparison.Ordinal);
        Assert.Contains("data/db/source/", error.Message, StringComparison.Ordinal);
        Assert.Contains("line=", error.Message, StringComparison.Ordinal);
        var rejected = fixture.Events.Events.Single(item => item.Level == LogEventLevel.Error);
        Assert.AreEqual(new ScalarValue("backupValidation"), rejected.Properties["stage"]);
        Assert.HasCount(
            0, Directory.GetFiles(fixture.BackupWorkRoot, "*.sqlite3", SearchOption.AllDirectories));
    }

    [TestMethod]
    public async Task GremlinBackupRejectsIncorrectPerLabelCountsEvenWhenTotalsMatch()
    {
        using var fixture = PlanFixture.Gremlin(
            [Vertex("a", "p1"), Vertex("b", "p2")],
            [Edge("ab", "a", "p1", "b", "p2")]);
        var graph = fixture.Manifest.Containers.Single();
        fixture.ReplaceManifest(fixture.Manifest with
        {
            Containers =
            [
                graph with
                {
                    GremlinStatistics = graph.GremlinStatistics! with
                    {
                        EdgeCountsByLabel = new Dictionary<string, long> { ["unrelated-label"] = 1 }
                    }
                }
            ]
        });
        SetSourceSample(fixture, 1, observation: false);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateBackupAsync());

        Assert.Contains("Gremlin vertex/edge counts", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task HierarchicalKeysDistinguishMissingAndNullComponents()
    {
        using var fixture = PlanFixture.NoSql(
            ["""{"id":"same","tenant":{"id":"a"},"user":null}""",
             """{"id":"same","tenant":{"id":"a"}}"""],
            paths: ["/tenant/id", "/user"]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Ready", plan.Status);
        Assert.AreEqual(2L, plan.Resources.Single().ExpectedDocuments);
    }

    [TestMethod]
    public async Task GremlinPlanValidatesCrossPartitionEdgesAfterVertices()
    {
        using var fixture = PlanFixture.Gremlin(
            [Vertex("a", "p1"), Vertex("b", "p2")],
            [Edge("ab", "a", "p1", "b", "p2")]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Ready", plan.Status);
        Assert.AreEqual(2L, plan.Resources.Single().Vertices);
        Assert.AreEqual(1L, plan.Resources.Single().Edges);
        Assert.AreEqual(1, fixture.Target.Calls);
        Assert.IsFalse(plan.DataWritten);
    }

    [TestMethod]
    public async Task ExplicitGremlinEndpointPartitionKeysResolveDuplicateIds()
    {
        using var fixture = PlanFixture.Gremlin(
            [Vertex("a", "p1"), Vertex("b", "p2"), Vertex("b", "p3")],
            [Edge("ab", "a", "p1", "b", "p3")]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Ready", plan.Status);
        Assert.IsTrue(plan.SourceValidated);
        Assert.AreEqual(1, fixture.Target.Calls);
    }

    [TestMethod]
    public async Task MissingGremlinEndpointIsNotSilentlySkipped()
    {
        using var fixture = PlanFixture.Gremlin([Vertex("a", "p1")],
            [Edge("ab", "a", "p1", "missing", "p2")]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.AreEqual(0, fixture.Target.Calls);
    }

    [TestMethod]
    public async Task GremlinEndpointMustIncludeAResolvedPartitionKey()
    {
        using var fixture = PlanFixture.Gremlin(
            [Vertex("a", "p1"), Vertex("b", "p2")],
            [Edge("ab", "a", "p1", "b", "wrong-partition")]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.AreEqual(0, fixture.Target.Calls);
        Assert.IsTrue(plan.Findings.Any(finding =>
            finding.Code == "SourceNotRecoverable" &&
            finding.Message.Contains("missing vertex", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task CorruptPayloadFailsIntegrityCheckBeforeTargetAccess()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.Source.Files["data/db/source/part-00001.json.gz"][0] ^= 0xff;

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RunAsync());
        Assert.AreEqual(0, fixture.Target.Calls);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public async Task UnsupportedSchemaCannotProduceAReadyPlan(int schemaVersion)
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.ReplaceManifest(fixture.Manifest with { SchemaVersion = schemaVersion });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RunAsync());
        Assert.AreEqual(0, fixture.Target.Calls);
    }

    [TestMethod]
    public async Task UnsafeRecoveryPathIsRejectedBeforeDownload()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        var files = fixture.Manifest.Files.ToArray();
        files[0] = files[0] with { Path = "../escape.json.gz" };
        fixture.ReplaceManifest(fixture.Manifest with { Files = files });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RunAsync());
        Assert.DoesNotContain("../escape.json.gz", fixture.Source.Reads);
        Assert.AreEqual(0, fixture.Target.Calls);
    }

    [TestMethod]
    public async Task MissingCompletedMarkerIsRejected()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.Source.Files.Remove("status/COMPLETED");

        await Assert.ThrowsAsync<FileNotFoundException>(() => fixture.RunAsync());
        Assert.AreEqual(0, fixture.Target.Calls);
    }

    [TestMethod]
    public async Task NonemptyTargetRequiresExplicitUpsertIntent()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.Target.HasData = true;
        var createOnly = await fixture.RunAsync();
        Assert.AreEqual("Blocked", createOnly.Status);
        Assert.IsTrue(createOnly.Findings.Any(finding => finding.Code == "TargetNotEmpty"));

        fixture.Configuration = fixture.Configuration with { WriteMode = RestoreWriteMode.Upsert };
        var upsert = await fixture.RunAsync();
        Assert.AreEqual("Ready", upsert.Status);
        Assert.IsTrue(upsert.Findings.Any(finding => finding.Code == "OverwriteExplicitlyRequested"));
        Assert.IsFalse(upsert.DataWritten);
    }

    [TestMethod]
    [DataRow("partition", "PartitionKeyMismatch")]
    [DataRow("unique", "UniqueKeyPolicyMismatch")]
    [DataRow("ttl", "TtlMismatch")]
    public async Task IncompatibleTargetIsBlocked(string field, string expectedCode)
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        switch (field)
        {
            case "partition":
                fixture.Target.Metadata["partitionKey"]!["paths"] = new JsonArray("/other");
                break;
            case "unique":
                fixture.Target.Metadata["uniqueKeyPolicy"] = JsonNode.Parse(
                    """{"uniqueKeys":[{"paths":["/email"]}]}""");
                break;
            case "ttl":
                fixture.Target.Metadata["defaultTtl"] = 60;
                break;
        }

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.IsTrue(plan.SourceValidated);
        Assert.IsFalse(plan.TargetValidated);
        Assert.IsTrue(plan.Findings.Any(finding => finding.Code == expectedCode));
    }

    [TestMethod]
    public async Task TtlDataRequiresAnExplicitFutureExecutionPolicy()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one","ttl":60}""" ]);

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.IsTrue(plan.SourceValidated);
        Assert.IsTrue(plan.TargetValidated);
        Assert.IsTrue(plan.Findings.Any(finding => finding.Code == "TtlPolicyRequired"));
    }

    [TestMethod]
    public async Task SameAccountGuardDoesNotProbeSourceAsATarget()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.Configuration = fixture.Configuration with
        {
            Target = fixture.Configuration.Target with
            {
                AccountResourceId = fixture.Configuration.Target.AccountResourceId
                    .Replace("/targetaccount", "/sourceaccount", StringComparison.Ordinal)
            }
        };

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.AreEqual(0, fixture.Target.Calls);
        Assert.IsTrue(plan.Findings.Any(finding => finding.Code == "SourceTargetAccountMatch"));
    }

    [TestMethod]
    public async Task MissingPrecreatedTargetIsNotCreated()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        fixture.Target.Exists = false;

        var plan = await fixture.RunAsync();

        Assert.AreEqual("Blocked", plan.Status);
        Assert.IsTrue(plan.Findings.Any(finding => finding.Code == "TargetMissing"));
    }

    [TestMethod]
    public void RestoreRequiresExplicitApplyAndRejectsUnsupportedModesAndDuplicateOptions()
    {
        Assert.AreEqual(RestoreMode.Plan, RestoreOptions.Parse(["restore", "--config", "restore.json"]).Mode);
        Assert.AreEqual(RestoreMode.Apply,
            RestoreOptions.Parse(["restore", "--config", "restore.json", "--mode", "Apply"]).Mode);
        Assert.Throws<ArgumentException>(() =>
            RestoreOptions.Parse(["restore", "--config", "restore.json", "--mode", "Overwrite"]));
        Assert.Throws<ArgumentException>(() =>
            RestoreOptions.Parse(["restore", "--config", "a.json", "--config", "b.json"]));
        Assert.Throws<ArgumentException>(() => RestoreOptions.Parse(["restore"]));
    }

    [TestMethod]
    public void RestoreConfigurationLoadsStringWriteModeAndRejectsUnknownFields()
    {
        using var fixture = PlanFixture.NoSql([ """{"id":"a","pk":"one"}""" ]);
        var json = JsonSerializer.SerializeToNode(fixture.Configuration, LtrJson.Options)!.AsObject();
        json["writeMode"] = "Upsert";
        var loaded = fixture.LoadConfiguration(json);
        Assert.AreEqual(RestoreWriteMode.Upsert, loaded.WriteMode);
        Assert.AreEqual("target", loaded.Target.Containers["source"]);

        json["unexpectedOption"] = true;
        Assert.Throws<JsonException>(() => fixture.LoadConfiguration(json));
    }

    private static void SetSourceSample(PlanFixture fixture, long resultCount, bool observation)
    {
        var container = fixture.Manifest.Containers.Single();
        if (observation)
        {
            container.ContainerProperties[RecoverySetValidator.SampleQueryModeProperty] =
                RecoverySetValidator.LiveSourceObservationMode;
        }
        fixture.ReplaceManifest(fixture.Manifest with
        {
            Validation = fixture.Manifest.Validation with
            {
                SampleQueries =
                [
                    new SampleQueryValidation(
                        container.Database, container.Container, "source-query", resultCount, 0,
                        container.ItemCount == 0 ? resultCount == 0 : resultCount > 0)
                ]
            }
        });
    }

    private static string Vertex(string id, string partition) => JsonSerializer.Serialize(new
    {
        schemaVersion = RecoverySetSchema.CurrentVersion,
        id,
        label = "person",
        type = "vertex",
        partitionKey = partition,
        properties = new
        {
            pk = new[] { new { value = partition } },
            tags = new[] { new { value = "one" }, new { value = "two" } }
        }
    });

    private static string Edge(
        string id,
        string outId,
        string outPartition,
        string inId,
        string inPartition) => JsonSerializer.Serialize(new
    {
        schemaVersion = RecoverySetSchema.CurrentVersion,
        id,
        label = "knows",
        type = "edge",
        outVertex = new { id = outId, label = "person", partitionKey = outPartition },
        inVertex = new { id = inId, label = "person", partitionKey = inPartition },
        properties = new { weight = new[] { 2 } }
    });

    private static string WithoutEndpointKey(string edge)
    {
        var record = JsonNode.Parse(edge)!.AsObject();
        record["inVertex"]!.AsObject().Remove("partitionKey");
        return record.ToJsonString();
    }

    private sealed class RecordingRestoreWriter : IRestoreTargetWriter
    {
        public List<(string Kind, JsonElement Record)> Records { get; } = [];
        public int? FailAfter { get; init; }
        public long? OverrideDocumentCount { get; init; }
        public int CountCalls { get; private set; }

        public Task CreateAsync(
            RestoreResourcePlan resource, string kind, JsonElement record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Records.Count == FailAfter)
            {
                throw new IOException("Simulated target create failure.");
            }
            Records.Add((kind, record.Clone()));
            return Task.CompletedTask;
        }

        public Task<RestoreTargetCounts> CountAsync(
            LtrApi api, string targetContainer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CountCalls++;
            return Task.FromResult(new RestoreTargetCounts(
                OverrideDocumentCount ?? Records.Count(row => row.Kind == "item"),
                Records.Count(row => row.Kind == "vertex"),
                Records.Count(row => row.Kind == "edge")));
        }
    }
}

internal sealed class PlanFixture : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"cosmos-restore-tests-{Guid.NewGuid():N}");
    private readonly Serilog.Core.Logger logger;
    public MemoryRecoverySource Source { get; } = new();
    public RecordingTargetReader Target { get; }
    public RecordingLogSink Events { get; } = new();
    public RecoveryManifest Manifest { get; private set; }
    public RestoreConfiguration Configuration { get; set; }
    public string BackupWorkRoot => Path.Combine(root, "backup-validation");

    private PlanFixture(
        LtrApi api,
        string[] documents,
        string[]? extra,
        string[] paths,
        NoSqlChangeFeedMode changeFeedMode = NoSqlChangeFeedMode.LatestVersion)
    {
        logger = new LoggerConfiguration().Enrich.FromLogContext().WriteTo.Sink(Events).CreateLogger();
        var metadata = JsonNode.Parse("""
            {"id":"source","partitionKey":{"paths":["/pk"],"kind":"Hash","version":"V2"},
             "uniqueKeyPolicy":{"uniqueKeys":[]},"indexingPolicy":{"indexingMode":"consistent"},
             "defaultTtl":null}
            """)!.AsObject();
        metadata["partitionKey"]!["paths"] = new JsonArray(paths.Select(path => JsonValue.Create(path)).ToArray());
        metadata["partitionKey"]!["kind"] = paths.Length > 1 ? "MultiHash" : "Hash";
        Target = new RecordingTargetReader(metadata.DeepClone().AsObject());
        Target.Metadata["id"] = "target";
        Target.Metadata["partitionKey"]!["version"] = 2;
        Configuration = new RestoreConfiguration(
            "AzureChinaCloud",
            new RestoreSourceSettings(
                "https://archive.blob.core.chinacloudapi.cn/", "backups", "sourceaccount", "2026-11"),
            new RestoreTargetSettings(
                "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.DocumentDB/databaseAccounts/targetaccount",
                "restoredb", new Dictionary<string, string> { ["source"] = "target" }),
            WorkingDirectory: root);
        var records = new List<RecoveryFile>();
        void Add(string path, string[] lines)
        {
            var bytes = Compress(lines);
            Source.Files.Add(path, bytes);
            records.Add(Record(path, bytes, lines.LongLength));
        }
        if (api == LtrApi.NoSql)
        {
            Add("data/db/source/part-00001.json.gz", documents);
            if (extra is not null)
            {
                Add("changefeed/db/source/delta-00001.json.gz", extra);
            }
        }
        else
        {
            Add("data/db/source/vertices/part-00001.json.gz", documents);
            Add("data/db/source/edges/part-00001.json.gz", extra ?? []);
        }
        const string backupId = "cosmos-sourceaccount-2026-11";
        var checksumBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ChecksumManifest(
                RecoverySetSchema.CurrentVersion, backupId, [.. records]), LtrJson.Options);
        Source.Files.Add("checksums.json", checksumBytes);
        records.Add(Record("checksums.json", checksumBytes, 1));
        var count = documents.LongLength + (api == LtrApi.Gremlin ? extra?.LongLength ?? 0 : 0);
        var sealedFeed = api == LtrApi.NoSql && extra is not null;
        Manifest = new RecoveryManifest(
            RecoverySetSchema.CurrentVersion,
            backupId, "2026-11-01T00:00:00Z", "2026-11-01T01:00:00Z",
            "sourceaccount", api.ToString(), "chinanorth3", "AzureChinaCloud", "test", "1",
            new JsonObject(), new JsonObject(),
            [new ContainerRecoveryMetadata("db", "source", api.ToString(), metadata,
                sealedFeed ? changeFeedMode.ToString() : "NotRequested", sealedFeed, count, 0,
                api == LtrApi.Gremlin
                    ? new GremlinRecoveryStatistics(
                        documents.LongLength,
                        extra?.LongLength ?? 0,
                        CountLabels(documents),
                        CountLabels(extra ?? []))
                    : null)],
            new Dictionary<string, long> { ["db/source"] = count },
            [.. records],
            sealedFeed ? [new ChangeFeedPosition("db", "source", "range", "start", "end", extra!.LongLength, 0)] : [],
            new RecoveryValidation(true, true, true, false, [], []),
            new ReplicationValidation(false, "NotConfigured", null, 0, 0, null), "Completed");
        Source.Files.Add("status/COMPLETED", []);
        ReplaceManifest(Manifest);
    }

    public static PlanFixture NoSql(
        string[] documents,
        string[]? delta = null,
        string[]? paths = null,
        NoSqlChangeFeedMode changeFeedMode = NoSqlChangeFeedMode.LatestVersion) =>
        new(LtrApi.NoSql, documents, delta, paths ?? ["/pk"], changeFeedMode);

    public static PlanFixture Gremlin(string[] vertices, string[] edges) =>
        new(LtrApi.Gremlin, vertices, edges, ["/pk"]);

    public void ReplaceManifest(RecoveryManifest manifest)
    {
        Manifest = manifest;
        Source.Files["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest, LtrJson.Options);
    }

    public void RecordBackupConsistency() =>
        ReplaceManifest(RecoverySetFinalizer.RecordBackupConsistency(Manifest, logger));

    public Task<RestorePlan> RunAsync() =>
        new RestoreApplication(Configuration, Source, Target, logger).RunAsync();

    public Task<RestoreApplyResult> ApplyAsync(IRestoreTargetWriter writer) =>
        new RestoreApplication(Configuration, Source, Target, logger).RunApplyAsync(writer);

    public async Task<RecoveryValidation> ValidateBackupAsync()
    {
        var recoverySet = await new RecoverySetReader(Source, logger).ReadAsync(
            Configuration, BackupWorkRoot);
        var files = recoverySet.Manifest.Files.Select(file => new LocalRecoveryFile(
            file.Path, recoverySet.Files[file.Path], file.ItemCount, file.Bytes,
            file.Sha256, file.RequestCharge)).ToArray();
        return await RecoverySetValidator.ValidateAsync(
            recoverySet.Manifest, files, BackupWorkRoot, logger);
    }

    public RestoreConfiguration LoadConfiguration(JsonObject json)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "restore.json");
        var restore = json.DeepClone().AsObject();
        restore.Remove("cloudName");
        var unified = new JsonObject
        {
            ["cloudName"] = "AzureChinaCloud",
            ["storage"] = new JsonObject
            {
                ["blobEndpoint"] = "https://archive.blob.core.chinacloudapi.cn/",
                ["containers"] = new JsonArray("backups")
            },
            ["restore"] = restore
        };
        File.WriteAllText(path, unified.ToJsonString(LtrJson.Options));
        return RestoreConfiguration.Load(path);
    }

    private static byte[] Compress(string[] lines)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
        {
            foreach (var line in lines)
            {
                writer.WriteLine(line);
            }
        }
        return output.ToArray();
    }

    private static RecoveryFile Record(string path, byte[] bytes, long count) =>
        new(path, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), count, 0);

    private static Dictionary<string, long> CountLabels(IEnumerable<string> records)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            using var document = JsonDocument.Parse(record);
            var label = document.RootElement.GetProperty("label").GetString()!;
            counts[label] = counts.TryGetValue(label, out var count) ? count + 1 : 1;
        }
        return counts;
    }

    public void Dispose()
    {
        logger.Dispose();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

internal sealed class MemoryRecoverySource : IRecoverySetSource
{
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
    public List<string> Reads { get; } = [];

    public Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add(relativePath);
        if (!Files.TryGetValue(relativePath, out var bytes))
        {
            throw new FileNotFoundException("Synthetic recovery file missing.", relativePath);
        }
        return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }
}

internal sealed class RecordingTargetReader(JsonObject metadata) : IRestoreTargetReader
{
    public JsonObject Metadata { get; } = metadata;
    public bool Exists { get; set; } = true;
    public bool HasData { get; set; }
    public int Calls { get; private set; }

    public Task<RestoreTargetSnapshot> ReadAsync(
        RestoreConfiguration configuration,
        LtrApi api,
        string targetContainer,
        CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(new RestoreTargetSnapshot(Exists, Exists ? Metadata : null, HasData));
    }
}

internal sealed class RecordingLogSink : ILogEventSink
{
    public ConcurrentQueue<LogEvent> Events { get; } = new();
    public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
}
