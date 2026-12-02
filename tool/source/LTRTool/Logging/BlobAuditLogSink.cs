using System.Security.Cryptography;
using System.Threading.Channels;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Serilog.Core;
using Serilog.Events;

namespace CosmosLab.LTRTool;

internal sealed class BlobAuditLogSink : ILogEventSink
{
    private const int MaximumAppendBlockBytes = 4 * 1024 * 1024;
    private const int QueueCapacity = 10_000;
    private readonly IBlobAuditAppender appender;
    private readonly Channel<byte[]> queue;
    private readonly Task drainTask;
    private readonly int batchSize;
    private readonly TimeSpan flushInterval;
    private Exception? failure;
    private bool completed;

    public BlobAuditLogSink(
        Uri blobEndpoint,
        TokenCredential credential,
        string containerName,
        string blobName,
        string runId,
        string cloudName,
        string operation,
        int flushIntervalSeconds,
        int batchSize)
        : this(
            new BlobServiceClient(
                blobEndpoint,
                credential,
                new BlobClientOptions
                {
                    Retry =
                    {
                        MaxRetries = 5,
                        Delay = TimeSpan.FromSeconds(1),
                        MaxDelay = TimeSpan.FromSeconds(10),
                        Mode = RetryMode.Exponential,
                        NetworkTimeout = TimeSpan.FromSeconds(30)
                    }
                })
                .GetBlobContainerClient(containerName)
                .GetAppendBlobClient(blobName),
            blobName,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ltrlogschema"] = "1",
                ["ltrrunid"] = runId,
                ["ltroperation"] = operation,
                ["ltrcloud"] = cloudName
            },
            flushIntervalSeconds,
            batchSize)
    {
    }

    internal BlobAuditLogSink(
        AppendBlobClient blob,
        string blobName,
        IDictionary<string, string> metadata,
        int flushIntervalSeconds,
        int batchSize)
        : this(
            new AppendBlobAuditAppender(blob, metadata),
            blobName,
            flushIntervalSeconds,
            batchSize)
    {
    }

    internal BlobAuditLogSink(
        IBlobAuditAppender appender,
        string blobName,
        int flushIntervalSeconds,
        int batchSize)
    {
        BlobName = blobName;
        this.appender = appender;
        this.batchSize = batchSize;
        flushInterval = TimeSpan.FromSeconds(flushIntervalSeconds);
        queue = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        drainTask = DrainAsync();
    }

    public string BlobName { get; }

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (Volatile.Read(ref failure) is not null)
        {
            return;
        }
        try
        {
            var bytes = AuditLogEventSerializer.Serialize(logEvent);
            if (bytes.Length > MaximumAppendBlockBytes)
            {
                throw new InvalidDataException(
                    $"A single audit event exceeds the 4 MiB Blob append limit: {bytes.Length} bytes.");
            }
            queue.Writer.WriteAsync(bytes).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref failure, error, null);
        }
    }

    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (!completed)
        {
            completed = true;
            queue.Writer.TryComplete();
        }
        try
        {
            await drainTask.WaitAsync(cancellationToken);
            await appender.CompleteAsync(cancellationToken);
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref failure, error, null);
        }
        if (failure is not null)
        {
            throw new IOException(
                $"Blob audit log sink failed for '{BlobName}'.",
                failure);
        }
    }

    private async Task DrainAsync()
    {
        var batch = new List<byte[]>(batchSize);
        var batchBytes = 0;
        try
        {
            while (true)
            {
                if (batch.Count == 0)
                {
                    if (!await queue.Reader.WaitToReadAsync())
                    {
                        break;
                    }
                    if (queue.Reader.TryRead(out var first))
                    {
                        batch.Add(first);
                        batchBytes = first.Length;
                    }
                }

                var waitForNext = queue.Reader.WaitToReadAsync().AsTask();
                var timeout = Task.Delay(flushInterval);
                var completedTask = await Task.WhenAny(waitForNext, timeout);
                if (completedTask == timeout)
                {
                    await AppendBatchAsync(batch, batchBytes);
                    batch.Clear();
                    batchBytes = 0;
                    continue;
                }
                if (!await waitForNext)
                {
                    await AppendBatchAsync(batch, batchBytes);
                    break;
                }
                while (queue.Reader.TryRead(out var next))
                {
                    if (batchBytes + next.Length > MaximumAppendBlockBytes ||
                        batch.Count >= batchSize)
                    {
                        await AppendBatchAsync(batch, batchBytes);
                        batch.Clear();
                        batchBytes = 0;
                    }
                    batch.Add(next);
                    batchBytes = checked(batchBytes + next.Length);
                }
                if (batchBytes >= MaximumAppendBlockBytes || batch.Count >= batchSize)
                {
                    await AppendBatchAsync(batch, batchBytes);
                    batch.Clear();
                    batchBytes = 0;
                }
            }
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref failure, error, null);
            queue.Writer.TryComplete(error);
        }
    }

    private async Task AppendBatchAsync(
        IReadOnlyList<byte[]> events,
        int byteCount)
    {
        if (events.Count == 0)
        {
            return;
        }
        if (byteCount > MaximumAppendBlockBytes)
        {
            throw new InvalidDataException(
                $"Audit batch exceeds the 4 MiB Blob append limit: {byteCount} bytes.");
        }
        var payload = new byte[byteCount];
        var offset = 0;
        foreach (var item in events)
        {
            item.CopyTo(payload, offset);
            offset += item.Length;
        }
        await appender.AppendAsync(payload, CancellationToken.None);
    }
}

internal interface IBlobAuditAppender
{
    Task AppendAsync(byte[] payload, CancellationToken cancellationToken);
    Task CompleteAsync(CancellationToken cancellationToken);
}

internal sealed class AppendBlobAuditAppender(
    AppendBlobClient blob,
    IDictionary<string, string> metadata) : IBlobAuditAppender
{
    private bool created;
    private long length;

    public async Task AppendAsync(
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (!created)
        {
            await blob.CreateIfNotExistsAsync(
                new BlobHttpHeaders { ContentType = "application/x-ndjson" },
                metadata,
                cancellationToken);
            var properties = await blob.GetPropertiesAsync(
                cancellationToken: cancellationToken);
            length = properties.Value.ContentLength;
            created = true;
        }
        await using var content = new MemoryStream(payload, writable: false);
        try
        {
            await blob.AppendBlockAsync(
                content,
                MD5.HashData(payload),
                new AppendBlobRequestConditions
                {
                    IfAppendPositionEqual = length
                },
                progressHandler: null,
                cancellationToken);
            length += payload.Length;
        }
        catch (RequestFailedException error) when (error.Status == 412)
        {
            var properties = await blob.GetPropertiesAsync(
                cancellationToken: cancellationToken);
            if (properties.Value.ContentLength != checked(length + payload.Length))
            {
                throw;
            }
            length = properties.Value.ContentLength;
        }
    }

    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (!created)
        {
            await blob.CreateIfNotExistsAsync(
                new BlobHttpHeaders { ContentType = "application/x-ndjson" },
                metadata,
                cancellationToken);
            created = true;
        }
        await blob.SealAsync(conditions: null, cancellationToken);
    }
}
