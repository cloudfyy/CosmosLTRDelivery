using System.Net;
using System.Text.Json;
using System.Text;
using Azure.Core;
using CosmosLab.Common;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Time.Testing;
using Serilog;
using Serilog.Events;

namespace CosmosLab.LTRTool.Tests;

[TestClass]
public sealed class BackupResumeTests
{
    [TestMethod]
    public async Task CheckpointStoreResumesFileAndCursorAtomically()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor();
        var resume = Resume();
        var started = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        BackupCheckpointStore checkpoint;
        try
        {
            checkpoint = BackupCheckpointStore.Create(
                root, resume, descriptor, logger, started);
            var operationRoot = checkpoint.OperationRoot;
            var relative = ".pages/data/db/items/range-00001/page-00000001.json.gz";
            var secondRelative =
                ".pages/data/db/items/range-00001/page-00000002.json.gz";
            await GzipJsonLines.WriteAtomicallyAsync(
                Local(operationRoot, relative), ["{\"id\":\"a\"}"]);
            await GzipJsonLines.WriteAtomicallyAsync(
                Local(operationRoot, secondRelative), ["{\"id\":\"b\"}"]);
            var file = await FileIntegrity.CreateRecordAsync(relative, operationRoot, 1, 2.5);
            var secondFile = await FileIntegrity.CreateRecordAsync(
                secondRelative, operationRoot, 1, 0);
            await checkpoint.RecordFilesAndCheckpointAsync(
                [file, secondFile],
                "nosql:data:db:items:00001",
                new NoSqlPageCheckpoint(
                    2,
                    "range-json",
                    500,
                    64L * 1024 * 1024,
                    "continuation-1",
                    2,
                    2,
                    2.5,
                    false));
            Assert.AreEqual(started, checkpoint.StartedUtc);
            await checkpoint.DisposeAsync();

            await using (var resumed = BackupCheckpointStore.Create(
                root, resume, descriptor, logger, started))
            {
                var restoredFile = await resumed.TryReuseFileAsync(relative);
                Assert.IsNotNull(restoredFile);
                var cursor = await resumed.GetCheckpointAsync<NoSqlPageCheckpoint>(
                    "nosql:data:db:items:00001");
                Assert.AreEqual("continuation-1", cursor!.ContinuationToken);
                Assert.AreEqual(2L, cursor.ItemCount);
                Assert.AreEqual(2, cursor.NextPage);
                Assert.AreEqual(2.5, cursor.RequestCharge);
                Assert.AreEqual(descriptor.Fingerprint, resumed.Fingerprint);
            }
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    public async Task CorruptCheckpointFileIsDeletedAndMustBeReExported()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor();
        try
        {
            await using var checkpoint = BackupCheckpointStore.Create(
                root, Resume(), descriptor, logger);
            var relative = "metadata/account.json";
            var path = Local(checkpoint.OperationRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "{}");
            var file = await FileIntegrity.CreateRecordAsync(
                relative, checkpoint.OperationRoot, 1, 0);
            await checkpoint.RecordFileAsync(file);
            await File.WriteAllTextAsync(path, "{\"changed\":true}");

            Assert.IsNull(await checkpoint.TryReuseFileAsync(relative));
            Assert.IsFalse(File.Exists(path));
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    public async Task ConflictingOperationIdentityAndSecondLocalProcessAreRejected()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor();
        try
        {
            await using var first = BackupCheckpointStore.Create(
                root, Resume(), descriptor, logger);
            Assert.Throws<InvalidOperationException>(() =>
                BackupCheckpointStore.Create(root, Resume(), descriptor, logger));

            await first.DisposeAsync();
            var changed = descriptor with { Resources = ["different"] };
            Assert.Throws<InvalidOperationException>(() =>
                BackupCheckpointStore.Create(root, Resume(), changed, logger));
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    [DataRow("data-cursor")]
    [DataRow("data-page")]
    [DataRow("data-file")]
    [DataRow("catch-up")]
    [DataRow("position")]
    [DataRow("delta-file")]
    public async Task NoSqlResumeRejectsProgressWithoutAStartBinding(string progress)
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.AddDependentProgressAsync(progress);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.ReadStartAsync());

        Assert.Contains("new backup ID", error.Message, StringComparison.Ordinal);
        Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedBindingCheckpoint>(
            NoSqlResumeFixture.BindingScope));
        var rejected = fixture.Events.Events.Single(item => item.Level == LogEventLevel.Error);
        Assert.AreEqual(new ScalarValue("db"), rejected.Properties["Database"]);
        Assert.AreEqual(new ScalarValue("items"), rejected.Properties["Container"]);
        Assert.AreEqual(new ScalarValue(1), rejected.Properties["Range"]);
    }

