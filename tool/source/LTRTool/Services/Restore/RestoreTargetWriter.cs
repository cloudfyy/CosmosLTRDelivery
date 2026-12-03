using System.Net;
using System.Text.Json;
using Azure.Core;
using CosmosLab.Common;
using Gremlin.Net.Driver;
using Gremlin.Net.Driver.Exceptions;
using Microsoft.Azure.Cosmos;
using Serilog;

namespace CosmosLab.LTRTool;

internal sealed class RestoreTargetWriter(
    RestoreConfiguration configuration,
    CloudEnvironment cloud,
    TokenCredential credential,
    Func<string, Container> getNoSqlContainer,
    ILogger logger) : IRestoreTargetWriter, IDisposable
{
    private readonly RequestChargeThrottle throttle = new(
        configuration.MaxRuPerSecond, logger.ForContext("stage", "apply"));
    private string? gremlinKey;
    private string? connectedGraph;
    private GremlinClient? gremlinClient;

    public async Task CreateAsync(
        RestoreResourcePlan resource,
        string kind,
        JsonElement record,
        CancellationToken cancellationToken)
    {
        if (kind == "item")
        {
            try
            {
                var container = getNoSqlContainer(resource.TargetContainer);
                using var body = CreateDocumentBody(record);
                using var response = await container.CreateItemStreamAsync(
                    body, BuildPartitionKey(record, resource.PartitionKeyPaths),
                    new ItemRequestOptions { EnableContentResponseOnWrite = false },
                    cancellationToken);
                await throttle.AcquireAsync(response.Headers.RequestCharge, cancellationToken);
                response.EnsureSuccessStatusCode();
            }
            catch (CosmosException error)
            {
                throw NoSqlFailure(resource.TargetContainer, "create", error.StatusCode,
                    error.ActivityId, error.Diagnostics);
            }
            return;
        }

        var mutation = GremlinRestoreMutation.Build(record, kind, resource.PartitionKeyPaths.Single());
        var client = await GetGraphAsync(resource.TargetContainer, cancellationToken);
        try
        {
            // Do not retry an ambiguous Gremlin mutation timeout.
            var result = await client.SubmitAsync<Dictionary<string, object>>(mutation.Query, mutation.Bindings)
                .WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            await throttle.AcquireAsync(GremlinQueryExecutor.ReadRequestCharge(result), cancellationToken);
            if (result.Count != 1 ||
                !result.Single().TryGetValue("id", out var id) ||
                id is not string createdId ||
                createdId != record.GetProperty("id").GetString())
            {
                throw new InvalidDataException(
                    $"Gremlin {kind} create did not acknowledge the expected record in '{resource.TargetContainer}'.");
            }
        }
        catch (ResponseException error)
        {
            logger.Error(
                "Gremlin restore mutation failed. Graph={Graph} Kind={Kind} Status={Status}",
                resource.TargetContainer, kind, error.StatusCode);
            throw new InvalidOperationException(
                $"Gremlin {kind} create failed in '{resource.TargetContainer}' (status {error.StatusCode}).");
        }
    }

    public async Task<RestoreTargetCounts> CountAsync(
        LtrApi api,
        string targetContainer,
        CancellationToken cancellationToken)
    {
        if (api == LtrApi.NoSql)
        {
            try
            {
                using var query = getNoSqlContainer(targetContainer)
                    .GetItemQueryIterator<long>(new QueryDefinition("SELECT VALUE COUNT(1) FROM c"));
                long? total = null;
                while (query.HasMoreResults)
                {
                    var page = await query.ReadNextAsync(cancellationToken);
                    await throttle.AcquireAsync(page.RequestCharge, cancellationToken);
                    foreach (var count in page)
                    {
                        if (total.HasValue || count < 0)
                        {
                            throw new InvalidDataException("NoSQL count did not return one nonnegative total.");
                        }
                        total = count;
                    }
                }
                return new RestoreTargetCounts(
                    total ?? throw new InvalidDataException("NoSQL count did not return a total."), 0, 0);
            }
            catch (CosmosException error)
            {
                throw NoSqlFailure(targetContainer, "count", error.StatusCode,
                    error.ActivityId, error.Diagnostics);
            }
        }

        var client = await GetGraphAsync(targetContainer, cancellationToken);
        var queries = new GremlinQueryExecutor(throttle, logger);
        try
        {
            var vertices = await queries.SubmitAsync<long>(client, "g.V().count()", cancellationToken);
            var edges = await queries.SubmitAsync<long>(client, "g.E().count()", cancellationToken);
            if (vertices.Count != 1 || edges.Count != 1 || vertices.Single() < 0 || edges.Single() < 0)
            {
                throw new InvalidDataException("Gremlin count did not return one nonnegative total per kind.");
            }
            return new RestoreTargetCounts(0, vertices.Single(), edges.Single());
        }
        catch (ResponseException error)
        {
            logger.Error(
                "Gremlin restore readback failed. Graph={Graph} Status={Status}",
                targetContainer, error.StatusCode);
            throw new InvalidOperationException(
                $"Gremlin count failed in '{targetContainer}' (status {error.StatusCode}).");
        }
    }

    internal static PartitionKey BuildPartitionKey(JsonElement document, IEnumerable<string> paths)
    {
        var builder = new PartitionKeyBuilder();
        foreach (var path in paths)
        {
            _ = RestoreDataInspector.ReadPath(document, path) switch
            {
                { ValueKind: JsonValueKind.Undefined } => builder.AddNoneType(),
                { ValueKind: JsonValueKind.Null } => builder.AddNullValue(),
                { ValueKind: JsonValueKind.String } value => builder.Add(value.GetString()),
                { ValueKind: JsonValueKind.True } => builder.Add(true),
                { ValueKind: JsonValueKind.False } => builder.Add(false),
                { ValueKind: JsonValueKind.Number } value
                    when value.TryGetDouble(out var number) && double.IsFinite(number) => builder.Add(number),
                _ => throw new InvalidDataException("NoSQL Apply requires scalar partition-key values.")
            };
        }
        return builder.Build();
    }

    internal static MemoryStream CreateDocumentBody(JsonElement document)
    {
        var body = new MemoryStream();
        try
        {
            using (var json = new Utf8JsonWriter(body))
            {
                json.WriteStartObject();
                foreach (var property in document.EnumerateObject())
                {
                    if (property.Name is not ("_rid" or "_self" or "_etag" or "_attachments" or "_ts"))
                    {
                        property.WriteTo(json);
                    }
                }
                json.WriteEndObject();
            }
            body.Position = 0;
            return body;
        }
        catch
        {
            body.Dispose();
            throw;
        }
    }

    private async Task<GremlinClient> GetGraphAsync(string graph, CancellationToken cancellationToken)
    {
        if (gremlinClient is not null && connectedGraph == graph)
        {
            return gremlinClient;
        }
        gremlinKey ??= await cloud.ReadGremlinKeyAsync(
            credential, configuration.Target.AccountResourceId, cancellationToken: cancellationToken);
        gremlinClient?.Dispose();
        gremlinClient = null;
        gremlinClient = GremlinQueryExecutor.CreateClient(
            $"{configuration.Target.AccountName}.{cloud.GremlinSuffix}",
            configuration.Target.Database, graph, gremlinKey);
        connectedGraph = graph;
        return gremlinClient;
    }

    private InvalidOperationException NoSqlFailure(
        string resource, string action, HttpStatusCode status, string activityId, CosmosDiagnostics diagnostics)
    {
        logger.Error(
            "NoSQL restore request failed. Container={Container} Action={Action} " +
            "Status={Status} ActivityId={ActivityId} Diagnostics={Diagnostics}",
            resource, action, status, activityId, diagnostics);
        return new InvalidOperationException(
            $"NoSQL {action} failed in '{resource}' (status {status}, activity {activityId}).");
    }

    public void Dispose() => gremlinClient?.Dispose();
}
