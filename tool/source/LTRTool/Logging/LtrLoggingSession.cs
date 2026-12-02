using Serilog.Core;

namespace CosmosLab.LTRTool;

public sealed class LtrLoggingSession : IAsyncDisposable
{
    private readonly LocalAuditLogSink? localSink;
    private readonly BlobAuditLogSink? blobSink;
    private bool disposed;

    internal LtrLoggingSession(
        Logger logger,
        string runId,
        LocalAuditLogSink? localSink,
        BlobAuditLogSink? blobSink)
    {
        Logger = logger;
        RunId = runId;
        this.localSink = localSink;
        this.blobSink = blobSink;
    }

    public Logger Logger { get; }
    public string RunId { get; }
    public string? LocalLogPath => localSink?.Path;
    public string? BlobLogPath => blobSink?.BlobName;

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        Exception? blobFailure = null;
        Exception? localFailure = null;
        if (blobSink is not null)
        {
            try
            {
                await blobSink.CompleteAsync();
            }
            catch (Exception error)
            {
                blobFailure = error;
                Logger.Error(
                    error,
                    "Blob audit log flush failed. BlobLogPath={BlobLogPath}",
                    BlobLogPath);
            }
        }
        Logger.Dispose();
        if (localSink is not null)
        {
            try
            {
                localSink.Complete();
            }
            catch (Exception error)
            {
                localFailure = error;
            }
        }
        if (blobFailure is not null || localFailure is not null)
        {
            throw new AggregateException(
                "Audit logging did not flush completely.",
                new[] { blobFailure, localFailure }.Where(error => error is not null)!);
        }
    }
}