    [TestMethod]
    public async Task NoSqlLegacyStartCannotBeAdoptedAfterAnEmptyFullExport()
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.Checkpoints.SetCheckpointAsync(
            NoSqlResumeFixture.StartScope, NoSqlResumeFixture.Start());
        await fixture.AddDependentProgressAsync("data-cursor");

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.ReadStartAsync());

        Assert.Contains("without an independent", error.Message, StringComparison.Ordinal);
        var start = await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedStartCheckpoint>(
            NoSqlResumeFixture.StartScope);
        Assert.AreEqual(NoSqlResumeFixture.OriginalStart, start!.ContinuationToken);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("token")]
    [DataRow("mode")]
    [DataRow("incomplete")]
    [DataRow("binding")]
    [DataRow("unreadable")]
    public async Task NoSqlBoundStartCannotBeReplacedAfterCheckpointDamage(string damage)
    {
        await using var fixture = new NoSqlResumeFixture();
        var original = NoSqlResumeFixture.Start();
        await fixture.BindAsync(original);
        var baseline = await fixture.WriteFileAsync(
            "data/db/items/part-00001.json.gz", """{"id":"a"}""");
        switch (damage)
        {
            case "missing":
                await fixture.Checkpoints.ResetAsync(NoSqlResumeFixture.StartScope, ".unused/");
                break;
            case "token":
                await fixture.Checkpoints.SetCheckpointAsync(
                    NoSqlResumeFixture.StartScope,
                    original with { ContinuationToken = "replacement-start" });
                break;
            case "mode":
                await fixture.Checkpoints.SetCheckpointAsync(
                    NoSqlResumeFixture.StartScope,
                    original with { ChangeFeedMode = "AllVersionsAndDeletes" });
                break;
            case "incomplete":
                await fixture.Checkpoints.SetCheckpointAsync(
                    NoSqlResumeFixture.StartScope, original with { Complete = false });
                break;
            case "binding":
                await fixture.Checkpoints.SetCheckpointAsync(
                    NoSqlResumeFixture.BindingScope,
                    new NoSqlChangeFeedBindingCheckpoint(
                        2, "LatestVersion", "range-json", "replacement-start"));
                break;
            case "unreadable":
                await fixture.Checkpoints.SetCheckpointAsync(
                    NoSqlResumeFixture.StartScope, "not-a-start-checkpoint");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(damage));
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ReadStartAsync());

        Assert.IsNotNull(await fixture.Checkpoints.TryReuseFileAsync(baseline.RelativePath));
        Assert.IsFalse(string.Join("\n", fixture.Events.Events.Select(item => item.ToString()))
            .Contains(NoSqlResumeFixture.OriginalStart, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(NoSqlChangeFeedMode.LatestVersion)]
    [DataRow(NoSqlChangeFeedMode.AllVersionsAndDeletes)]
    public async Task NoSqlCatchUpPagesDoNotInvalidateTheOriginalStart(NoSqlChangeFeedMode mode)
    {
        await using var fixture = new NoSqlResumeFixture(mode);
        await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000001.json.gz", """{"id":"a"}""");
        var storedMode = mode == NoSqlChangeFeedMode.LatestVersion ? null : mode.ToString();
        await fixture.BindAsync(NoSqlResumeFixture.Start(1) with { ChangeFeedMode = storedMode });
        await fixture.AddDependentProgressAsync("data-cursor");
        await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000002.json.gz", """{"id":"b"}""");
        var catchUp = new NoSqlChangeFeedCheckpoint(
            2, 500, 64L * 1024 * 1024, storedMode,
            NoSqlResumeFixture.OriginalStart, "catch-up-end", 2, 2, 0, false);
        await fixture.Checkpoints.SetCheckpointAsync(NoSqlResumeFixture.CatchUpScope, catchUp);

        var start = await fixture.ReadStartAsync();
        var resumed = await fixture.Exporter.ReadChangeFeedCatchUpCheckpointAsync(
            fixture.Checkpoints, "db", "items", fixture.Cursor);

        Assert.AreEqual(NoSqlResumeFixture.OriginalStart, start!.ContinuationToken);
        Assert.AreEqual(1, start.NextPage);
        Assert.AreEqual(catchUp, resumed);
        Assert.HasCount(2, await fixture.Checkpoints.GetFilesAsync(NoSqlResumeFixture.PagePrefix));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoSqlCatchUpRejectsOrphanOrGappedPages(bool hasCursor)
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.BindAsync(NoSqlResumeFixture.Start());
        await fixture.AddDependentProgressAsync("data-cursor");
        await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000002.json.gz", """{"id":"a"}""");
        if (hasCursor)
        {
            await fixture.Checkpoints.SetCheckpointAsync(
                NoSqlResumeFixture.CatchUpScope,
                new NoSqlChangeFeedCheckpoint(
                    2, 500, 64L * 1024 * 1024, "LatestVersion",
                    NoSqlResumeFixture.OriginalStart, "end", 1, 1, 0, false));
        }

        await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Exporter.ReadChangeFeedCatchUpCheckpointAsync(
                fixture.Checkpoints, "db", "items", fixture.Cursor));

        var preserved = await fixture.ReadStartAsync();
        Assert.AreEqual(NoSqlResumeFixture.OriginalStart, preserved!.ContinuationToken);
        Assert.HasCount(1, await fixture.Checkpoints.GetFilesAsync(NoSqlResumeFixture.PagePrefix));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoSqlMissingOrCorruptPagesNeverRebindTheOriginalStart(bool corrupt)
    {
        await using var fixture = new NoSqlResumeFixture();
        var page = await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000001.json.gz", """{"id":"a"}""");
        await fixture.BindAsync(NoSqlResumeFixture.Start(1));
        var baseline = await fixture.WriteFileAsync(
            "data/db/items/part-00001.json.gz", """{"id":"a"}""");
        if (corrupt)
        {
            await File.WriteAllTextAsync(page.LocalPath, "corrupt");
        }
        else
        {
            File.Delete(page.LocalPath);
        }

        var start = await fixture.ReadStartAsync();
        Assert.AreEqual(NoSqlResumeFixture.OriginalStart, start!.ContinuationToken);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Exporter.ReadChangeFeedCatchUpCheckpointAsync(
                fixture.Checkpoints, "db", "items", fixture.Cursor));

        Assert.IsNotNull(await fixture.Checkpoints.TryReuseFileAsync(baseline.RelativePath));
        var preserved = await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedStartCheckpoint>(
            NoSqlResumeFixture.StartScope);
        Assert.AreEqual(NoSqlResumeFixture.OriginalStart, preserved!.ContinuationToken);
    }

    [TestMethod]
    [DataRow("intact")]
    [DataRow("reconstructible")]
    [DataRow("lost")]
    public async Task NoSqlCompletedDeltaReuseRequiresTheOriginalFullScanBaseline(string baseline)
    {
        await using var fixture = new NoSqlResumeFixture();
        var page = await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000001.json.gz", """{"id":"a"}""");
        await fixture.BindAsync(NoSqlResumeFixture.Start(1));
        const string baselineRecord = """{"id":"base"}""";
        var fullPart = await fixture.WriteFileAsync("data/db/items/part-00001.json.gz", baselineRecord);
        if (baseline == "reconstructible")
        {
            await fixture.WriteFileAsync(
                ".pages/data/db/items/range-00001/page-00000001.json.gz", baselineRecord);
            await fixture.Checkpoints.SetCheckpointAsync(
                "nosql:data:db:items:00001",
                new NoSqlPageCheckpoint(
                    2, fixture.Cursor.FeedRangeJson, 500, 64L * 1024 * 1024, null, 1, 1, 0, true));
        }
        if (baseline != "intact")
        {
            File.Delete(fullPart.LocalPath);
        }
        await fixture.WriteFileAsync(
            "changefeed/db/items/delta-00001.json.gz", """{"id":"a"}""", """{"id":"b"}""");
        await fixture.Checkpoints.SetCheckpointAsync(
            NoSqlResumeFixture.PositionScope,
            new ChangeFeedPosition(
                "db", "items", "range-json", NoSqlResumeFixture.OriginalStart, "end", 2, 0));
        File.Delete(page.LocalPath);

        var run = fixture.Exporter.ExportWhileCollectingChangeFeedAsync(
            fixture.Checkpoints, "db", "items", [fixture.Cursor], 1, TimeSpan.FromSeconds(3),
            (index, readSlots, requireBaseline, token) => fixture.Exporter.ExportFeedRangeAsync(
                fixture.Checkpoints, "db", "items", index, fixture.Cursor.FeedRangeJson,
                readSlots, requireBaseline,
                _ => throw new InvalidOperationException("The original baseline must not be re-scanned."),
                token),
            (_, _) => throw new InvalidOperationException("The completed delta must not be fetched again."));

        if (baseline == "lost")
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => run);
            Assert.Contains("full-scan baseline cannot be reused", error.Message, StringComparison.Ordinal);
            Assert.Contains("new backup ID", error.Message, StringComparison.Ordinal);
            return;
        }
        var result = await run;
        CollectionAssert.AreEqual(new[] { baselineRecord },
            await GzipJsonLines.ReadAsync(result.Ranges.Single().File.LocalPath));
        var position = result.Deltas.Single().Position;
        Assert.AreEqual(NoSqlResumeFixture.OriginalStart, position.StartContinuationToken);
        Assert.AreEqual("end", position.EndContinuationToken);
        Assert.AreEqual(2L, position.ChangeCount);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("start")]
    [DataRow("range")]
    [DataRow("resource")]
    [DataRow("end")]
    [DataRow("count")]
    public async Task NoSqlCompletedDeltaRejectsAnUnpairedPosition(string damage)
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.BindAsync(NoSqlResumeFixture.Start());
        var delta = await fixture.WriteFileAsync(
            "changefeed/db/items/delta-00001.json.gz", """{"id":"a"}""");
        var position = new ChangeFeedPosition(
            "db", "items", "range-json", NoSqlResumeFixture.OriginalStart, "end", 1, 0);
        position = damage switch
        {
            "start" => position with { StartContinuationToken = "different-start" },
            "range" => position with { FeedRange = "different-range" },
            "resource" => position with { Database = "different-database" },
            "end" => position with { EndContinuationToken = "" },
            "count" => position with { ChangeCount = 2 },
            "missing" => position,
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
        if (damage != "missing")
        {
            await fixture.Checkpoints.SetCheckpointAsync(NoSqlResumeFixture.PositionScope, position);
        }

        await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Exporter.TryReuseChangeFeedAsync(
                fixture.Checkpoints, "db", "items", fixture.Cursor));

        Assert.IsNotNull(await fixture.Checkpoints.TryReuseFileAsync(delta.RelativePath));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoSqlInitializationCanRestartBeforeAnyDependentProgress(bool hasCheckpoint)
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000001.json.gz", """{"id":"a"}""");
        if (hasCheckpoint)
        {
            await fixture.Checkpoints.SetCheckpointAsync(
                NoSqlResumeFixture.StartScope, NoSqlResumeFixture.Start(1) with { SchemaVersion = 1 });
        }

        Assert.IsNull(await fixture.ReadStartAsync());

        Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedStartCheckpoint>(
            NoSqlResumeFixture.StartScope));
        Assert.HasCount(0, await fixture.Checkpoints.GetFilesAsync(NoSqlResumeFixture.PagePrefix));
        Assert.IsTrue(fixture.Events.Events.Any(item => item.Level == LogEventLevel.Warning));
    }

    [TestMethod]
    [DataRow("../escape/")]
    [DataRow(".pages//")]
    [DataRow("/")]
    [DataRow("")]
    public async Task UnsafeResetPrefixesDoNotRemoveCheckpointsOrFiles(string prefix)
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.BindAsync(NoSqlResumeFixture.Start());
        var file = await fixture.WriteFileAsync("metadata/account.json", """{"id":"account"}""");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Checkpoints.ResetAsync(NoSqlResumeFixture.StartScope, prefix));

        var start = await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedStartCheckpoint>(
            NoSqlResumeFixture.StartScope);
        Assert.IsNotNull(start);
        Assert.AreEqual(NoSqlResumeFixture.OriginalStart, start.ContinuationToken);
        Assert.IsNotNull(await fixture.Checkpoints.TryReuseFileAsync(file.RelativePath));
    }

    [TestMethod]
    public async Task NoSqlIncompleteInitializationResumesWithoutCreatingABinding()
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000001.json.gz", """{"id":"a"}""");
        var original = NoSqlResumeFixture.Start(1) with { Complete = false, ChangeFeedMode = null };
        await fixture.Checkpoints.SetCheckpointAsync(NoSqlResumeFixture.StartScope, original);

        var resumed = await fixture.ReadStartAsync();

        Assert.AreEqual(original, resumed);
        Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedBindingCheckpoint>(
            NoSqlResumeFixture.BindingScope));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.OK)]
    [DataRow(HttpStatusCode.NotModified)]
    public async Task NoSqlInitializationStopsAtDeadlineAndResumesFromLastDurablePage(
        HttpStatusCode lateStatus)
    {
        var time = new FakeTimeProvider();
        await using var fixture = new NoSqlResumeFixture(timeProvider: time);
        var timeout = TimeSpan.FromSeconds(3);
        var reads = 0;

        var error = await Assert.ThrowsAsync<TimeoutException>(() => fixture.CaptureStartAsync(
            continuation =>
            {
                Assert.IsNull(continuation);
                return new TestChangeFeedIterator(_ =>
                {
                    if (++reads > 3)
                    {
                        throw new InvalidOperationException("Read continued past the initialization deadline.");
                    }
                    time.Advance(TimeSpan.FromSeconds(1));
                    var status = reads == 3 ? lateStatus : HttpStatusCode.OK;
                    return Task.FromResult(ChangeFeedResponse(status, $"start-page-{reads}"));
                });
            },
            timeout));

        Assert.Contains("db/items range 1 within 3 seconds", error.Message, StringComparison.Ordinal);
        Assert.AreEqual(3, reads);
        var saved = await fixture.ReadStartAsync();
        Assert.IsNotNull(saved);
        Assert.IsFalse(saved.Complete);
        Assert.AreEqual("start-page-2", saved.ContinuationToken);
        Assert.HasCount(2, await fixture.Checkpoints.GetFilesAsync(NoSqlResumeFixture.PagePrefix));
        Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedBindingCheckpoint>(
            NoSqlResumeFixture.BindingScope));

        var warning = fixture.Events.Events.Single(item => item.Level == LogEventLevel.Warning);
        Assert.AreEqual(new ScalarValue("db"), warning.Properties["Database"]);
        Assert.AreEqual(new ScalarValue("items"), warning.Properties["Container"]);
        Assert.AreEqual(new ScalarValue(1), warning.Properties["Range"]);
        Assert.AreEqual(new ScalarValue(3d), warning.Properties["TimeoutSeconds"]);
        Assert.AreEqual(new ScalarValue(2), warning.Properties["CheckpointChunks"]);
        Assert.AreEqual(new ScalarValue(2L), warning.Properties["ChangeCount"]);
        Assert.AreEqual(new ScalarValue(2d), warning.Properties["RequestCharge"]);
        Assert.IsFalse(warning.RenderMessage().Contains(saved.ContinuationToken, StringComparison.Ordinal));

        var cursor = await fixture.CaptureStartAsync(
            continuation =>
            {
                Assert.AreEqual(saved.ContinuationToken, continuation);
                return new TestChangeFeedIterator(_ => Task.FromResult(
                    ChangeFeedResponse(HttpStatusCode.NotModified, "bound-start")));
            },
            timeout);

        var binding = await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedBindingCheckpoint>(
            NoSqlResumeFixture.BindingScope);
        Assert.IsNotNull(binding);
        Assert.AreEqual("bound-start", cursor.StartContinuationToken);
        Assert.AreEqual(cursor.StartContinuationToken, binding.StartContinuationToken);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoSqlInitializationCancelsPendingReadAndDistinguishesCallerCancellation(
        bool cancelCaller)
    {
        var time = new FakeTimeProvider();
        await using var fixture = new NoSqlResumeFixture(timeProvider: time);
        await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000001.json.gz", """{"id":"a"}""");
        var saved = NoSqlResumeFixture.Start(1) with { Complete = false };
        await fixture.Checkpoints.SetCheckpointAsync(NoSqlResumeFixture.StartScope, saved);
        using var caller = new CancellationTokenSource();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(3);
        var guard = TimeSpan.FromSeconds(5);
        var running = fixture.CaptureStartAsync(
            _ => new TestChangeFeedIterator(async token =>
            {
                var pendingRead = Task.Delay(Timeout.InfiniteTimeSpan, token);
                readStarted.SetResult();
                await pendingRead;
                throw new InvalidOperationException("The pending read should have been canceled.");
            }),
            timeout, caller.Token);
        try
        {
            await readStarted.Task.WaitAsync(guard);
            if (cancelCaller)
            {
                caller.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => running.WaitAsync(guard));
            }
            else
            {
                time.Advance(timeout);
                var error = await Assert.ThrowsAsync<TimeoutException>(() => running.WaitAsync(guard));
                Assert.Contains("did not reach HTTP 304", error.Message, StringComparison.Ordinal);
            }

            Assert.AreEqual(saved, await fixture.ReadStartAsync());
            Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedBindingCheckpoint>(
                NoSqlResumeFixture.BindingScope));
            Assert.AreEqual(!cancelCaller, fixture.Events.Events.Any(item =>
                item.MessageTemplate.Text.StartsWith(
                    "Change Feed initialization timed out.", StringComparison.Ordinal)));
        }
        finally
        {
            caller.Cancel();
        }
    }

    [TestMethod]
    public async Task NoSqlCollectsAfterAnIdlePollAndSealsOnlyAfterAllScans()
    {
        var time = new CollectionTestClock();
        await using var fixture = new NoSqlResumeFixture(timeProvider: time);
        var first = fixture.Cursor;
        var second = new ChangeFeedCursor(1, "second-range", "second-start", 0);
        await fixture.BindAsync(NoSqlResumeFixture.Start());
        await fixture.BindAsync(NoSqlResumeFixture.Start() with
        {
            FeedRangeJson = second.FeedRangeJson,
            ContinuationToken = second.StartContinuationToken
        }, second.Index);

        var finishLastScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageCollected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRangeReadsAfterPage = 0;
        var guard = TimeSpan.FromSeconds(10);
        using var caller = new CancellationTokenSource(guard);
        var running = fixture.CollectDuringScanAsync(
            [first, second],
            async (index, _, token) =>
            {
                if (index == second.Index)
                {
                    await finishLastScan.Task.WaitAsync(token);
                }
                return await fixture.ScanResultAsync(index);
            },
            (index, continuation) => new TestChangeFeedIterator(async token =>
            {
                if (index == second.Index)
                {
                    return ChangeFeedResponse(HttpStatusCode.NotModified, "second-idle");
                }
                switch (continuation)
                {
                    case NoSqlResumeFixture.OriginalStart:
                        return ChangeFeedResponse(HttpStatusCode.NotModified, "first-idle");
                    case "first-idle":
                        return ChangeFeedResponse(HttpStatusCode.OK, "first-collected",
                            """[{"id":"during-scan"}]""");
                    case "first-collected":
                        if (Interlocked.Increment(ref firstRangeReadsAfterPage) == 1)
                        {
                            pageCollected.SetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        }
                        Assert.IsTrue(finishLastScan.Task.IsCompletedSuccessfully);
                        return ChangeFeedResponse(HttpStatusCode.OK, "first-tail",
                            """[{"id":"final-catch-up"}]""");
                    case "first-tail":
                        return ChangeFeedResponse(HttpStatusCode.NotModified, "first-sealed");
                    default:
                        throw new InvalidOperationException("The Change Feed read used the wrong checkpoint.");
                }
            }),
            caller.Token);
        try
        {
            await time.BothPollDelaysScheduled.WaitAsync(caller.Token);
            var idle = await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedCheckpoint>(
                NoSqlResumeFixture.CatchUpScope);
            Assert.IsNotNull(idle);
            Assert.IsFalse(idle.Complete);
            Assert.AreEqual("first-idle", idle.EndContinuationToken);

            time.Advance(TimeSpan.FromSeconds(5));
            await pageCollected.Task.WaitAsync(caller.Token);
            var collected = await fixture.Checkpoints.GetCheckpointAsync<NoSqlChangeFeedCheckpoint>(
                NoSqlResumeFixture.CatchUpScope);
            Assert.IsNotNull(collected);
            Assert.AreEqual("first-collected", collected.EndContinuationToken);
            Assert.AreEqual(1L, collected.ItemCount);
            Assert.IsFalse(collected.Complete);
            Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<ChangeFeedPosition>(
                NoSqlResumeFixture.PositionScope));
            Assert.IsFalse(running.IsCompleted);

            finishLastScan.SetResult();
            var result = await running.WaitAsync(caller.Token);

            Assert.HasCount(2, result.Ranges);
            Assert.HasCount(2, result.Deltas);
            var delta = result.Deltas[0];
            Assert.AreEqual(first.StartContinuationToken, delta.Position.StartContinuationToken);
            Assert.AreEqual("first-sealed", delta.Position.EndContinuationToken);
            Assert.AreEqual(2L, delta.Position.ChangeCount);
            CollectionAssert.AreEqual(
                new[] { """{"id":"during-scan"}""", """{"id":"final-catch-up"}""" },
                await GzipJsonLines.ReadAsync(delta.File.LocalPath));
            Assert.AreEqual(0L, result.Deltas[1].Position.ChangeCount);
        }
        finally
        {
            await caller.CancelAsync();
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NoSqlScanAndCollectorCancelEachOtherOnFailure(bool failScan)
    {
        await using var fixture = new NoSqlResumeFixture();
        await fixture.BindAsync(NoSqlResumeFixture.Start());
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collectionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<IOException>(() => fixture.CollectDuringScanAsync(
            [fixture.Cursor],
            async (_, _, token) =>
            {
                scanStarted.SetResult();
                await collectionStarted.Task.WaitAsync(token);
                if (failScan)
                {
                    throw new IOException("Injected full scan failure.");
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The scan should have been canceled.");
            },
            (_, _) => new TestChangeFeedIterator(async token =>
            {
                collectionStarted.SetResult();
                await scanStarted.Task.WaitAsync(token);
                if (!failScan)
                {
                    throw new IOException("Injected Change Feed read failure.");
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The collector should have been canceled.");
            }),
            guard.Token));

        var expected = failScan ? "Injected full scan failure." : "Injected Change Feed read failure.";
        Assert.AreEqual(expected, error.Message);
        Assert.IsFalse(guard.IsCancellationRequested);
        Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<ChangeFeedPosition>(
            NoSqlResumeFixture.PositionScope));
    }

    [TestMethod]
    public async Task NoSqlFinalCatchUpStartsItsOwnDeadlineAndRetainsProgressOnTimeout()
    {
        var time = new FakeTimeProvider();
        await using var fixture = new NoSqlResumeFixture(timeProvider: time);
        await fixture.WriteFileAsync(
            NoSqlResumeFixture.PagePrefix + "page-00000001.json.gz", """{"id":"before-scan"}""");
        await fixture.BindAsync(NoSqlResumeFixture.Start(1));
        var finishScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var onlineReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var running = fixture.CollectDuringScanAsync(
            [fixture.Cursor],
            async (index, _, token) =>
            {
                await finishScan.Task.WaitAsync(token);
                return await fixture.ScanResultAsync(index);
            },
            (_, continuation) => new TestChangeFeedIterator(async token =>
            {
                Assert.AreEqual(fixture.Cursor.StartContinuationToken, continuation);
                var phaseStarted = Interlocked.Increment(ref reads) == 1
                    ? onlineReadStarted : finalReadStarted;
                var pendingRead = Task.Delay(Timeout.InfiniteTimeSpan, token);
                phaseStarted.SetResult();
                await pendingRead;
                throw new InvalidOperationException("The in-flight read should have been canceled.");
            }),
            guard.Token);
        try
        {
            await onlineReadStarted.Task.WaitAsync(guard.Token);
            time.Advance(TimeSpan.FromMinutes(1));
            Assert.IsFalse(running.IsCompleted);
            finishScan.SetResult();
            await finalReadStarted.Task.WaitAsync(guard.Token);
            time.Advance(TimeSpan.FromSeconds(3));

            var error = await Assert.ThrowsAsync<TimeoutException>(() => running.WaitAsync(guard.Token));
            Assert.Contains("db/items range 1 within 3 seconds", error.Message, StringComparison.Ordinal);
            Assert.AreEqual(2, reads);
            var state = await fixture.Exporter.ReadChangeFeedCatchUpCheckpointAsync(
                fixture.Checkpoints, "db", "items", fixture.Cursor);
            Assert.AreEqual(1L, state.ItemCount);
            Assert.IsFalse(state.Complete);
            Assert.IsNull(await fixture.Checkpoints.GetCheckpointAsync<ChangeFeedPosition>(
                NoSqlResumeFixture.PositionScope));
        }
        finally
        {
            await guard.CancelAsync();
        }
    }

    [TestMethod]
    public async Task GremlinExportPropagatesCancellationToKeyAuthentication()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor() with { Api = "Gremlin" };
        var cloud = CloudEnvironment.For(descriptor.CloudName);
        var target = new LtrTarget(
            LtrApi.Gremlin, descriptor.AccountName, descriptor.AccountResourceId,
            new Uri($"https://{descriptor.AccountName}.{cloud.GremlinSuffix}/"),
            descriptor.DatabaseName, descriptor.Resources,
            descriptor.StorageBlobEndpoint, null, descriptor.StorageContainer, null);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await using var store = BackupCheckpointStore.Create(root, Resume(), descriptor, logger);
            var service = new GremlinExportService(
                new CosmosMetadataService(null, logger),
                new RequestChargeThrottle(1000, logger), Resume(), logger);
            var credential = new CancelledGremlinCredential(cancellation.Token);

            await Assert.ThrowsAsync<OperationCanceledException>(() => service.ExportAsync(
                target, LtrOptions.Parse(["export", "--api", "Gremlin"]), cloud, credential,
                store.OperationRoot, store, cancellation.Token));
        }
        finally
        {
            Delete(root);
        }
    }

    private sealed class CancelledGremlinCredential(CancellationToken expected) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The export should use asynchronous authentication.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Assert.AreEqual(expected, cancellationToken);
            return ValueTask.FromCanceled<AccessToken>(cancellationToken);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GremlinResumeMatchesUninterruptedExport(bool loseCursor)
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor() with
        {
            Api = "Gremlin",
            SourceCheckpointProfile =
                "Gremlin|schema=2|pageSize=2|maxPageBytes=67108864"
        };
        var rows = new[]
        {
            RawVertex("v1", "person", "p1"),
            RawVertex("v2", "person", "p2"),
            RawVertex("v3", "project", "p3")
        };
        try
        {
            var firstRun = BackupCheckpointStore.Create(
                root, Resume(), descriptor, logger);
            var exporterResume = Resume() with { GremlinPageSize = 2 };
            var exporter = new GremlinPagedExporter(
                new GremlinQueryExecutor(new RequestChargeThrottle(10_000, logger), logger),
                logger,
                exporterResume);
            try
            {
                await exporter.ExportAsync(
                    "db",
                    "graph",
                    "vertices",
                    firstRun.OperationRoot,
                    (skip, count) =>
                    {
                        if (skip != 0)
                        {
                            throw new IOException("simulated process interruption");
                        }
                        return Task.FromResult(new GremlinQueryPage(
                            rows.Skip(skip).Take(count).ToArray(), 1));
                    },
                    row => GremlinRecoveryFormat.NormalizeVertex(row, "pk"),
                    checkpoints: firstRun);
                Assert.Fail("The simulated interruption was not raised.");
            }
            catch (IOException)
            {
            }
            if (loseCursor)
            {
                await firstRun.ResetAsync("gremlin:db:graph:vertices", ".unused/");
            }
            await firstRun.DisposeAsync();

            await using var resumedRun = BackupCheckpointStore.Create(
                root, Resume(), descriptor, logger, firstRun.StartedUtc);
            var offsets = new List<int>();
            var result = await exporter.ExportAsync(
                "db",
                "graph",
                "vertices",
                resumedRun.OperationRoot,
                (skip, count) =>
                {
                    offsets.Add(skip);
                    return Task.FromResult(new GremlinQueryPage(
                        rows.Skip(skip).Take(count).ToArray(), 1));
                },
                row => GremlinRecoveryFormat.NormalizeVertex(row, "pk"),
                checkpoints: resumedRun);

            CollectionAssert.AreEqual(loseCursor ? new[] { 0, 2 } : new[] { 2 }, offsets);
            Assert.HasCount(2, result.Files);
            Assert.AreEqual(3L, result.ItemCount);
            Assert.AreEqual(2L, result.LabelCounts["person"]);
            Assert.AreEqual(1L, result.LabelCounts["project"]);
            var full = await exporter.ExportAsync(
                "db", "graph", "vertices", Path.Combine(root, "uninterrupted"),
                (skip, count) => Task.FromResult(new GremlinQueryPage(
                    rows.Skip(skip).Take(count).ToArray(), 1)),
                row => GremlinRecoveryFormat.NormalizeVertex(row, "pk"));
            for (var index = 0; index < full.Files.Length; index++)
            {
                CollectionAssert.AreEqual(
                    await GzipJsonLines.ReadAsync(full.Files[index].LocalPath),
                    await GzipJsonLines.ReadAsync(result.Files[index].LocalPath));
            }
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    public async Task ExpiredCheckpointIsDeletedOnlyWhenUnlockedAndIdentityMatches()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor();
        var resume = Resume();
        var now = DateTimeOffset.Parse("2026-12-20T00:00:00Z");
        var started = now.AddDays(-8);
        try
        {
            var checkpoint = new RecoverySetOperationCheckpoint(
                1,
                descriptor.BackupId,
                descriptor.Fingerprint,
                descriptor.AccountName,
                descriptor.Api,
                started.ToString("O"));
            await using (var active = BackupCheckpointStore.Create(
                root, resume, descriptor, logger, started))
            {
                var activeRoot = active.OperationRoot;
                Assert.IsFalse(BackupCheckpointStore.TryDeleteExpiredIfUnlocked(
                    root, resume, checkpoint, now, logger));
                Assert.IsTrue(Directory.Exists(activeRoot));
            }

            var operationRoot = Path.Combine(
                root,
                resume.StateDirectory,
                descriptor.Api,
                descriptor.AccountName,
                descriptor.BackupId);
            Assert.IsTrue(BackupCheckpointStore.TryDeleteExpiredIfUnlocked(
                root, resume, checkpoint, now, logger));
            Assert.IsFalse(Directory.Exists(operationRoot));
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    public async Task FreshOrMismatchedCheckpointIsRetained()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor();
        var resume = Resume();
        var now = DateTimeOffset.Parse("2026-12-20T00:00:00Z");
        try
        {
            var started = now.AddDays(-3);
            await using (var store = BackupCheckpointStore.Create(
                root, resume, descriptor, logger, started))
            {
            }
            var operationRoot = StoreOperationRoot(root, resume, descriptor);
            var fresh = new RecoverySetOperationCheckpoint(
                1,
                descriptor.BackupId,
                descriptor.Fingerprint,
                descriptor.AccountName,
                descriptor.Api,
                started.ToString("O"));
            Assert.IsFalse(BackupCheckpointStore.TryDeleteExpiredIfUnlocked(
                root, resume, fresh, now, logger));
            Assert.IsTrue(Directory.Exists(operationRoot));

            var mismatched = fresh with { Fingerprint = new string('b', 64) };
            Assert.IsFalse(BackupCheckpointStore.TryDeleteExpiredIfUnlocked(
                root, resume, mismatched, now.AddDays(30), logger));
            Assert.IsTrue(Directory.Exists(operationRoot));
        }
        finally
        {
            Delete(root);
        }

        static string StoreOperationRoot(
            string root,
            LtrResumeSettings resume,
            BackupOperationDescriptor descriptor) =>
            Path.Combine(
                root,
                resume.StateDirectory,
                descriptor.Api,
                descriptor.AccountName,
                descriptor.BackupId);
    }

    [TestMethod]
    public async Task ExpiredLocalCheckpointIsResetWhenBlobOperationWasRecreated()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor();
        var resume = Resume();
        var oldStarted = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        var newStarted = oldStarted.AddDays(8);
        try
        {
            string oldFile;
            await using (var store = BackupCheckpointStore.Create(
                root, resume, descriptor, logger, oldStarted))
            {
                oldFile = Path.Combine(store.OperationRoot, "old.data");
                await File.WriteAllTextAsync(oldFile, "old");
            }

            await using var reset = BackupCheckpointStore.Create(
                root, resume, descriptor, logger, newStarted);

            Assert.AreEqual(newStarted, reset.StartedUtc);
            Assert.IsFalse(File.Exists(oldFile));
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    public async Task FreshLocalCheckpointRejectsADifferentBlobStartTime()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor();
        var started = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        try
        {
            await using (var store = BackupCheckpointStore.Create(
                root, Resume(), descriptor, logger, started))
            {
            }

            Assert.Throws<InvalidOperationException>(() =>
                BackupCheckpointStore.Create(
                    root, Resume(), descriptor, logger, started.AddDays(6)));
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    public void BlockPlanIsStableContentBoundedAndWithinAzureLimits()
    {
        var first = ResumableBlobUploader.CreatePlan(
            new string('a', 64), 70 * 1024L * 1024, 8);
        var same = ResumableBlobUploader.CreatePlan(
            new string('a', 64), 70 * 1024L * 1024, 8);
        var changed = ResumableBlobUploader.CreatePlan(
            new string('b', 64), 70 * 1024L * 1024, 8);

        Assert.AreEqual(8 * 1024L * 1024, first.BlockSize);
        Assert.AreEqual(9, first.BlockCount);
        Assert.HasCount(first.BlockCount, first.BlockIds);
        CollectionAssert.AreEqual(first.BlockIds, same.BlockIds);
        Assert.AreNotEqual(first.BlockIds[0], changed.BlockIds[0]);
        Assert.IsTrue(first.BlockIds.All(id => id.Length == 44));
    }

    [TestMethod]
    public void ChangingPagePolicyChangesOperationFingerprint()
    {
        var original = Descriptor();
        var changed = original with
        {
            SourceCheckpointProfile =
                "NoSql|pageSize=250|maxPageBytes=33554432"
        };

        Assert.AreNotEqual(original.Fingerprint, changed.Fingerprint);
        var changedMode = original with
        {
            SourceCheckpointProfile =
                "NoSql|changeFeedMode=AllVersionsAndDeletes|" +
                "pageSize=500|maxPageBytes=67108864"
        };
        Assert.AreNotEqual(original.Fingerprint, changedMode.Fingerprint);

        var gremlin = original with
        {
            Api = "Gremlin",
            SourceCheckpointProfile =
                "Gremlin|schema=2|pageSize=250|maxPageBytes=33554432"
        };
        var changedGremlin = gremlin with
        {
            SourceCheckpointProfile =
                "Gremlin|schema=2|pageSize=500|maxPageBytes=33554432"
        };
        Assert.AreNotEqual(gremlin.Fingerprint, changedGremlin.Fingerprint);
    }

    [TestMethod]
    public void JsonLineChunksRespectByteTargetWithoutSplittingRecords()
    {
        var lines = new[] { "aaa", "bbbb", "ccccc" };
        var target = Encoding.UTF8.GetByteCount(
            "aaa" + Environment.NewLine + "bbbb" + Environment.NewLine);

        var chunks = JsonLinePageChunker.Chunk(lines, target);

        Assert.HasCount(2, chunks);
        CollectionAssert.AreEqual(lines[..2], chunks[0].Lines);
        CollectionAssert.AreEqual(lines[2..], chunks[1].Lines);
        Assert.IsTrue(chunks.All(chunk => chunk.UncompressedBytes <= target));

        var oversized = JsonLinePageChunker.Chunk(["a-long-single-record"], 1);
        Assert.HasCount(1, oversized);
        CollectionAssert.AreEqual(new[] { "a-long-single-record" }, oversized[0].Lines);
        Assert.IsGreaterThan(1, oversized[0].UncompressedBytes);
    }

    [TestMethod]
    public async Task ConcatenatedGzipMembersReadAsOneCheckpointedFile()
    {
        var root = TestRoot();
        try
        {
            Directory.CreateDirectory(root);
            var first = Path.Combine(root, "page-1.gz");
            var second = Path.Combine(root, "page-2.gz");
            var final = Path.Combine(root, "part.gz");
            await GzipJsonLines.WriteAtomicallyAsync(first, ["{\"id\":\"a\"}"]);
            await GzipJsonLines.WriteAtomicallyAsync(second, ["{\"id\":\"b\"}"]);

            await GzipJsonLines.ConcatenateAsync(final, [first, second]);
            var lines = await GzipJsonLines.ReadAsync(final);

            CollectionAssert.AreEqual(
                new[] { "{\"id\":\"a\"}", "{\"id\":\"b\"}" }, lines);
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    [DataRow(null, NoSqlChangeFeedMode.AllVersionsAndDeletes)]
    [DataRow("AllVersionsAndDeletes", NoSqlChangeFeedMode.AllVersionsAndDeletes)]
    [DataRow("LatestVersion", NoSqlChangeFeedMode.LatestVersion)]
    public void UnifiedConfigurationContainsBackupAndRestoreResumeSettings(
        string? changeFeedMode,
        NoSqlChangeFeedMode expectedChangeFeedMode)
    {
        var root = TestRoot();
        try
        {
            var path = Path.Combine(root, "config.json");
            Directory.CreateDirectory(root);
            var changeFeedModeSetting = changeFeedMode is null
                ? string.Empty
                : $"\"noSqlChangeFeedMode\":\"{changeFeedMode}\",";
            File.WriteAllText(
                path,
                $$"""
                {
                  "cloudName":"AzureChinaCloud",
                  "storage":{
                    "blobEndpoint":"https://archive.blob.core.chinacloudapi.cn/",
                    "containers":["backups"]
                  },
                  "logging":{
                    "localEnabled":true,
                    "localDirectory":".audit/local",
                    "localRetentionDays":45,
                    "blobEnabled":true,
                    "blobContainer":"audit",
                    "blobPrefix":"cosmos-ltr/audit",
                    "blobFlushIntervalSeconds":10,
                    "blobBatchSize":128
                  },
                  "backup":{
                    "managedIdentityClientId":"00000000-0000-0000-0000-000000000001",
                    "workingDirectory":"/mnt/cosmos-ltr",
                    {{changeFeedModeSetting}}
                    "resume":{
                      "enabled":true,
                      "stateDirectory":".resume/backups",
                      "transferBlockSizeMiB":64,
                      "leaseDurationSeconds":45,
                      "staleOperationRetentionDays":14,
                      "noSqlPageSize":250,
                      "noSqlMaxPageBytesMiB":32,
                      "gremlinPageSize":300,
                      "gremlinMaxPageBytesMiB":48
                    }
                  },
                  "restore":{
                    "managedIdentityClientId":null,
                    "workingDirectory":"/mnt/cosmos-ltr/restore",
                    "writeMode":"CreateOnly",
                    "maxRuPerSecond":125,
                    "resume":{
                      "enabled":true,
                      "stateDirectory":".resume/restore",
                      "transferBlockSizeMiB":16,
                      "leaseDurationSeconds":30,
                      "writeConcurrency":8
                    },
                    "source":{
                      "blobEndpoint":"https://archive.blob.core.chinacloudapi.cn/",
                      "container":"backups",
                      "account":"sourceaccount",
                      "month":"2026-11"
                    },
                    "target":{
                      "accountResourceId":"/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.DocumentDB/databaseAccounts/targetaccount",
                      "database":"targetdb",
                      "containers":{"source":"target"}
                    }
                  }
                }
                """);

            var config = LtrConfiguration.Load(path);
            Assert.IsTrue(config.Logging!.LocalEnabled);
            Assert.AreEqual(".audit/local", config.Logging.LocalDirectory);
            Assert.AreEqual(45, config.Logging.LocalRetentionDays);
            Assert.IsTrue(config.Logging.BlobEnabled);
            Assert.AreEqual("audit", config.Logging.BlobContainer);
            Assert.AreEqual(10, config.Logging.BlobFlushIntervalSeconds);
            Assert.AreEqual(128, config.Logging.BlobBatchSize);
            Assert.IsTrue(config.Backup!.Resume!.Enabled);
            Assert.AreEqual(64, config.Backup.Resume.TransferBlockSizeMiB);
            Assert.AreEqual(45, config.Backup.Resume.LeaseDurationSeconds);
            Assert.AreEqual(14, config.Backup.Resume.StaleOperationRetentionDays);
            Assert.AreEqual(250, config.Backup.Resume.NoSqlPageSize);
            Assert.AreEqual(32, config.Backup.Resume.NoSqlMaxPageBytesMiB);
            Assert.AreEqual(300, config.Backup.Resume.GremlinPageSize);
            Assert.AreEqual(48, config.Backup.Resume.GremlinMaxPageBytesMiB);
            Assert.AreEqual(
                expectedChangeFeedMode,
                config.Backup.NoSqlChangeFeedMode);
            var restore = RestoreConfiguration.Load(path);
            Assert.AreEqual(RestoreWriteMode.CreateOnly, restore.WriteMode);
            Assert.AreEqual(16, restore.Resume!.TransferBlockSizeMiB);
            Assert.AreEqual(16 * 1024 * 1024, restore.Resume.TransferBlockSizeBytes);
            Assert.AreEqual(8, restore.Resume.WriteConcurrency);
            Assert.AreEqual(".resume/restore", restore.Resume.StateDirectory);
        }
        finally
        {
            Delete(root);
        }
    }

    [TestMethod]
    public void UnifiedConfigurationRejectsUnsafeResumePathsAndBlockSizes()
    {
        var unsafePath = new LtrResumeSettings(StateDirectory: "../state");
        Assert.Throws<ArgumentException>(() => unsafePath.Validate("Backup"));
        var excessiveBlock = new LtrResumeSettings(TransferBlockSizeMiB: 257);
        Assert.Throws<ArgumentException>(() => excessiveBlock.Validate("Backup"));
        var invalidLease = new LtrResumeSettings(LeaseDurationSeconds: 61);
        Assert.Throws<ArgumentException>(() => invalidLease.Validate("Backup"));
        var immediateExpiry = new LtrResumeSettings(StaleOperationRetentionDays: 0);
        Assert.Throws<ArgumentException>(() => immediateExpiry.Validate("Backup"));
        var excessiveExpiry = new LtrResumeSettings(StaleOperationRetentionDays: 366);
        Assert.Throws<ArgumentException>(() => excessiveExpiry.Validate("Backup"));
        var invalidPageSize = new LtrResumeSettings(NoSqlPageSize: 1_001);
        Assert.Throws<ArgumentException>(() => invalidPageSize.Validate("Backup"));
        var invalidPageBytes = new LtrResumeSettings(NoSqlMaxPageBytesMiB: 1_025);
        Assert.Throws<ArgumentException>(() => invalidPageBytes.Validate("Backup"));
        var invalidGremlinPageSize = new LtrResumeSettings(GremlinPageSize: 1_001);
        Assert.Throws<ArgumentException>(() => invalidGremlinPageSize.Validate("Backup"));
        var invalidGremlinPageBytes =
            new LtrResumeSettings(GremlinMaxPageBytesMiB: 1_025);
        Assert.Throws<ArgumentException>(
            () => invalidGremlinPageBytes.Validate("Backup"));
        var invalidWriteConcurrency = new LtrResumeSettings(WriteConcurrency: 65);
        Assert.Throws<ArgumentException>(
            () => invalidWriteConcurrency.Validate("Restore"));
        var defaults = new LtrResumeSettings();
        Assert.AreEqual(500, defaults.NoSqlPageSize);
        Assert.AreEqual(64, defaults.NoSqlMaxPageBytesMiB);
        Assert.AreEqual(500, defaults.GremlinPageSize);
        Assert.AreEqual(64, defaults.GremlinMaxPageBytesMiB);
        Assert.AreEqual(4, defaults.WriteConcurrency);
        Assert.AreEqual(7, defaults.StaleOperationRetentionDays);
        Assert.AreEqual(
            NoSqlChangeFeedMode.AllVersionsAndDeletes,
            new LtrBackupSettings().NoSqlChangeFeedMode);
    }

    private static ResponseMessage ChangeFeedResponse(
        HttpStatusCode status, string continuation, string documents = """[{"id":"a"}]""")
    {
        var response = new ResponseMessage(status);
        response.Headers.Add("x-ms-continuation", continuation);
        if (status == HttpStatusCode.OK)
        {
            response.Headers.Add("x-ms-request-charge", "1");
            response.Content = new MemoryStream(
                Encoding.UTF8.GetBytes($$"""{"Documents":{{documents}}}"""),
                writable: false);
        }
        return response;
    }

    private sealed class TestChangeFeedIterator(
        Func<CancellationToken, Task<ResponseMessage>> readNext) : FeedIterator
    {
        public override bool HasMoreResults => true;

        public override Task<ResponseMessage> ReadNextAsync(
            CancellationToken cancellationToken = default) => readNext(cancellationToken);
    }

    private sealed class CollectionTestClock : FakeTimeProvider
    {
        private readonly TaskCompletionSource bothPollDelaysScheduled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int timerCount;

        public Task BothPollDelaysScheduled => bothPollDelaysScheduled.Task;

        public override ITimer CreateTimer(
            TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (Interlocked.Increment(ref timerCount) == 2)
            {
                bothPollDelaysScheduled.SetResult();
            }
            return timer;
        }
    }

    private sealed class NoSqlResumeFixture : IAsyncDisposable
    {
        public const string StartScope = "nosql:changefeed-start:db:items:00001";
        public const string BindingScope = "nosql:changefeed-binding:db:items:00001";
        public const string CatchUpScope = "nosql:changefeed:db:items:00001";
        public const string PositionScope = "nosql:changefeed-position:db:items:00001";
        public const string PagePrefix = ".pages/changefeed/db/items/range-00001/";
        public const string OriginalStart = "original-start-do-not-log";
        private readonly string root = TestRoot();
        private readonly Serilog.Core.Logger logger;
        public RecordingLogSink Events { get; } = new();
        public BackupCheckpointStore Checkpoints { get; }
        public NoSqlExportService Exporter { get; }
        public ChangeFeedCursor Cursor => new(0, "range-json", OriginalStart, 0);

        public NoSqlResumeFixture(
            NoSqlChangeFeedMode mode = NoSqlChangeFeedMode.LatestVersion,
            TimeProvider? timeProvider = null)
        {
            logger = new LoggerConfiguration().MinimumLevel.Debug()
                .WriteTo.Sink(Events).CreateLogger();
            var descriptor = Descriptor();
            if (mode == NoSqlChangeFeedMode.AllVersionsAndDeletes)
            {
                descriptor = descriptor with
                {
                    SourceCheckpointProfile =
                        "NoSql|changeFeedMode=AllVersionsAndDeletes|" +
                        "pageSize=500|maxPageBytes=67108864"
                };
            }
            Checkpoints = BackupCheckpointStore.Create(root, Resume(), descriptor, logger);
            Exporter = new NoSqlExportService(
                new RequestChargeThrottle(10_000, logger, timeProvider),
                new CosmosMetadataService(null, logger), Resume(),
                mode, logger, timeProvider);
        }

        public static NoSqlChangeFeedStartCheckpoint Start(int pages = 0) =>
            new(2, 500, 64L * 1024 * 1024, "LatestVersion",
                "range-json", OriginalStart, pages, pages, 0, true);

        public Task<NoSqlChangeFeedStartCheckpoint?> ReadStartAsync() =>
            Exporter.ReadChangeFeedStartCheckpointAsync(
                Checkpoints, "db", "items", 0, "range-json");

        public Task<ChangeFeedCursor> CaptureStartAsync(
            Func<string?, FeedIterator> createIterator,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Exporter.CaptureChangeFeedStartAsync(
                Checkpoints, "db", "items", 0, "range-json", timeout, createIterator, cancellationToken);

        public async Task BindAsync(NoSqlChangeFeedStartCheckpoint start, int index = 0)
        {
            await Checkpoints.SetCheckpointAsync($"nosql:changefeed-start:db:items:{index + 1:D5}", start);
            Assert.IsNotNull(await Exporter.ReadChangeFeedStartCheckpointAsync(
                Checkpoints, "db", "items", index, start.FeedRangeJson));
            Assert.IsNotNull(await Checkpoints.GetCheckpointAsync<NoSqlChangeFeedBindingCheckpoint>(
                $"nosql:changefeed-binding:db:items:{index + 1:D5}"));
        }

        public Task<(FeedRangeExportResult[] Ranges, ChangeFeedCatchUpResult[] Deltas)> CollectDuringScanAsync(
            IReadOnlyList<ChangeFeedCursor> cursors,
            Func<int, bool, CancellationToken, Task<FeedRangeExportResult>> scan,
            Func<int, string, FeedIterator> createIterator,
            CancellationToken cancellationToken) =>
            Exporter.ExportWhileCollectingChangeFeedAsync(
                Checkpoints, "db", "items", cursors, 1, TimeSpan.FromSeconds(3),
                (index, _, reuse, token) => scan(index, reuse, token), createIterator, cancellationToken);

        public async Task<FeedRangeExportResult> ScanResultAsync(int index) =>
            new(index == 0 ? Cursor.FeedRangeJson : "second-range",
                await WriteFileAsync($"data/db/items/part-{index + 1:D5}.json.gz", """{"id":"base"}"""));

        public async Task<LocalRecoveryFile> WriteFileAsync(string relativePath, params string[] lines)
        {
            await GzipJsonLines.WriteAtomicallyAsync(
                Local(Checkpoints.OperationRoot, relativePath), lines);
            var file = await FileIntegrity.CreateRecordAsync(
                relativePath, Checkpoints.OperationRoot, lines.LongLength, 0);
            await Checkpoints.RecordFileAsync(file);
            return file;
        }

        public async Task AddDependentProgressAsync(string kind)
        {
            switch (kind)
            {
                case "data-cursor":
                    await Checkpoints.SetCheckpointAsync(
                        "nosql:data:db:items:00001",
                        new NoSqlPageCheckpoint(
                            2, "range-json", 500, 64L * 1024 * 1024, null, 0, 0, 0, true));
                    break;
                case "data-page":
                    await WriteFileAsync(
                        ".pages/data/db/items/range-00001/page-00000001.json.gz", """{"id":"a"}""");
                    break;
                case "data-file":
                    await WriteFileAsync("data/db/items/part-00001.json.gz", """{"id":"a"}""");
                    break;
                case "catch-up":
                    await Checkpoints.SetCheckpointAsync(
                        CatchUpScope,
                        new NoSqlChangeFeedCheckpoint(
                            2, 500, 64L * 1024 * 1024, "LatestVersion",
                            OriginalStart, OriginalStart, 0, 0, 0, false));
                    break;
                case "position":
                    await Checkpoints.SetCheckpointAsync(
                        PositionScope,
                        new ChangeFeedPosition(
                            "db", "items", "range-json", OriginalStart, "end", 0, 0));
                    break;
                case "delta-file":
                    await WriteFileAsync("changefeed/db/items/delta-00001.json.gz", """{"id":"a"}""");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Checkpoints.DisposeAsync();
            logger.Dispose();
            Delete(root);
        }
    }

    private static BackupOperationDescriptor Descriptor() =>
        new(
            1,
            "cosmos-sourceaccount-2026-11",
            "2026-11",
            "NoSql",
            "sourceaccount",
            "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.DocumentDB/databaseAccounts/sourceaccount",
            new Uri("https://sourceaccount.documents.azure.cn/"),
            "db",
            ["items"],
            new Uri("https://archive.blob.core.chinacloudapi.cn/"),
            "backups",
            "AzureChinaCloud",
            "NoSql|pageSize=500|maxPageBytes=67108864");

    private static LtrResumeSettings Resume() => new(
        Enabled: true,
        StateDirectory: ".ltr-resume",
        TransferBlockSizeMiB: 8,
        LeaseDurationSeconds: 30);

    private static JsonElement RawVertex(string id, string label, string partition)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            id,
            label,
            type = "vertex",
            _partition = partition,
            properties = new { pk = new[] { new { value = partition } } }
        }));
        return document.RootElement.Clone();
    }

    private static string Local(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string TestRoot() => Path.Combine(
        Path.GetTempPath(), $"backup-resume-tests-{Guid.NewGuid():N}");

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
