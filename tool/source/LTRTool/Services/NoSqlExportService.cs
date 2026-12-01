using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Microsoft.Azure.Cosmos;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class NoSqlExportService
{
    private readonly RequestChargeThrottle throttle;
    private readonly CosmosMetadataService metadata;
    private readonly ILogger logger;

    public NoSqlExportService(
        RequestChargeThrottle throttle,
        CosmosMetadataService metadata,
        ILogger logger)
    {
        this.throttle = throttle;
        this.metadata = metadata;
        this.logger = logger.ForContext<NoSqlExportService>();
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
        var warnings = new List<string>
        {
            "NoSQL sealing uses LatestVersion Change Feed; delete operations require All Versions and Deletes and are not captured in this recovery-set format yet."
        };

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
                workRoot,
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
                result.ChangeFeedPositions.Length == 0 ? "NotRequested" : "LatestVersion",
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
        string workRoot,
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

        var cursors = new ConcurrentDictionary<string, ChangeFeedCursor>();
        if (options.ChangeFeedCatchUpSeconds > 0)
        {
            await Parallel.ForEachAsync(
                ranges.Select((range, index) => (range, index)),
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = options.Parallelism
                },
                async (entry, token) =>
                {
                    var cursor = await CaptureChangeFeedStartAsync(
                        container,
                        entry.range,
                        entry.index,
                        target,
                        containerName,
                        checkpoints,
                        token);
                    cursors[cursor.FeedRangeJson] = cursor;
                });
        }

        var exportTasks = ranges.Select((range, index) =>
            new Func<Task<FeedRangeExportResult>>(() =>
                ExportFeedRangeAsync(
                    container,
                    range,
                    index,
                    target,
                    containerName,
                    workRoot,
                    checkpoints,
                    cancellationToken)));
        var rangeResults = await RunConcurrentAsync(exportTasks, options.Parallelism, cancellationToken);

        var files = rangeResults.Select(result => result.File).ToList();
        var changeFeedPositions = new List<ChangeFeedPosition>();
        var catchUpTasks = cursors.Values
            .OrderBy(cursor => cursor.Index)
            .Select(cursor => new Func<Task<ChangeFeedCatchUpResult>>(() =>
                CatchUpChangeFeedAsync(
                    container,
                    cursor,
                    target,
                    containerName,
                    options,
                    workRoot,
                    checkpoints,
                    cancellationToken)));
        var catchUpResults = await RunConcurrentAsync(
            catchUpTasks, options.Parallelism, cancellationToken);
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

    private async Task<FeedRangeExportResult> ExportFeedRangeAsync(
        Container container,
        FeedRange range,
        int rangeIndex,
        LtrTarget target,
        string containerName,
        string workRoot,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        var relativePath = $"data/{target.DatabaseName}/{containerName}/part-{rangeIndex + 1:D5}.json.gz";
        if (await checkpoints.TryReuseFileAsync(relativePath, cancellationToken) is { } existing)
        {
            return new FeedRangeExportResult(range.ToJsonString(), existing);
        }
        var feedRangeJson = range.ToJsonString();
        var scope = $"nosql:data:{target.DatabaseName}:{containerName}:{rangeIndex + 1:D5}";
        var pagePrefix =
            $".pages/data/{target.DatabaseName}/{containerName}/range-{rangeIndex + 1:D5}/";
        var state = await checkpoints.GetCheckpointAsync<NoSqlPageCheckpoint>(scope,
            cancellationToken: cancellationToken);
        var pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
        if (state is not null &&
            (state.SchemaVersion != 1 ||
             state.FeedRangeJson != feedRangeJson ||
             state.NextPage != pageFiles.Length))
        {
            await checkpoints.ResetAsync(scope, pagePrefix, cancellationToken);
            state = null;
            pageFiles = [];
        }
        state ??= new NoSqlPageCheckpoint(
            1, feedRangeJson, null, 0, 0, 0, false);
        var localPath = Path.Combine(workRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        while (!state.Complete)
        {
            using var iterator = container.GetItemQueryIterator<JsonObject>(
                range,
                new QueryDefinition("SELECT * FROM c"),
                continuationToken: state.ContinuationToken,
                requestOptions: new QueryRequestOptions
                {
                    MaxItemCount = 500,
                    PopulateIndexMetrics = true,
                    PriorityLevel = PriorityLevel.Low
                });
            try
            {
                var page = await iterator.ReadNextAsync(cancellationToken);
                await throttle.AcquireAsync(page.RequestCharge, cancellationToken);
                var lines = page.Select(item => item.ToJsonString()).ToArray();
                var pagePath = $"{pagePrefix}page-{state.NextPage + 1:D8}.json.gz";
                var pageLocalPath = Path.Combine(
                    workRoot, pagePath.Replace('/', Path.DirectorySeparatorChar));
                await GzipJsonLines.WriteAtomicallyAsync(
                    pageLocalPath, lines, cancellationToken);
                var pageFile = await FileIntegrity.CreateRecordAsync(
                    pagePath, workRoot, lines.LongLength, page.RequestCharge, cancellationToken);
                var next = new NoSqlPageCheckpoint(
                    1,
                    feedRangeJson,
                    page.ContinuationToken,
                    state.NextPage + 1,
                    state.ItemCount + lines.LongLength,
                    state.RequestCharge + page.RequestCharge,
                    !iterator.HasMoreResults);
                await checkpoints.RecordFileAndCheckpointAsync(
                    pageFile, scope, next, cancellationToken: cancellationToken);
                state = next;
                logger.Information(
                    "NoSQL export page checkpointed. Database={Database} Container={Container} " +
                    "Range={Range} Page={Page} Items={Items} RequestCharge={RequestCharge}",
                    target.DatabaseName, containerName, rangeIndex + 1,
                    state.NextPage, lines.LongLength, page.RequestCharge);
                if (next.Complete)
                {
                    break;
                }
            }
            catch (CosmosException error)
            {
                logger.Error(error,
                    "NoSQL Feed Range export failed for {Database}/{Container} range={Range}. Status={Status} ActivityId={ActivityId} RequestCharge={RequestCharge} Diagnostics={Diagnostics}",
                    target.DatabaseName, containerName, rangeIndex + 1,
                    error.StatusCode, error.ActivityId, error.RequestCharge, error.Diagnostics);
                throw;
            }
        }
        pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
        if (pageFiles.Length != state.NextPage)
        {
            throw new InvalidDataException(
                $"NoSQL checkpoint page count mismatch for {target.DatabaseName}/{containerName} range {rangeIndex + 1}.");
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
            rangeIndex + 1, target.DatabaseName, containerName, state.ItemCount, fileRecord.ByteCount,
            state.RequestCharge, fileRecord.Sha256);
        return new FeedRangeExportResult(feedRangeJson, fileRecord);
    }

    private async Task<ChangeFeedCursor> CaptureChangeFeedStartAsync(
        Container container,
        FeedRange range,
        int index,
        LtrTarget target,
        string containerName,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        var scope = $"nosql:changefeed-start:{target.DatabaseName}:{containerName}:{index + 1:D5}";
        var saved = await checkpoints.GetCheckpointAsync<NoSqlChangeFeedStartCheckpoint>(
            scope, cancellationToken: cancellationToken);
        var feedRangeJson = range.ToJsonString();
        if (saved is not null)
        {
            if (saved.SchemaVersion != 1 || saved.FeedRangeJson != feedRangeJson)
            {
                throw new InvalidOperationException(
                    "The saved Change Feed cursor belongs to a different Feed Range.");
            }
            logger.Information(
                "Change Feed start cursor resumed. Database={Database} Container={Container} Range={Range}",
                target.DatabaseName, containerName, index + 1);
            return new ChangeFeedCursor(
                index, saved.FeedRangeJson, saved.ContinuationToken,
                saved.InitialDocuments, saved.RequestCharge);
        }
        using var iterator = container.GetChangeFeedStreamIterator(
            ChangeFeedStartFrom.Now(range),
            ChangeFeedMode.LatestVersion,
            new ChangeFeedRequestOptions { PageSizeHint = 500 });
        var documents = new List<string>();
        double requestCharge = 0;
        while (true)
        {
            ResponseMessage response;
            try
            {
                response = await iterator.ReadNextAsync(cancellationToken);
            }
            catch (CosmosException error)
            {
                logger.Error(error,
                    "Could not initialize Change Feed cursor for {Database}/{Container} range={Range}. Status={Status} ActivityId={ActivityId} Diagnostics={Diagnostics}",
                    target.DatabaseName, containerName, index + 1,
                    error.StatusCode, error.ActivityId, error.Diagnostics);
                throw;
            }
            using (response)
            {
                var charge = response.Headers.RequestCharge;
                await throttle.AcquireAsync(charge, cancellationToken);
                requestCharge += charge;
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    if (string.IsNullOrWhiteSpace(response.ContinuationToken))
                    {
                        throw new InvalidDataException(
                            $"Change Feed range {index + 1} did not return a start continuation token.");
                    }
                    var cursor = new ChangeFeedCursor(
                        index, feedRangeJson, response.ContinuationToken,
                        documents, requestCharge);
                    await checkpoints.SetCheckpointAsync(
                        scope,
                        new NoSqlChangeFeedStartCheckpoint(
                            1,
                            cursor.FeedRangeJson,
                            cursor.StartContinuationToken,
                            [.. documents],
                            cursor.RequestCharge),
                        cancellationToken: cancellationToken);
                    logger.Information(
                        "Change Feed start cursor checkpointed. Database={Database} Container={Container} Range={Range} Changes={ChangeCount}",
                        target.DatabaseName, containerName, index + 1, documents.Count);
                    return cursor;
                }
                response.EnsureSuccessStatusCode();
                documents.AddRange(await ReadChangeFeedDocumentsAsync(response));
            }
        }
    }

    private async Task<ChangeFeedCatchUpResult> CatchUpChangeFeedAsync(
        Container container,
        ChangeFeedCursor cursor,
        LtrTarget target,
        string containerName,
        LtrOptions options,
        string workRoot,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        var relativePath = $"changefeed/{target.DatabaseName}/{containerName}/delta-{cursor.Index + 1:D5}.json.gz";
        if (await checkpoints.TryReuseFileAsync(relativePath, cancellationToken) is { } existing)
        {
            var savedPosition = await checkpoints.GetCheckpointAsync<ChangeFeedPosition>(
                $"nosql:changefeed-position:{target.DatabaseName}:{containerName}:{cursor.Index + 1:D5}",
                cancellationToken: cancellationToken);
            return new ChangeFeedCatchUpResult(
                existing,
                savedPosition ?? throw new InvalidDataException(
                    "A completed Change Feed file is missing its persisted position."));
        }

        var scope = $"nosql:changefeed:{target.DatabaseName}:{containerName}:{cursor.Index + 1:D5}";
        var positionScope =
            $"nosql:changefeed-position:{target.DatabaseName}:{containerName}:{cursor.Index + 1:D5}";
        var pagePrefix =
            $".pages/changefeed/{target.DatabaseName}/{containerName}/range-{cursor.Index + 1:D5}/";
        var state = await checkpoints.GetCheckpointAsync<NoSqlChangeFeedCheckpoint>(
            scope, cancellationToken: cancellationToken);
        var pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
        if (state is not null &&
            (state.SchemaVersion != 1 ||
             state.StartContinuationToken != cursor.StartContinuationToken ||
             state.NextPage != pageFiles.Length))
        {
            await checkpoints.ResetAsync(scope, pagePrefix, cancellationToken);
            state = null;
            pageFiles = [];
        }
        state ??= new NoSqlChangeFeedCheckpoint(
            1, cursor.StartContinuationToken, cursor.StartContinuationToken,
            0, 0, cursor.RequestCharge, false);
        if (!state.Complete && state.NextPage == 0 && cursor.InitialDocuments.Count != 0)
        {
            var pagePath = $"{pagePrefix}page-00000001.json.gz";
            var pageLocalPath = Path.Combine(
                workRoot, pagePath.Replace('/', Path.DirectorySeparatorChar));
            await GzipJsonLines.WriteAtomicallyAsync(
                pageLocalPath, cursor.InitialDocuments, cancellationToken);
            var initialFile = await FileIntegrity.CreateRecordAsync(
                pagePath, workRoot, cursor.InitialDocuments.Count, cursor.RequestCharge,
                cancellationToken);
            state = state with
            {
                NextPage = 1,
                ItemCount = cursor.InitialDocuments.Count
            };
            await checkpoints.RecordFileAndCheckpointAsync(
                initialFile, scope, state, cancellationToken: cancellationToken);
        }

        var continuation = state.EndContinuationToken ?? state.StartContinuationToken;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(options.ChangeFeedCatchUpSeconds);
        while (!state.Complete && DateTimeOffset.UtcNow < deadline)
        {
            using var iterator = container.GetChangeFeedStreamIterator(
                ChangeFeedStartFrom.ContinuationToken(continuation),
                ChangeFeedMode.LatestVersion,
                new ChangeFeedRequestOptions { PageSizeHint = 500 });
            ResponseMessage response;
            try
            {
                response = await iterator.ReadNextAsync(cancellationToken);
            }
            catch (CosmosException error)
            {
                logger.Error(error,
                    "Change Feed sealing failed for {Database}/{Container} range={Range}. Status={Status} ActivityId={ActivityId} Diagnostics={Diagnostics}",
                    target.DatabaseName, containerName, cursor.Index + 1,
                    error.StatusCode, error.ActivityId, error.Diagnostics);
                throw;
            }
            using (response)
            {
                var charge = response.Headers.RequestCharge;
                await throttle.AcquireAsync(charge, cancellationToken);
                var requestCharge = state.RequestCharge + charge;
                if (!string.IsNullOrWhiteSpace(response.ContinuationToken))
                {
                    continuation = response.ContinuationToken;
                }
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    state = state with
                    {
                        EndContinuationToken = continuation,
                        RequestCharge = requestCharge,
                        Complete = true
                    };
                    await checkpoints.SetCheckpointAsync(
                        scope, state, cancellationToken: cancellationToken);
                    break;
                }
                response.EnsureSuccessStatusCode();
                var lines = await ReadChangeFeedDocumentsAsync(response);
                if (lines.Count == 0)
                {
                    state = state with
                    {
                        EndContinuationToken = continuation,
                        RequestCharge = requestCharge
                    };
                    await checkpoints.SetCheckpointAsync(
                        scope, state, cancellationToken: cancellationToken);
                    continue;
                }
                var pagePath = $"{pagePrefix}page-{state.NextPage + 1:D8}.json.gz";
                var pageLocalPath = Path.Combine(
                    workRoot, pagePath.Replace('/', Path.DirectorySeparatorChar));
                await GzipJsonLines.WriteAtomicallyAsync(
                    pageLocalPath, lines, cancellationToken);
                var pageFile = await FileIntegrity.CreateRecordAsync(
                    pagePath, workRoot, lines.Count, charge, cancellationToken);
                state = state with
                {
                    EndContinuationToken = continuation,
                    NextPage = state.NextPage + 1,
                    ItemCount = state.ItemCount + lines.Count,
                    RequestCharge = requestCharge
                };
                await checkpoints.RecordFileAndCheckpointAsync(
                    pageFile, scope, state, cancellationToken: cancellationToken);
                logger.Information(
                    "Change Feed page checkpointed. Database={Database} Container={Container} " +
                    "Range={Range} Page={Page} Changes={ChangeCount} RequestCharge={RequestCharge}",
                    target.DatabaseName, containerName, cursor.Index + 1,
                    state.NextPage, lines.Count, charge);
            }
        }
        if (!state.Complete)
        {
            throw new TimeoutException(
                $"Change Feed did not catch up for {target.DatabaseName}/{containerName} range {cursor.Index + 1} within {options.ChangeFeedCatchUpSeconds} seconds.");
        }

        pageFiles = await checkpoints.GetFilesAsync(pagePrefix, cancellationToken);
        if (pageFiles.Length != state.NextPage)
        {
            throw new InvalidDataException(
                $"Change Feed checkpoint page count mismatch for {target.DatabaseName}/{containerName} range {cursor.Index + 1}.");
        }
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
            target.DatabaseName,
            containerName,
            cursor.FeedRangeJson,
            cursor.StartContinuationToken,
            state.EndContinuationToken ?? continuation,
            state.ItemCount,
            state.RequestCharge);
        await checkpoints.RecordFileAndCheckpointAsync(
            file, positionScope, position, cancellationToken: cancellationToken);
        logger.Information(
            "Change Feed sealing checkpoint completed. Database={Database} Container={Container} " +
            "Range={Range} Changes={ChangeCount} RequestCharge={RequestCharge}",
            target.DatabaseName, containerName, cursor.Index + 1,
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

    private static async Task<IReadOnlyList<string>> ReadChangeFeedDocumentsAsync(
        ResponseMessage response)
    {
        if (response.Content is null)
        {
            return [];
        }
        using var document = await JsonDocument.ParseAsync(response.Content);
        if (!document.RootElement.TryGetProperty("Documents", out var documents) ||
            documents.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Change Feed response did not contain a Documents array.");
        }
        return documents.EnumerateArray()
            .Select(item => item.GetRawText())
            .ToArray();
    }

    private static async Task<T[]> RunConcurrentAsync<T>(
        IEnumerable<Func<Task<T>>> operations,
        int parallelism,
        CancellationToken cancellationToken)
    {
        using var semaphore = new SemaphoreSlim(parallelism, parallelism);
        var wrapped = operations.Select(async operation =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                return await operation();
            }
            finally
            {
                semaphore.Release();
            }
        });
        return await Task.WhenAll(wrapped);
    }
}

public sealed record ChangeFeedCursor(
    int Index,
    string FeedRangeJson,
    string StartContinuationToken,
    IReadOnlyList<string> InitialDocuments,
    double RequestCharge);

public sealed record ChangeFeedCatchUpResult(
    LocalRecoveryFile File,
    ChangeFeedPosition Position);
