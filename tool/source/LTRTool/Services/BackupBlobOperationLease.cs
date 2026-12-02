using System.Globalization;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class BackupBlobOperationLease : IAsyncDisposable
{
    private readonly BlobClient marker;
    private readonly BlobLeaseClient lease;
    private readonly CancellationTokenSource renewalCancellation = new();
    private readonly ILogger logger;
    private readonly Task renewalTask;
    private Exception? failure;
    private bool disposed;

    private BackupBlobOperationLease(
        BlobClient marker,
        BlobLeaseClient lease,
        string leaseId,
        TimeSpan duration,
        DateTimeOffset startedUtc,
        bool isNew,
        ILogger logger)
    {
        this.marker = marker;
        this.lease = lease;
        this.logger = logger.ForContext<BackupBlobOperationLease>();
        LeaseId = leaseId;
        Duration = duration;
        StartedUtc = startedUtc;
        IsNew = isNew;
        renewalTask = RenewUntilCancelledAsync();
    }

    public string LeaseId { get; }
    public TimeSpan Duration { get; }
    public Uri MarkerUri => marker.Uri;
    public DateTimeOffset StartedUtc { get; }
    public bool IsNew { get; }

    public static async Task<BackupBlobOperationLease> AcquireAsync(
        BlobContainerClient container,
        string prefix,
        BackupOperationDescriptor descriptor,
        DateTimeOffset startedUtc,
        int leaseDurationSeconds,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var marker = container.GetBlobClient($"{prefix}/operation.json");
        var checkpoint = new RecoverySetOperationCheckpoint(
            1,
            descriptor.BackupId,
            descriptor.Fingerprint,
            descriptor.AccountName,
            descriptor.Api,
            startedUtc.ToString("O", CultureInfo.InvariantCulture));
        var content = BinaryData.FromString(
            JsonSerializer.Serialize(checkpoint, LtrJson.Options));
        var operationStartedUtc = startedUtc;
        var isNew = false;
        try
        {
            await marker.UploadAsync(
                content, overwrite: false, cancellationToken: cancellationToken);
            isNew = true;
        }
        catch (RequestFailedException error) when (error.Status is 409 or 412)
        {
            var existingContent = (await marker.DownloadContentAsync(cancellationToken))
                .Value.Content;
            var existing = JsonSerializer.Deserialize<RecoverySetOperationCheckpoint>(
                existingContent, LtrJson.Options) ??
                throw new InvalidDataException("The Blob backup operation marker is empty.");
            if (!string.Equals(
                    existing.Fingerprint, checkpoint.Fingerprint, StringComparison.Ordinal) ||
                existing.SchemaVersion != 1 ||
                existing.BackupId != checkpoint.BackupId ||
                existing.AccountName != checkpoint.AccountName ||
                existing.Api != checkpoint.Api)
            {
                throw new InvalidOperationException(
                    "The Blob staging prefix belongs to a different backup operation. " +
                    "Use a new backup ID or resolve the stale staging prefix.");
            }
            operationStartedUtc = DateTimeOffset.Parse(
                existing.StartedUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind);
        }

        var leaseClient = marker.GetBlobLeaseClient();
        try
        {
            var duration = TimeSpan.FromSeconds(leaseDurationSeconds);
            var response = await leaseClient.AcquireAsync(
                duration, conditions: null, cancellationToken);
            var leaseId = response.Value.LeaseId;
            logger.Information(
                "Backup Blob operation lease acquired. BackupId={BackupId} " +
                "LeaseSeconds={LeaseSeconds} Marker={Marker}",
                descriptor.BackupId, duration.TotalSeconds, marker.Uri);
            return new BackupBlobOperationLease(
                marker, leaseClient, leaseId, duration, operationStartedUtc, isNew, logger);
        }
        catch (RequestFailedException error) when (error.Status is 409 or 412)
        {
            throw new InvalidOperationException(
                $"Another backup process owns the Blob staging operation for {descriptor.BackupId}.",
                error);
        }
    }

    public static async Task<BackupBlobOperationLease?> TryAcquireExistingAsync(
        BlobClient marker,
        DateTimeOffset startedUtc,
        int leaseDurationSeconds,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var leaseClient = marker.GetBlobLeaseClient();
        try
        {
            var duration = TimeSpan.FromSeconds(leaseDurationSeconds);
            var response = await leaseClient.AcquireAsync(
                duration, conditions: null, cancellationToken);
            return new BackupBlobOperationLease(
                marker,
                leaseClient,
                response.Value.LeaseId,
                duration,
                startedUtc,
                false,
                logger);
        }
        catch (RequestFailedException error) when (
            error.Status is 404 or 409 or 412)
        {
            return null;
        }
    }

    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfLost();
        renewalCancellation.Cancel();
        await renewalTask;
        try
        {
            await marker.DeleteAsync(
                DeleteSnapshotsOption.IncludeSnapshots,
                new BlobRequestConditions { LeaseId = LeaseId },
                cancellationToken);
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
        }
    }

    public void ThrowIfLost()
    {
        var leaseFailure = Volatile.Read(ref failure);
        if (leaseFailure is not null)
        {
            throw new InvalidOperationException(
                "The resumable backup Blob lease was lost; refusing to continue.",
                leaseFailure);
        }
    }

    private async Task RenewUntilCancelledAsync()
    {
        try
        {
            var renewAfter = TimeSpan.FromMilliseconds(
                Math.Max(5_000, Duration.TotalMilliseconds / 2));
            while (!renewalCancellation.IsCancellationRequested)
            {
                await Task.Delay(renewAfter, renewalCancellation.Token);
                var conditions = new BlobRequestConditions { LeaseId = LeaseId };
                await lease.RenewAsync(
                    conditions, renewalCancellation.Token);
                logger.Debug(
                    "Backup Blob operation lease renewed. Marker={Marker}",
                    MarkerUri);
            }
        }
        catch (OperationCanceledException) when (renewalCancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref failure, error, null);
            logger.Error(
                error,
                "Backup Blob operation lease renewal failed. Marker={Marker}",
                MarkerUri);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        renewalCancellation.Cancel();
        try
        {
            await renewalTask;
        }
        finally
        {
            renewalCancellation.Dispose();
        }
        try
        {
            await lease.ReleaseAsync(
                new BlobRequestConditions { LeaseId = LeaseId });
        }
        catch (RequestFailedException error) when (
            error.Status is 404 or 409 or 412)
        {
        }
    }
}
