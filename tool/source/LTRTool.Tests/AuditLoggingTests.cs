using System.Text;
using System.Text.Json;
using CosmosLab.Common;
using Serilog;
using Serilog.Context;

namespace CosmosLab.LTRTool.Tests;

[TestClass]
[DoNotParallelize]
public sealed class AuditLoggingTests
{
    [TestMethod]
    public async Task LocalAuditLogRetainsDebugEventsAndDeletesExpiredFiles()
    {
        var root = Path.Combine(
            Path.GetTempPath(), $"ltr-audit-tests-{Guid.NewGuid():N}");
        try
        {
            var expiredDirectory = Path.Combine(root, ".ltr-logs");
            Directory.CreateDirectory(expiredDirectory);
            var expiredFile = Path.Combine(expiredDirectory, "ltr-expired.jsonl");
            await File.WriteAllTextAsync(expiredFile, "expired");
            File.SetLastWriteTimeUtc(expiredFile, DateTime.UtcNow.AddDays(-2));
            var session = LtrLogging.Create(
                "backup",
                "AzureChinaCloud",
                "Debug",
                root,
                new LtrLoggingSettings(
                    LocalRetentionDays: 1,
                    BlobEnabled: false),
                blobEndpoint: null,
                credential: null);
            session.Logger.Debug("Audit detail {Sequence}", 7);
            session.Logger.Information("Audit information");
            await session.DisposeAsync();

            Assert.IsFalse(File.Exists(expiredFile));
            Assert.IsNotNull(session.LocalLogPath);
            var lines = await File.ReadAllLinesAsync(session.LocalLogPath);
            Assert.HasCount(2, lines);
            using var first = JsonDocument.Parse(lines[0]);
            Assert.AreEqual(
                7,
                first.RootElement.GetProperty("Sequence").GetInt32());
            Assert.IsTrue(lines[0].Contains("\"@l\":\"Debug\"", StringComparison.Ordinal));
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
    public async Task LocalAuditLogDeduplicatesCaseOnlyPropertyNames()
    {
        var root = Path.Combine(
            Path.GetTempPath(), $"ltr-audit-case-tests-{Guid.NewGuid():N}");
        try
        {
            var session = LtrLogging.Create(
                "backup",
                "AzureChinaCloud",
                "Information",
                root,
                new LtrLoggingSettings(BlobEnabled: false),
                blobEndpoint: null,
                credential: null);
            using (LogContext.PushProperty("backupId", "backup-1"))
            {
                session.Logger.Information(
                    "Backup {BackupId}", "backup-1");
            }
            await session.DisposeAsync();

            var lines = await File.ReadAllLinesAsync(session.LocalLogPath!);
            Assert.HasCount(1, lines);
            using var document = JsonDocument.Parse(lines[0]);
            var duplicates = document.RootElement.EnumerateObject()
                .GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .ToArray();
            Assert.HasCount(0, duplicates);
            Assert.AreEqual(
                "backup-1",
                document.RootElement.GetProperty("backupId").GetString());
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
    public async Task BlobAuditSinkPreservesEventOrderAndFlushesOnComplete()
    {
        var appender = new RecordingBlobAuditAppender();
        var sink = new BlobAuditLogSink(
            appender,
            "cosmos-ltr/audit/run.jsonl",
            flushIntervalSeconds: 60,
            batchSize: 2);
        using (var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger())
        {
            logger.Debug("First {Sequence}", 1);
            logger.Information("Second {Sequence}", 2);
        }

        await sink.CompleteAsync();

        Assert.HasCount(1, appender.Payloads);
        var lines = Encoding.UTF8.GetString(appender.Payloads[0])
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.HasCount(2, lines);
        using var first = JsonDocument.Parse(lines[0]);
        using var second = JsonDocument.Parse(lines[1]);
        Assert.AreEqual(1, first.RootElement.GetProperty("Sequence").GetInt32());
        Assert.AreEqual(2, second.RootElement.GetProperty("Sequence").GetInt32());
        Assert.IsTrue(appender.Completed);
    }

    [TestMethod]
    public async Task BlobAuditSinkSurfacesUploadFailureDuringFlush()
    {
        var sink = new BlobAuditLogSink(
            new FailingBlobAuditAppender(),
            "cosmos-ltr/audit/run.jsonl",
            flushIntervalSeconds: 1,
            batchSize: 1);
        using (var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger())
        {
            logger.Information("Flush must fail");
        }

        await Assert.ThrowsAsync<IOException>(
            () => sink.CompleteAsync());
    }

    [TestMethod]
    public async Task BlobAuditSinkSurfacesSealFailureDuringFlush()
    {
        var sink = new BlobAuditLogSink(
            new SealFailingBlobAuditAppender(),
            "cosmos-ltr/audit/run.jsonl",
            flushIntervalSeconds: 1,
            batchSize: 1);
        using (var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger())
        {
            logger.Information("Seal must fail");
        }

        await Assert.ThrowsAsync<IOException>(
            () => sink.CompleteAsync());
    }

    [TestMethod]
    public void CommandLineLoggingDefaultsToVerboseLevel()
    {
        var original = Environment.GetEnvironmentVariable("COSMOS_LTR_LOG_LEVEL");
        try
        {
            Environment.SetEnvironmentVariable("COSMOS_LTR_LOG_LEVEL", null);
            var export = LtrOptions.Parse(["export"]);
            var restore = RestoreOptions.Parse(
                ["restore", "--config", "restore.json"]);

            Assert.AreEqual("Verbose", export.LogLevel);
            Assert.AreEqual("Verbose", restore.LogLevel);
            Environment.SetEnvironmentVariable(
                "COSMOS_LTR_LOG_LEVEL", "Warning");
            Assert.AreEqual(
                "Warning", LtrOptions.Parse(["export"]).LogLevel);
            Assert.AreEqual(
                "Warning",
                RestoreOptions.Parse(
                    ["restore", "--config", "restore.json"]).LogLevel);
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "COSMOS_LTR_LOG_LEVEL", original);
        }
    }

    [TestMethod]
    public void LoggingConfigurationRejectsUnsafePathsAndMissingContainer()
    {
        var unsafePath = new LtrLoggingSettings(LocalDirectory: "../logs");
        Assert.Throws<ArgumentException>(() => unsafePath.Validate());
        var missingContainer = new LtrLoggingSettings(BlobEnabled: true);
        Assert.Throws<ArgumentException>(() => missingContainer.Validate());
        var unsafePrefix = new LtrLoggingSettings(BlobPrefix: "/audit");
        Assert.Throws<ArgumentException>(() => unsafePrefix.Validate());
        var excessiveBatch = new LtrLoggingSettings(BlobBatchSize: 1_001);
        Assert.Throws<ArgumentException>(() => excessiveBatch.Validate());
        var invalidRetention = new LtrLoggingSettings(LocalRetentionDays: 0);
        Assert.Throws<ArgumentException>(() => invalidRetention.Validate());
        var invalidFlush = new LtrLoggingSettings(BlobFlushIntervalSeconds: 61);
        Assert.Throws<ArgumentException>(() => invalidFlush.Validate());
    }

    private sealed class RecordingBlobAuditAppender : IBlobAuditAppender
    {
        public List<byte[]> Payloads { get; } = [];

        public Task AppendAsync(
            byte[] payload,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Payloads.Add(payload);
            return Task.CompletedTask;
        }

        public Task CompleteAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Completed = true;
            return Task.CompletedTask;
        }

        public bool Completed { get; private set; }
    }

    private sealed class FailingBlobAuditAppender : IBlobAuditAppender
    {
        public Task AppendAsync(
            byte[] payload,
            CancellationToken cancellationToken) =>
            Task.FromException(new HttpRequestException("simulated Blob outage"));

        public Task CompleteAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SealFailingBlobAuditAppender : IBlobAuditAppender
    {
        public Task AppendAsync(
            byte[] payload,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task CompleteAsync(CancellationToken cancellationToken) =>
            Task.FromException(new HttpRequestException("simulated Blob seal outage"));
    }
}
