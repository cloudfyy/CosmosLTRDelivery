using System.Globalization;
using Azure.Core;
using CosmosLab.Common;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace CosmosLab.LTRTool;

public static class LtrLogging
{
    public static LtrLoggingSession Create(
        string operation,
        string cloudName,
        string logLevel,
        string workingDirectory,
        LtrLoggingSettings? settings,
        Uri? blobEndpoint,
        TokenCredential? credential)
    {
        var effective = settings ?? new LtrLoggingSettings();
        effective.Validate();
        if (effective.BlobEnabled &&
            (blobEndpoint is null || credential is null))
        {
            throw new ArgumentException(
                "Blob audit logging requires a Storage Blob endpoint and managed identity credential.");
        }
        var minimumLevel = ParseLevel(logLevel);
        var startedUtc = DateTimeOffset.UtcNow;
        var runId = $"{startedUtc:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}";
        var fileName = $"ltr-{operation}-{runId}.jsonl";
        LocalAuditLogSink? localSink = null;
        BlobAuditLogSink? blobSink = null;
        if (effective.LocalEnabled)
        {
            localSink = new LocalAuditLogSink(
                Path.GetFullPath(workingDirectory),
                effective.LocalDirectory,
                fileName,
                effective.LocalRetentionDays,
                startedUtc);
        }
        if (effective.BlobEnabled)
        {
            var blobName = string.Join(
                '/',
                effective.BlobPrefix.TrimEnd('/'),
                cloudName,
                startedUtc.Year.ToString("0000", CultureInfo.InvariantCulture),
                startedUtc.Month.ToString("00", CultureInfo.InvariantCulture),
                startedUtc.Day.ToString("00", CultureInfo.InvariantCulture),
                operation,
                fileName);
            blobSink = new BlobAuditLogSink(
                blobEndpoint!,
                credential!,
                effective.BlobContainer!,
                blobName,
                runId,
                cloudName,
                operation,
                effective.BlobFlushIntervalSeconds,
                effective.BlobBatchSize);
        }
        var configuration = new LoggerConfiguration()
            .MinimumLevel.Is(minimumLevel)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("application", "LTRTool")
            .Enrich.WithProperty("cloud", cloudName)
            .Enrich.WithProperty("operation", operation)
            .Enrich.WithProperty("runId", runId)
            .WriteTo.Console(new CompactJsonFormatter());
        if (localSink is not null)
        {
            configuration.WriteTo.Sink(localSink);
        }
        if (blobSink is not null)
        {
            configuration.WriteTo.Sink(blobSink);
        }
        return new LtrLoggingSession(
            configuration.CreateLogger(),
            runId,
            localSink,
            blobSink);
    }

    private static LogEventLevel ParseLevel(string logLevel)
    {
        if (!Enum.TryParse<LogEventLevel>(
                logLevel, ignoreCase: true, out var minimumLevel))
        {
            throw new ArgumentException(
                "--log-level must be Verbose, Debug, Information, Warning, Error, or Fatal.");
        }
        return minimumLevel;
    }
}
