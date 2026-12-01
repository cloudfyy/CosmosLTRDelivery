using System.Text.Json;
using CosmosLab.Common;
using Serilog;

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
            await GzipJsonLines.WriteAtomicallyAsync(
                Local(operationRoot, relative), ["{\"id\":\"a\"}"]);
            var file = await FileIntegrity.CreateRecordAsync(relative, operationRoot, 1, 2.5);
            await checkpoint.RecordFileAndCheckpointAsync(
                file,
                "nosql:data:db:items:00001",
                new NoSqlPageCheckpoint(
                    1, "range-json", "continuation-1", 1, 1, 2.5, false));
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
                Assert.AreEqual(1L, cursor.ItemCount);
                Assert.AreEqual(1, cursor.NextPage);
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
    public async Task GremlinResumeSkipsVerifiedPartsAfterProcessRestart()
    {
        var root = TestRoot();
        using var logger = new LoggerConfiguration().CreateLogger();
        var descriptor = Descriptor() with { Api = "Gremlin" };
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
            var exporter = new GremlinPagedExporter(
                new GremlinQueryExecutor(new RequestChargeThrottle(10_000), logger), logger);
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
                    pageSize: 2,
                    firstRun);
                Assert.Fail("The simulated interruption was not raised.");
            }
            catch (IOException)
            {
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
                pageSize: 2,
                resumedRun);

            CollectionAssert.AreEqual(new[] { 2 }, offsets);
            Assert.HasCount(2, result.Files);
            Assert.AreEqual(3L, result.ItemCount);
            Assert.AreEqual(2L, result.LabelCounts["person"]);
            Assert.AreEqual(1L, result.LabelCounts["project"]);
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
    public void UnifiedConfigurationContainsBackupAndRestoreResumeSettings()
    {
        var root = TestRoot();
        try
        {
            var path = Path.Combine(root, "config.json");
            Directory.CreateDirectory(root);
            File.WriteAllText(
                path,
                """
                {
                  "cloudName":"AzureChinaCloud",
                  "storage":{
                    "blobEndpoint":"https://archive.blob.core.chinacloudapi.cn/",
                    "containers":["backups"]
                  },
                  "backup":{
                    "managedIdentityClientId":"00000000-0000-0000-0000-000000000001",
                    "workingDirectory":"/mnt/cosmos-ltr",
                    "resume":{
                      "enabled":true,
                      "stateDirectory":".resume/backups",
                      "transferBlockSizeMiB":64,
                      "leaseDurationSeconds":45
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
                      "leaseDurationSeconds":30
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
            Assert.IsTrue(config.Backup!.Resume!.Enabled);
            Assert.AreEqual(64, config.Backup.Resume.TransferBlockSizeMiB);
            Assert.AreEqual(45, config.Backup.Resume.LeaseDurationSeconds);
            var restore = RestoreConfiguration.Load(path);
            Assert.AreEqual(RestoreWriteMode.CreateOnly, restore.WriteMode);
            Assert.AreEqual(16, restore.Resume!.TransferBlockSizeMiB);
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
            "AzureChinaCloud");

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
