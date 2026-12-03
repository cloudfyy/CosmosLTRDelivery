using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using CosmosLab.Common;
using Microsoft.Azure.Cosmos;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class NoSqlExportService
{
    private static readonly TimeSpan ChangeFeedIdlePollDelay = TimeSpan.FromSeconds(5);
    private readonly RequestChargeThrottle throttle;
    private readonly CosmosMetadataService metadata;
    private readonly ILogger logger;
    private readonly int pageSize;
    private readonly long maxPageBytes;
    private readonly CosmosLab.Common.NoSqlChangeFeedMode changeFeedMode;
    private readonly TimeProvider timeProvider;

    public NoSqlExportService(
        RequestChargeThrottle throttle,
        CosmosMetadataService metadata,
        LtrResumeSettings resume,
        CosmosLab.Common.NoSqlChangeFeedMode changeFeedMode,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        this.throttle = throttle;
        this.metadata = metadata;
        pageSize = resume.NoSqlPageSize;
        maxPageBytes = resume.NoSqlMaxPageBytes;
        this.changeFeedMode = changeFeedMode;
        this.logger = logger.ForContext<NoSqlExportService>();
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<AccountExportResult> ExportAsync(
        LtrTarget target,
        LtrOptions options,
        TokenCredential credential,
        string workRoot,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        var startedUtc = checkpoints.StartedUtc;
        using var client = new CosmosClient(
            target.DataEndpoint.AbsoluteUri.TrimEnd('/'),
            credential,
            new CosmosClientOptions
            {
                ApplicationName = "CosmosLTRTool-NoSql",
                ConnectionMode = ConnectionMode.Gateway,
                MaxRetryAttemptsOnRateLimitedRequests = 9,
                MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(30),
                UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(),
                PriorityLevel = PriorityLevel.Low
            });
        var account = await metadata.ReadAccountAsync(client, target, cancellationToken);
        var database = await metadata.ReadDatabaseAsync(
            client, target, cancellationToken);
        var files = new List<LocalRecoveryFile>();
        var containers = new List<ContainerRecoveryMetadata>();
        var positions = new List<ChangeFeedPosition>();
        var samples = new List<SampleQueryValidation>();
        var itemCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        var warnings = new List<string>();
        if (changeFeedMode == CosmosLab.Common.NoSqlChangeFeedMode.LatestVersion &&
            options.ChangeFeedCatchUpSeconds > 0)
        {
            warnings.Add(
                "NoSQL sealing uses LatestVersion Change Feed; create/update changes are captured, but deletes and intermediate versions are not.");
        }
        if (changeFeedMode == CosmosLab.Common.NoSqlChangeFeedMode.AllVersionsAndDeletes &&
            options.ChangeFeedCatchUpSeconds > 0)
        {
            warnings.Add(
                "NoSQL All Versions and Deletes Change Feed continuation must remain within the account's Continuous Backup retention window.");
        }

        var accountMetadataFile = await CheckpointedJsonFile.WriteAsync(
            workRoot, "metadata/account.json", account.Metadata, 0,
            checkpoints, cancellationToken);
        files.Add(accountMetadataFile);

        var databaseMetadata = new JsonObject
        {
            [target.DatabaseName] = database.Metadata
        };
        files.Add(await CheckpointedJsonFile.WriteAsync(
            workRoot, "metadata/databases.json", databaseMetadata, database.RequestCharge,
            checkpoints, cancellationToken));

        foreach (var containerName in target.Resources)
        {
            var containerSnapshot = await metadata.ReadContainerAsync(
                client, target, containerName, cancellationToken);
            containerSnapshot.Metadata[RecoverySetValidator.SampleQueryModeProperty] =
                RecoverySetValidator.LiveSourceObservationMode;
            files.Add(await CheckpointedJsonFile.WriteAsync(
                workRoot,
                $"metadata/containers/{containerName}.json",
                containerSnapshot.Metadata,
                containerSnapshot.RequestCharge,
                checkpoints,
                cancellationToken));

            var result = await ExportContainerAsync(
                client,
                target,
                containerName,
                options,
                checkpoints,
                cancellationToken);
            files.AddRange(result.Files);
            positions.AddRange(result.ChangeFeedPositions);
            itemCounts[$"{target.DatabaseName}/{containerName}"] = result.ItemCount;
            containers.Add(new ContainerRecoveryMetadata(
                target.DatabaseName,
                containerName,
                "NoSql",
                containerSnapshot.Metadata,
                result.ChangeFeedPositions.Length == 0
                    ? "NotRequested"
                    : changeFeedMode.ToString(),
                options.ChangeFeedCatchUpSeconds > 0,
                result.ItemCount,
                result.RequestCharge));

            samples.Add(await RunSampleQueryAsync(
                client, target.DatabaseName, containerName,
                result.ItemCount, options.SampleQueryCount, cancellationToken));
        }

        return new AccountExportResult(
            target,
            credential,
            account.Metadata,
            database.Metadata,
            containers.ToArray(),
            files,
            positions.ToArray(),
            samples.ToArray(),
            itemCounts,
            account.ConsistencyLevel,
            account.ReadableRegions,
            warnings,
            startedUtc);
    }

    private async Task<ContainerExportResult> ExportContainerAsync(
        CosmosClient client,
        LtrTarget target,
        string containerName,
        LtrOptions options,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        var container = client.GetDatabase(target.DatabaseName).GetContainer(containerName);
        var ranges = await container.GetFeedRangesAsync(cancellationToken);
        if (ranges.Count == 0)
        {
            throw new InvalidOperationException(
                $"Cosmos DB returned no Feed Ranges for {target.DatabaseName}/{containerName}.");
        }
        var rangeScope = $"nosql:ranges:{target.DatabaseName}:{containerName}";
        var rangeIdentity = ranges.Select(range => range.ToJsonString()).ToArray();
        var savedRanges = await checkpoints.GetCheckpointAsync<string[]>(
            rangeScope, cancellationToken: cancellationToken);
        if (savedRanges is null)
        {
            await checkpoints.SetCheckpointAsync(
                rangeScope, rangeIdentity, cancellationToken: cancellationToken);
        }
        else if (!savedRanges.SequenceEqual(rangeIdentity, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cosmos DB Feed Ranges changed during the resumable export of " +
                $"{target.DatabaseName}/{containerName}. Use a new backup ID for a fresh export.");
        }

        Task<FeedRangeExportResult> ScanRange(
            int index, SemaphoreSlim readSlots, bool requireScannedBaseline, CancellationToken token) =>
            ExportFeedRangeAsync(
                checkpoints, target.DatabaseName, containerName, index, rangeIdentity[index],
                readSlots, requireScannedBaseline,
                continuation => container.GetItemQueryIterator<JsonObject>(
                    ranges[index],
                    new QueryDefinition("SELECT * FROM c"),
                    continuationToken: continuation,
                    requestOptions: new QueryRequestOptions
                    {
                        MaxItemCount = pageSize,
                        PopulateIndexMetrics = true,
                        PriorityLevel = PriorityLevel.Low
                    }),
                token);

        FeedRangeExportResult[] rangeResults;
        ChangeFeedCatchUpResult[] catchUpResults = [];
        if (options.ChangeFeedCatchUpSeconds > 0)
        {
            FeedIterator CreateChangeFeedIterator(int index, string? continuation) =>
                container.GetChangeFeedStreamIterator(
                    continuation is null
                        ? ChangeFeedStartFrom.Now(ranges[index])
                        : ChangeFeedStartFrom.ContinuationToken(continuation),
                    ToSdkChangeFeedMode(),
                    new ChangeFeedRequestOptions { PageSizeHint = pageSize });

            var timeout = TimeSpan.FromSeconds(options.ChangeFeedCatchUpSeconds);
            var cursors = await RunRangeTasksAsync(
                ranges.Count, options.Parallelism,
                (index, token) => CaptureChangeFeedStartAsync(
                    checkpoints, target.DatabaseName, containerName, index,
                    rangeIdentity[index], timeout,
                    continuation => CreateChangeFeedIterator(index, continuation), token),
                cancellationToken);
            (rangeResults, catchUpResults) = await ExportWhileCollectingChangeFeedAsync(
                checkpoints, target.DatabaseName, containerName, cursors,
                options.Parallelism, timeout, ScanRange, CreateChangeFeedIterator,
                cancellationToken);
        }
        else
        {
            using var readSlots = new SemaphoreSlim(options.Parallelism, options.Parallelism);
            rangeResults = await RunRangeTasksAsync(
                ranges.Count, options.Parallelism,
                (index, token) => ScanRange(index, readSlots, false, token), cancellationToken);
        }

        var files = rangeResults.Select(result => result.File).ToList();
        var changeFeedPositions = new List<ChangeFeedPosition>();
        foreach (var result in catchUpResults)
        {
            files.Add(result.File);
            changeFeedPositions.Add(result.Position);
        }
        var itemCount = rangeResults.Sum(result => result.File.ItemCount);
        var requestCharge = files.Sum(file => file.RequestCharge);
        logger.Information(
            "Completed NoSQL full export for {Database}/{Container}: {Items} items, {Parts} data parts, {DeltaParts} delta parts, {RU:F2} RU",
            target.DatabaseName, containerName, itemCount, rangeResults.Length,
            catchUpResults.Length, requestCharge);
        return new ContainerExportResult(
            target.DatabaseName,
            containerName,
            "NoSql",
            files.ToArray(),
            itemCount,
            requestCharge,
            [.. changeFeedPositions],
            new JsonObject());
    }

    internal async Task<(FeedRangeExportResult[] Ranges, ChangeFeedCatchUpResult[] Deltas)>
        ExportWhileCollectingChangeFeedAsync(
            BackupCheckpointStore checkpoints,
            string databaseName,
            string containerName,
            IReadOnlyList<ChangeFeedCursor> cursors,
            int parallelism,
            TimeSpan catchUpTimeout,
            Func<int, SemaphoreSlim, bool, CancellationToken, Task<FeedRangeExportResult>> scanRange,
            Func<int, string, FeedIterator> createIterator,
            CancellationToken cancellationToken = default)
    {
        var progress = await RunRangeTasksAsync(
            cursors.Count, parallelism,
            async (index, token) =>
            {
                var cursor = cursors[index];
                var completed = await TryReuseChangeFeedAsync(
                    checkpoints, databaseName, containerName, cursor, token);
                var state = completed is null
                    ? await ReadChangeFeedCatchUpCheckpointAsync(
                        checkpoints, databaseName, containerName, cursor, token)
                    : null;
                return (Completed: completed, State: state);
            },
            cancellationToken);
        var requireScannedBaseline = progress.Any(result =>
            result.Completed is not null || result.State is { Complete: true });

        using var readSlots = new SemaphoreSlim(parallelism, parallelism);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var background = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        var fullScan = RunRangeTasksAsync(
            cursors.Count, parallelism,
            (index, token) => scanRange(cursors[index].Index, readSlots, requireScannedBaseline, token),
            operation.Token);
        // Idle collectors yield their request slot so every range can poll even at parallelism 1.
        var collection = Parallel.ForAsync(
            0, cursors.Count,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = cursors.Count,
                CancellationToken = background.Token
            },
            async (index, token) =>
            {
                if (progress[index].State is not { Complete: false } state)
                {
                    return;
                }
                var rangeIndex = cursors[index].Index;
                while (!fullScan.IsCompleted)
                {
                    await readSlots.WaitAsync(token);
                    bool idle;
                    try
                    {
                        if (fullScan.IsCompleted)
                        {
                            return;
                        }
                        (state, idle) = await ReadAndCheckpointChangeFeedPageAsync(
                            checkpoints, databaseName, containerName, rangeIndex,
                            state, continuation => createIterator(rangeIndex, continuation),
                            seal: false, token);
                        progress[index].State = state;
                    }
                    finally
                    {
                        readSlots.Release();
                    }
                    if (idle)
                    {
                        await Task.Delay(ChangeFeedIdlePollDelay, timeProvider, token);
                    }
                }
            });

        var firstFinished = await Task.WhenAny(fullScan, collection);
        if (firstFinished == fullScan && fullScan.IsCompletedSuccessfully)
        {
            await background.CancelAsync();
        }
        else if (!firstFinished.IsCompletedSuccessfully)
        {
            await operation.CancelAsync();
        }
        try
        {
            await Task.WhenAll(fullScan, collection);
        }
        catch (OperationCanceledException) when (
            fullScan.IsCompletedSuccessfully && collection.IsCanceled &&
            background.IsCancellationRequested && !operation.IsCancellationRequested)
        {
            // Stopping scan-time polls is the normal transition to the final read phase.
        }

        logger.Information(
            "NoSQL full scan completed; starting final Change Feed catch-up. " +
            "Database={Database} Container={Container} PendingRangeCount={PendingRangeCount} " +
            "RangeCount={RangeCount}",
            databaseName, containerName, progress.Count(result => result.State is { Complete: false }),
            cursors.Count);
        var deltas = await RunRangeTasksAsync(
            cursors.Count, parallelism,
            async (index, token) =>
            {
                if (progress[index].Completed is { } completed)
                {
                    return completed;
                }
                var cursor = cursors[index];
                var state = progress[index].State ??
                    throw new InvalidOperationException("The Change Feed range has no saved progress.");
                return await SealChangeFeedAsync(
                    checkpoints, databaseName, containerName, cursor, state, catchUpTimeout,
                    continuation => createIterator(cursor.Index, continuation), token);
            },
            operation.Token);
        return (await fullScan, deltas);
    }

    internal async Task<FeedRangeExportResult> ExportFeedRangeAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        int rangeIndex,
        string feedRangeJson,
        SemaphoreSlim readSlots,
        bool requireScannedBaseline,
        Func<string?, FeedIterator<JsonObject>> createIterator,
        CancellationToken cancellationToken = default)
    {
        var relativePath = $"data/{databaseName}/{containerName}/part-{rangeIndex + 1:D5}.json.gz";
        if (await checkpoints.TryReuseFileAsync(relativePath, cancellationToken) is { } existing)
        {
            return new FeedRangeExportResult(feedRangeJson, existing);
        }
        var scope = $"nosql:data:{databaseName}:{containerName}:{rangeIndex + 1:D5}";
        var pagePrefix =
            $".pages/data/{databaseName}/{containerName}/range-{rangeIndex + 1:D5}/";
        var state = await checkpoints.GetCheckpointAsync<NoSqlPageCheckpoint>(scope,
            cancellationToken: cancellationToken);
        var pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
        var compatible = state is not null &&
            state.SchemaVersion == 2 &&
            state.FeedRangeJson == feedRangeJson &&
            state.PageSize == pageSize &&
            state.MaxUncompressedBytes == maxPageBytes &&
            MatchesPageSequence(pageFiles, pagePrefix, state.NextPage) &&
            pageFiles.Sum(file => file.ItemCount) == state.ItemCount;
        if (requireScannedBaseline && (state is not { Complete: true } || !compatible))
        {
            throw CreateChangeFeedResumeException(
                databaseName, containerName, rangeIndex,
                "The full-scan baseline cannot be reused after Change Feed sealing has begun.");
        }
        if (!compatible && (state is not null || pageFiles.Length != 0))
        {
            await checkpoints.ResetAsync(scope, pagePrefix, cancellationToken);
            state = null;
            pageFiles = [];
        }
        state ??= new NoSqlPageCheckpoint(
            2,
            feedRangeJson,
            pageSize,
            maxPageBytes,
            null,
            0,
            0,
            0,
            false);
        var workRoot = checkpoints.OperationRoot;
        var localPath = Path.Combine(workRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        while (!state.Complete)
        {
            await readSlots.WaitAsync(cancellationToken);
            try
            {
                using var iterator = createIterator(state.ContinuationToken);
                var page = await iterator.ReadNextAsync(cancellationToken);
                await throttle.AcquireAsync(page.RequestCharge, cancellationToken);
                var lines = page.Select(item => item.ToJsonString()).ToArray();
                var pageFilesWritten = await WriteCheckpointChunksAsync(
                    workRoot,
                    pagePrefix,
                    state.NextPage,
                    lines,
                    page.RequestCharge,
                    databaseName,
                    containerName,
                    cancellationToken);
                var next = new NoSqlPageCheckpoint(
                    2,
                    feedRangeJson,
                    pageSize,
                    maxPageBytes,
                    page.ContinuationToken,
                    state.NextPage + pageFilesWritten.Length,
                    state.ItemCount + lines.LongLength,
                    state.RequestCharge + page.RequestCharge,
                    !iterator.HasMoreResults);
                await checkpoints.RecordFilesAndCheckpointAsync(
                    pageFilesWritten, scope, next, cancellationToken: cancellationToken);
                state = next;
                logger.Information(
                    "NoSQL export page checkpointed. Database={Database} Container={Container} " +
                    "Range={Range} PageCount={PageCount} SdkItems={SdkItems} " +
                    "CheckpointChunks={CheckpointChunks} RequestCharge={RequestCharge}",
                    databaseName, containerName, rangeIndex + 1,
                    state.NextPage, lines.LongLength, pageFilesWritten.Length, page.RequestCharge);
                if (next.Complete)
                {
                    break;
                }
            }
            catch (CosmosException error)
            {
                logger.Error(error,
                    "NoSQL Feed Range export failed for {Database}/{Container} range={Range}. Status={Status} ActivityId={ActivityId} RequestCharge={RequestCharge} Diagnostics={Diagnostics}",
                    databaseName, containerName, rangeIndex + 1,
                    error.StatusCode, error.ActivityId, error.RequestCharge, error.Diagnostics);
                throw;
            }
            finally
            {
                readSlots.Release();
            }
        }
        pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
        if (pageFiles.Length != state.NextPage)
        {
            throw new InvalidDataException(
                $"NoSQL checkpoint page count mismatch for {databaseName}/{containerName} range {rangeIndex + 1}.");
        }
        if (pageFiles.Length == 0)
        {
            await GzipJsonLines.WriteAtomicallyAsync(localPath, [], cancellationToken);
        }
        else
        {
            await GzipJsonLines.ConcatenateAsync(
                localPath, pageFiles.Select(file => file.LocalPath), cancellationToken);
        }
        var fileRecord = await FileIntegrity.CreateRecordAsync(
            relativePath, workRoot, state.ItemCount, state.RequestCharge, cancellationToken);
        await checkpoints.RecordFileAsync(fileRecord, cancellationToken);
        logger.Information(
            "Exported Feed Range {Range} for {Database}/{Container}: {Items} items, {Bytes} bytes, {RU:F2} RU, sha256={Sha256}",
            rangeIndex + 1, databaseName, containerName, state.ItemCount, fileRecord.ByteCount,
            state.RequestCharge, fileRecord.Sha256);
        return new FeedRangeExportResult(feedRangeJson, fileRecord);
    }

    internal async Task<NoSqlChangeFeedStartCheckpoint?> ReadChangeFeedStartCheckpointAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        int rangeIndex,
        string feedRangeJson,
        CancellationToken cancellationToken = default)
    {
        var scope = $"nosql:changefeed-start:{databaseName}:{containerName}:{rangeIndex + 1:D5}";
        var bindingScope =
            $"nosql:changefeed-binding:{databaseName}:{containerName}:{rangeIndex + 1:D5}";
        var pagePrefix = ChangeFeedPagePrefix(databaseName, containerName, rangeIndex);
        try
        {
            var saved = await checkpoints.GetCheckpointAsync<NoSqlChangeFeedStartCheckpoint>(
                scope, cancellationToken: cancellationToken);
            var binding = await checkpoints.GetCheckpointAsync<NoSqlChangeFeedBindingCheckpoint>(
                bindingScope, cancellationToken: cancellationToken);
            var compatible = saved is not null &&
                IsCompatibleStartCheckpoint(saved, feedRangeJson);
            if (binding is not null)
            {
                if (saved is not { Complete: true } || !compatible ||
                    binding.SchemaVersion != 2 ||
                    binding.ChangeFeedMode != changeFeedMode.ToString() ||
                    binding.FeedRangeJson != feedRangeJson ||
                    binding.StartContinuationToken != saved.ContinuationToken)
                {
                    throw CreateChangeFeedResumeException(
                        databaseName, containerName, rangeIndex,
                        "The original start checkpoint is missing or disagrees with its binding.");
                }
                // Catch-up appends to the same page stream; it validates those pages separately.
                return saved;
            }
            if (await HasDependentNoSqlProgressAsync(
                    checkpoints, databaseName, containerName, rangeIndex, cancellationToken))
            {
                throw CreateChangeFeedResumeException(
                    databaseName, containerName, rangeIndex,
                    "Export progress exists without an independent Change Feed start binding.");
            }

            var pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
            if (saved is not null && compatible &&
                MatchesPageSequence(pageFiles, pagePrefix, saved.NextPage) &&
                pageFiles.Sum(file => file.ItemCount) == saved.ItemCount)
            {
                if (saved.Complete)
                {
                    await BindChangeFeedStartAsync(
                        checkpoints, databaseName, containerName, rangeIndex,
                        saved, cancellationToken);
                }
                return saved;
            }
            if (saved is not null || pageFiles.Length != 0)
            {
                logger.Warning(
                    "Restarting incompatible Change Feed initialization before data export. " +
                    "Database={Database} Container={Container} Range={Range} PageCount={PageCount}",
                    databaseName, containerName, rangeIndex + 1, pageFiles.Length);
                await checkpoints.ResetAsync(scope, pagePrefix, cancellationToken);
            }
            return null;
        }
        catch (JsonException error)
        {
            throw CreateChangeFeedResumeException(
                databaseName, containerName, rangeIndex,
                "The saved resume checkpoints cannot be decoded.", error);
        }
    }

    internal async Task<ChangeFeedCursor> CaptureChangeFeedStartAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        int index,
        string feedRangeJson,
        TimeSpan initializationTimeout,
        Func<string?, FeedIterator> createIterator,
        CancellationToken cancellationToken = default)
    {
        var scope = $"nosql:changefeed-start:{databaseName}:{containerName}:{index + 1:D5}";
        var pagePrefix = ChangeFeedPagePrefix(databaseName, containerName, index);
        var saved = await ReadChangeFeedStartCheckpointAsync(
            checkpoints, databaseName, containerName, index,
            feedRangeJson, cancellationToken);
        if (saved is { Complete: true })
        {
            logger.Information(
                "Change Feed start cursor resumed. Database={Database} Container={Container} Range={Range}",
                databaseName, containerName, index + 1);
            return new ChangeFeedCursor(
                index, saved.FeedRangeJson, saved.ContinuationToken,
                saved.RequestCharge);
        }
        var state = saved ?? new NoSqlChangeFeedStartCheckpoint(
            2,
            pageSize,
            maxPageBytes,
            changeFeedMode.ToString(),
            feedRangeJson,
            string.Empty,
            0,
            0,
            0,
            false);
        var started = timeProvider.GetTimestamp();
        using var deadline = new CancellationTokenSource(initializationTimeout, timeProvider);
        using var initialization = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, deadline.Token);
        var initializationToken = initialization.Token;
        try
        {
            using var iterator = createIterator(saved?.ContinuationToken);
            while (true)
            {
                initializationToken.ThrowIfCancellationRequested();
                using var response = await iterator.ReadNextAsync(initializationToken);
                var charge = response.Headers.RequestCharge;
                await throttle.AcquireAsync(charge, initializationToken);
                initializationToken.ThrowIfCancellationRequested();
                var requestCharge = state.RequestCharge + charge;
                var continuation = response.ContinuationToken;
                if (string.IsNullOrWhiteSpace(continuation))
                {
                    throw new InvalidDataException(
                        $"Change Feed range {index + 1} did not return a continuation token.");
                }
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    if (timeProvider.GetElapsedTime(started) >= initializationTimeout)
                    {
                        deadline.Cancel();
                        deadline.Token.ThrowIfCancellationRequested();
                    }
                    state = state with
                    {
                        ContinuationToken = continuation,
                        RequestCharge = requestCharge,
                        Complete = true
                    };
                    break;
                }
                response.EnsureSuccessStatusCode();
                var documents = await ReadChangeFeedDocumentsAsync(
                    response, changeFeedMode, initializationToken);
                var files = await WriteCheckpointChunksAsync(
                    checkpoints.OperationRoot,
                    pagePrefix,
                    state.NextPage,
                    documents,
                    charge,
                    databaseName,
                    containerName,
                    initializationToken);
                var next = state with
                {
                    ContinuationToken = continuation,
                    NextPage = state.NextPage + files.Length,
                    ItemCount = state.ItemCount + documents.Count,
                    RequestCharge = requestCharge
                };
                await checkpoints.RecordFilesAndCheckpointAsync(
                    files, scope, next, cancellationToken: initializationToken);
                state = next;
                logger.Information(
                    "Change Feed start page checkpointed. Database={Database} Container={Container} " +
                    "Range={Range} PageCount={PageCount} Changes={ChangeCount} RequestCharge={RequestCharge}",
                    databaseName, containerName, index + 1,
                    state.NextPage, documents.Count, charge);
            }
        }
        catch (OperationCanceledException) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.Warning(
                "Change Feed initialization timed out. Database={Database} Container={Container} " +
                "Range={Range} TimeoutSeconds={TimeoutSeconds} CheckpointChunks={CheckpointChunks} " +
                "Changes={ChangeCount} RequestCharge={RequestCharge}",
                databaseName, containerName, index + 1, initializationTimeout.TotalSeconds,
                state.NextPage, state.ItemCount, state.RequestCharge);
            throw new TimeoutException(
                $"Change Feed initialization did not reach HTTP 304 for {databaseName}/{containerName} " +
                $"range {index + 1} within {initializationTimeout.TotalSeconds} seconds.");
        }
        catch (CosmosException error)
        {
            logger.Error(error,
                "Could not initialize Change Feed cursor for {Database}/{Container} range={Range}. Status={Status} ActivityId={ActivityId} Diagnostics={Diagnostics}",
                databaseName, containerName, index + 1,
                error.StatusCode, error.ActivityId, error.Diagnostics);
            if (CreateChangeFeedReadException(
                "initialize", databaseName, containerName, index, error)
                is { } featureError)
            {
                throw featureError;
            }
            throw;
        }

        // Once 304 is accepted within the deadline, use the caller's token to persist the boundary.
        await checkpoints.SetCheckpointAsync(scope, state, cancellationToken: cancellationToken);
        await BindChangeFeedStartAsync(
            checkpoints, databaseName, containerName, index, state, cancellationToken);
        logger.Information(
            "Change Feed start cursor checkpointed. Database={Database} Container={Container} Range={Range} Changes={ChangeCount}",
            databaseName, containerName, index + 1, state.ItemCount);
        return new ChangeFeedCursor(index, feedRangeJson, state.ContinuationToken, state.RequestCharge);
    }

    internal async Task<ChangeFeedCatchUpResult?> TryReuseChangeFeedAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        ChangeFeedCursor cursor,
        CancellationToken cancellationToken = default)
    {
        var relativePath =
            $"changefeed/{databaseName}/{containerName}/delta-{cursor.Index + 1:D5}.json.gz";
        if (await checkpoints.TryReuseFileAsync(relativePath, cancellationToken) is not { } existing)
        {
            return null;
        }
        try
        {
            await RequireBoundChangeFeedStartAsync(
                checkpoints, databaseName, containerName, cursor, cancellationToken);
            var savedPosition = await checkpoints.GetCheckpointAsync<ChangeFeedPosition>(
                $"nosql:changefeed-position:{databaseName}:{containerName}:{cursor.Index + 1:D5}",
                cancellationToken: cancellationToken);
            if (savedPosition is null ||
                savedPosition.Database != databaseName ||
                savedPosition.Container != containerName ||
                savedPosition.FeedRange != cursor.FeedRangeJson ||
                savedPosition.StartContinuationToken != cursor.StartContinuationToken ||
                string.IsNullOrWhiteSpace(savedPosition.EndContinuationToken) ||
                savedPosition.ChangeCount != existing.ItemCount)
            {
                throw CreateChangeFeedResumeException(
                    databaseName, containerName, cursor.Index,
                    "The completed Change Feed file is not paired with the original start boundary.");
            }
            logger.Information(
                "Completed Change Feed file resumed. Database={Database} Container={Container} " +
                "Range={Range} Changes={ChangeCount}",
                databaseName, containerName, cursor.Index + 1, savedPosition.ChangeCount);
            return new ChangeFeedCatchUpResult(existing, savedPosition);
        }
        catch (JsonException error)
        {
            throw CreateChangeFeedResumeException(
                databaseName, containerName, cursor.Index,
                "The completed Change Feed position cannot be decoded.", error);
        }
    }

    internal async Task<NoSqlChangeFeedCheckpoint> ReadChangeFeedCatchUpCheckpointAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        ChangeFeedCursor cursor,
        CancellationToken cancellationToken = default)
    {
        var scope = ChangeFeedScope(databaseName, containerName, cursor.Index);
        var pagePrefix = ChangeFeedPagePrefix(databaseName, containerName, cursor.Index);
        try
        {
            var startState = await RequireBoundChangeFeedStartAsync(
                checkpoints, databaseName, containerName, cursor, cancellationToken);
            var state = await checkpoints.GetCheckpointAsync<NoSqlChangeFeedCheckpoint>(
                scope, cancellationToken: cancellationToken);
            var pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
            if (startState.NextPage > pageFiles.Length ||
                !MatchesPageSequence(
                    pageFiles, pagePrefix, state?.NextPage ?? startState.NextPage) ||
                pageFiles.Take(startState.NextPage).Sum(file => file.ItemCount) != startState.ItemCount ||
                (state is not null &&
                    (state.SchemaVersion != 2 ||
                     state.PageSize != pageSize ||
                     state.MaxUncompressedBytes != maxPageBytes ||
                     EffectiveCheckpointMode(state.ChangeFeedMode) != changeFeedMode.ToString() ||
                     state.StartContinuationToken != cursor.StartContinuationToken ||
                     (state.EndContinuationToken is not null &&
                         string.IsNullOrWhiteSpace(state.EndContinuationToken)) ||
                     state.NextPage < startState.NextPage ||
                     state.ItemCount != pageFiles.Sum(file => file.ItemCount) ||
                     !double.IsFinite(state.RequestCharge) ||
                     state.RequestCharge < startState.RequestCharge)))
            {
                throw CreateChangeFeedResumeException(
                    databaseName, containerName, cursor.Index,
                    "The catch-up checkpoint and its page files disagree with the original start.");
            }
            return state ?? new NoSqlChangeFeedCheckpoint(
                2, pageSize, maxPageBytes, changeFeedMode.ToString(),
                cursor.StartContinuationToken, cursor.StartContinuationToken,
                startState.NextPage, startState.ItemCount, startState.RequestCharge, false);
        }
        catch (JsonException error)
        {
            throw CreateChangeFeedResumeException(
                databaseName, containerName, cursor.Index,
                "The saved Change Feed catch-up checkpoint cannot be decoded.", error);
        }
    }

    private async Task<(NoSqlChangeFeedCheckpoint State, bool Idle)> ReadAndCheckpointChangeFeedPageAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        int rangeIndex,
        NoSqlChangeFeedCheckpoint state,
        Func<string, FeedIterator> createIterator,
        bool seal,
        CancellationToken cancellationToken)
    {
        var continuation = state.EndContinuationToken ?? state.StartContinuationToken;
        var stage = seal ? "seal" : "collect";
        try
        {
            using var iterator = createIterator(continuation);
            using var response = await iterator.ReadNextAsync(cancellationToken);
            var charge = response.Headers.RequestCharge;
            await throttle.AcquireAsync(charge, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var idle = response.StatusCode == HttpStatusCode.NotModified;
            var nextContinuation = response.ContinuationToken;
            IReadOnlyList<string> lines = [];
            if (!idle)
            {
                response.EnsureSuccessStatusCode();
                if (string.IsNullOrWhiteSpace(nextContinuation))
                {
                    throw new InvalidDataException(
                        $"Change Feed page for {databaseName}/{containerName} " +
                        $"range {rangeIndex + 1} did not return a continuation token.");
                }
                lines = await ReadChangeFeedDocumentsAsync(response, changeFeedMode, cancellationToken);
            }

            var pageFiles = lines.Count == 0
                ? []
                : await WriteCheckpointChunksAsync(
                    checkpoints.OperationRoot, ChangeFeedPagePrefix(databaseName, containerName, rangeIndex),
                    state.NextPage, lines, charge, databaseName, containerName, cancellationToken);
            var next = state with
            {
                EndContinuationToken = string.IsNullOrWhiteSpace(nextContinuation)
                    ? continuation
                    : nextContinuation,
                NextPage = state.NextPage + pageFiles.Length,
                ItemCount = state.ItemCount + lines.Count,
                RequestCharge = state.RequestCharge + charge,
                Complete = seal && idle
            };
            await checkpoints.RecordFilesAndCheckpointAsync(
                pageFiles, ChangeFeedScope(databaseName, containerName, rangeIndex), next,
                cancellationToken: cancellationToken);
            if (pageFiles.Length != 0)
            {
                logger.Information(
                    "Change Feed page checkpointed. Stage={Stage} Database={Database} Container={Container} " +
                    "Range={Range} PageCount={PageCount} Changes={ChangeCount} " +
                    "CheckpointChunks={CheckpointChunks} RequestCharge={RequestCharge}",
                    stage, databaseName, containerName, rangeIndex + 1,
                    next.NextPage, lines.Count, pageFiles.Length, charge);
            }
            return (next, idle);
        }
        catch (CosmosException error)
        {
            logger.Error(error,
                "Change Feed read failed. Stage={Stage} Database={Database} Container={Container} " +
                "Range={Range} Status={Status} ActivityId={ActivityId} Diagnostics={Diagnostics}",
                stage, databaseName, containerName, rangeIndex + 1,
                error.StatusCode, error.ActivityId, error.Diagnostics);
            if (CreateChangeFeedReadException(stage, databaseName, containerName, rangeIndex, error)
                is { } featureError)
            {
                throw featureError;
            }
            throw;
        }
    }

    private async Task<ChangeFeedCatchUpResult> SealChangeFeedAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        ChangeFeedCursor cursor,
        NoSqlChangeFeedCheckpoint state,
        TimeSpan timeout,
        Func<string, FeedIterator> createIterator,
        CancellationToken cancellationToken)
    {
        if (!state.Complete)
        {
            using var deadline = new CancellationTokenSource(timeout, timeProvider);
            using var catchUp = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, deadline.Token);
            try
            {
                while (!state.Complete)
                {
                    catchUp.Token.ThrowIfCancellationRequested();
                    (state, _) = await ReadAndCheckpointChangeFeedPageAsync(
                        checkpoints, databaseName, containerName, cursor.Index, state,
                        createIterator, seal: true, catchUp.Token);
                }
            }
            catch (OperationCanceledException) when (
                deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                logger.Warning(
                    "Final Change Feed catch-up timed out. Database={Database} Container={Container} " +
                    "Range={Range} TimeoutSeconds={TimeoutSeconds} Changes={ChangeCount} " +
                    "RequestCharge={RequestCharge}",
                    databaseName, containerName, cursor.Index + 1, timeout.TotalSeconds,
                    state.ItemCount, state.RequestCharge);
                throw new TimeoutException(
                    $"Change Feed did not catch up for {databaseName}/{containerName} " +
                    $"range {cursor.Index + 1} within {timeout.TotalSeconds} seconds.");
            }
        }

        var relativePath =
            $"changefeed/{databaseName}/{containerName}/delta-{cursor.Index + 1:D5}.json.gz";
        var positionScope =
            $"nosql:changefeed-position:{databaseName}:{containerName}:{cursor.Index + 1:D5}";
        var pagePrefix = ChangeFeedPagePrefix(databaseName, containerName, cursor.Index);
        var pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
        if (!MatchesPageSequence(pageFiles, pagePrefix, state.NextPage) ||
            pageFiles.Sum(file => file.ItemCount) != state.ItemCount)
        {
            throw new InvalidDataException(
                $"Change Feed checkpoint pages disagree with the persisted seal for " +
                $"{databaseName}/{containerName} range {cursor.Index + 1}.");
        }
        var workRoot = checkpoints.OperationRoot;
        var localPath = Path.Combine(
            workRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (pageFiles.Length == 0)
        {
            await GzipJsonLines.WriteAtomicallyAsync(localPath, [], cancellationToken);
        }
        else
        {
            await GzipJsonLines.ConcatenateAsync(
                localPath, pageFiles.Select(file => file.LocalPath), cancellationToken);
        }
        var file = await FileIntegrity.CreateRecordAsync(
            relativePath, workRoot, state.ItemCount, state.RequestCharge, cancellationToken);
        var position = new ChangeFeedPosition(
            databaseName,
            containerName,
            cursor.FeedRangeJson,
            cursor.StartContinuationToken,
            state.EndContinuationToken ?? state.StartContinuationToken,
            state.ItemCount,
            state.RequestCharge);
        await checkpoints.RecordFileAndCheckpointAsync(
            file, positionScope, position, cancellationToken: cancellationToken);
        logger.Information(
            "Change Feed sealing checkpoint completed. Database={Database} Container={Container} " +
            "Range={Range} Changes={ChangeCount} RequestCharge={RequestCharge}",
            databaseName, containerName, cursor.Index + 1,
            state.ItemCount, state.RequestCharge);
        return new ChangeFeedCatchUpResult(
            file,
            position);
    }

    private async Task<SampleQueryValidation> RunSampleQueryAsync(
        CosmosClient client,
        string databaseName,
        string containerName,
        long exportedItemCount,
        int sampleCount,
        CancellationToken cancellationToken)
    {
        var query = $"SELECT TOP {sampleCount} c.id FROM c";
        var iterator = client.GetDatabase(databaseName).GetContainer(containerName)
            .GetItemQueryIterator<JsonObject>(query);
        long resultCount = 0;
        double requestCharge = 0;
        while (iterator.HasMoreResults && resultCount < sampleCount)
        {
            FeedResponse<JsonObject> response;
            try
            {
                response = await iterator.ReadNextAsync(cancellationToken);
            }
            catch (CosmosException error)
            {
                logger.Error(error,
                    "Sample query failed for {Database}/{Container}. Status={Status} ActivityId={ActivityId} Diagnostics={Diagnostics}",
                    databaseName, containerName, error.StatusCode, error.ActivityId, error.Diagnostics);
                throw;
            }
            await throttle.AcquireAsync(response.RequestCharge, cancellationToken);
            requestCharge += response.RequestCharge;
            resultCount += response.Count;
        }
        var passed = exportedItemCount == 0 ? resultCount == 0 : resultCount > 0;
        return new SampleQueryValidation(
            databaseName, containerName, query, resultCount, requestCharge, passed);
    }

    private async Task<LocalRecoveryFile[]> WriteCheckpointChunksAsync(
        string workRoot,
        string pagePrefix,
        int nextPage,
        IReadOnlyList<string> lines,
        double requestCharge,
        string databaseName,
        string containerName,
        CancellationToken cancellationToken)
    {
        var chunks = JsonLinePageChunker.Chunk(lines, maxPageBytes);
        var files = new List<LocalRecoveryFile>(chunks.Length);
        for (var index = 0; index < chunks.Length; index++)
        {
            var chunk = chunks[index];
            if (chunk.UncompressedBytes > maxPageBytes)
            {
                logger.Warning(
                    "A single NoSQL document exceeds the configured page-byte target. " +
                    "It will remain unsplit. Database={Database} Container={Container} " +
                    "UncompressedBytes={UncompressedBytes} ConfiguredMaximum={ConfiguredMaximum}",
                    databaseName, containerName, chunk.UncompressedBytes, maxPageBytes);
            }
            var pagePath =
                $"{pagePrefix}page-{nextPage + index + 1:D8}.json.gz";
            var pageLocalPath = Path.Combine(
                workRoot, pagePath.Replace('/', Path.DirectorySeparatorChar));
            await GzipJsonLines.WriteAtomicallyAsync(
                pageLocalPath, chunk.Lines, cancellationToken);
            files.Add(await FileIntegrity.CreateRecordAsync(
                pagePath,
                workRoot,
                chunk.Lines.LongLength,
                index == 0 ? requestCharge : 0,
                cancellationToken));
        }
        return [.. files];
    }

    private static async Task<IReadOnlyList<string>> ReadChangeFeedDocumentsAsync(
        ResponseMessage response,
        CosmosLab.Common.NoSqlChangeFeedMode changeFeedMode,
        CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return [];
        }
        using var document = await JsonDocument.ParseAsync(
            response.Content, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("Documents", out var documents) ||
            documents.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Change Feed response did not contain a Documents array.");
        }
        var records = new List<string>(documents.GetArrayLength());
        foreach (var item in documents.EnumerateArray())
        {
            if (changeFeedMode ==
                CosmosLab.Common.NoSqlChangeFeedMode.AllVersionsAndDeletes)
            {
                _ = NoSqlChangeFeedEvent.Parse(item);
            }
            records.Add(item.GetRawText());
        }
        return records;
    }

    private Microsoft.Azure.Cosmos.ChangeFeedMode ToSdkChangeFeedMode() =>
        changeFeedMode switch
        {
            CosmosLab.Common.NoSqlChangeFeedMode.LatestVersion =>
                Microsoft.Azure.Cosmos.ChangeFeedMode.LatestVersion,
            CosmosLab.Common.NoSqlChangeFeedMode.AllVersionsAndDeletes =>
                Microsoft.Azure.Cosmos.ChangeFeedMode.AllVersionsAndDeletes,
            _ => throw new InvalidOperationException(
                $"Unsupported NoSQL Change Feed mode '{changeFeedMode}'.")
        };

    private static string EffectiveCheckpointMode(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? CosmosLab.Common.NoSqlChangeFeedMode.LatestVersion.ToString()
            : value;

    private bool IsCompatibleStartCheckpoint(
        NoSqlChangeFeedStartCheckpoint checkpoint,
        string feedRangeJson) =>
        checkpoint.SchemaVersion == 2 &&
        checkpoint.PageSize == pageSize &&
        checkpoint.MaxUncompressedBytes == maxPageBytes &&
        EffectiveCheckpointMode(checkpoint.ChangeFeedMode) == changeFeedMode.ToString() &&
        checkpoint.FeedRangeJson == feedRangeJson &&
        !string.IsNullOrWhiteSpace(checkpoint.ContinuationToken) &&
        checkpoint.NextPage >= 0 &&
        checkpoint.ItemCount >= 0 &&
        double.IsFinite(checkpoint.RequestCharge) &&
        checkpoint.RequestCharge >= 0;

    private async Task BindChangeFeedStartAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        int rangeIndex,
        NoSqlChangeFeedStartCheckpoint start,
        CancellationToken cancellationToken)
    {
        await checkpoints.SetCheckpointAsync(
            $"nosql:changefeed-binding:{databaseName}:{containerName}:{rangeIndex + 1:D5}",
            new NoSqlChangeFeedBindingCheckpoint(
                2, changeFeedMode.ToString(), start.FeedRangeJson, start.ContinuationToken),
            cancellationToken: cancellationToken);
        logger.Information(
            "Change Feed start bound before full export. Database={Database} " +
            "Container={Container} Range={Range} ChangeFeedMode={ChangeFeedMode}",
            databaseName, containerName, rangeIndex + 1, changeFeedMode);
    }

    private async Task<NoSqlChangeFeedStartCheckpoint> RequireBoundChangeFeedStartAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        ChangeFeedCursor cursor,
        CancellationToken cancellationToken)
    {
        var start = await ReadChangeFeedStartCheckpointAsync(
            checkpoints, databaseName, containerName, cursor.Index,
            cursor.FeedRangeJson, cancellationToken);
        if (start is not { Complete: true } ||
            start.ContinuationToken != cursor.StartContinuationToken)
        {
            throw CreateChangeFeedResumeException(
                databaseName, containerName, cursor.Index,
                "The supplied cursor does not match the bound original start.");
        }
        return start;
    }

    private static async Task<bool> HasDependentNoSqlProgressAsync(
        BackupCheckpointStore checkpoints,
        string databaseName,
        string containerName,
        int rangeIndex,
        CancellationToken cancellationToken)
    {
        var suffix = $"{databaseName}:{containerName}:{rangeIndex + 1:D5}";
        foreach (var phase in new[] { "data", "changefeed", "changefeed-position" })
        {
            var state = await checkpoints.GetCheckpointAsync<JsonElement>(
                $"nosql:{phase}:{suffix}", cancellationToken: cancellationToken);
            if (state.ValueKind != JsonValueKind.Undefined)
            {
                return true;
            }
        }
        var pagePrefix =
            $".pages/data/{databaseName}/{containerName}/range-{rangeIndex + 1:D5}/";
        if ((await checkpoints.GetFilesAsync(pagePrefix, cancellationToken)).Length != 0)
        {
            return true;
        }
        return await checkpoints.TryReuseFileAsync(
                $"data/{databaseName}/{containerName}/part-{rangeIndex + 1:D5}.json.gz",
                cancellationToken) is not null ||
            await checkpoints.TryReuseFileAsync(
                $"changefeed/{databaseName}/{containerName}/delta-{rangeIndex + 1:D5}.json.gz",
                cancellationToken) is not null;
    }

    private static bool MatchesPageSequence(
        IReadOnlyList<LocalRecoveryFile> files,
        string prefix,
        int expectedCount)
    {
        if (files.Count != expectedCount)
        {
            return false;
        }
        for (var index = 0; index < files.Count; index++)
        {
            if (files[index].RelativePath != $"{prefix}page-{index + 1:D8}.json.gz")
            {
                return false;
            }
        }
        return true;
    }

    private InvalidDataException CreateChangeFeedResumeException(
        string databaseName,
        string containerName,
        int rangeIndex,
        string reason,
        Exception? innerException = null)
    {
        var error = new InvalidDataException(
            $"Cannot safely resume Change Feed for {databaseName}/{containerName} " +
            $"range {rangeIndex + 1}. {reason} Use a new backup ID for a fresh export.",
            innerException);
        logger.Error(
            error, "Change Feed resume rejected. Database={Database} Container={Container} " +
            "Range={Range} Reason={Reason}",
            databaseName, containerName, rangeIndex + 1, reason);
        return error;
    }

    private InvalidOperationException? CreateChangeFeedReadException(
        string stage,
        string databaseName,
        string containerName,
        int rangeIndex,
        CosmosException error)
    {
        if (changeFeedMode !=
                CosmosLab.Common.NoSqlChangeFeedMode.AllVersionsAndDeletes ||
            error.StatusCode != HttpStatusCode.BadRequest)
        {
            return null;
        }
        var guidance = stage == "initialize"
            ? "Verify that Continuous Backup and the account-level All versions and deletes change feed feature are enabled and active."
            : "The saved continuation token is no longer valid within the Continuous Backup retention window; use a new backup ID to start a fresh export.";
        return new InvalidOperationException(
            $"Could not {stage} AllVersionsAndDeletes Change Feed for " +
            $"{databaseName}/{containerName} range {rangeIndex + 1}. {guidance}",
            error);
    }

    private static string ChangeFeedScope(string databaseName, string containerName, int rangeIndex) =>
        $"nosql:changefeed:{databaseName}:{containerName}:{rangeIndex + 1:D5}";

    private static string ChangeFeedPagePrefix(string databaseName, string containerName, int rangeIndex) =>
        $".pages/changefeed/{databaseName}/{containerName}/range-{rangeIndex + 1:D5}/";

    private static async Task<T[]> RunRangeTasksAsync<T>(
        int rangeCount,
        int parallelism,
        Func<int, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        var results = new T[rangeCount];
        await Parallel.ForAsync(
            0, rangeCount,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken
            },
            async (index, token) => { results[index] = await operation(index, token); });
        return results;
    }
}

public sealed record ChangeFeedCursor(
    int Index,
    string FeedRangeJson,
    string StartContinuationToken,
    double RequestCharge);

public sealed record ChangeFeedCatchUpResult(
    LocalRecoveryFile File,
    ChangeFeedPosition Position);
