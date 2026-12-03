using System.Net;
using Azure.Core;
using CosmosLab.Common;
using Microsoft.Azure.Cosmos;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class RestoreTargetReader : IRestoreTargetReader, IDisposable
{
    private readonly CloudEnvironment cloud;
    private readonly TokenCredential credential;
    private readonly ILogger logger;
    private readonly ArmThroughputMetadataService arm;
    private readonly CosmosMetadataService metadata;
    private readonly RequestChargeThrottle throttle;
    private readonly GremlinQueryExecutor queries;
    private CosmosClient? cosmosClient;
    private string? gremlinKey;
    private bool accountValidated;

    public RestoreTargetReader(
        CloudEnvironment cloud,
        TokenCredential credential,
        double maxRuPerSecond,
        ILogger logger)
    {
        this.cloud = cloud;
        this.credential = credential;
        this.logger = logger.ForContext<RestoreTargetReader>().ForContext("stage", "targetPreflight");
        arm = new ArmThroughputMetadataService(cloud, credential, this.logger);
        metadata = new CosmosMetadataService(arm, this.logger);
        throttle = new RequestChargeThrottle(maxRuPerSecond, this.logger);
        queries = new GremlinQueryExecutor(throttle, this.logger);
    }

    public async Task<RestoreTargetSnapshot> ReadAsync(
        RestoreConfiguration configuration,
        LtrApi api,
        string targetContainer,
        CancellationToken cancellationToken)
    {
        logger.Information(
            "Reading pre-created restore target. TargetAccount={TargetAccount} Database={Database} Container={Container} Api={Api}",
            configuration.Target.AccountName, configuration.Target.Database, targetContainer, api);
        var suffix = api == LtrApi.NoSql ? cloud.DocumentSuffix : cloud.GremlinSuffix;
        var endpoint = new Uri($"https://{configuration.Target.AccountName}.{suffix}/");
        var target = new LtrTarget(
            api, configuration.Target.AccountName, configuration.Target.AccountResourceId,
            endpoint, configuration.Target.Database, [targetContainer],
            new Uri(configuration.Source.BlobEndpoint), null, configuration.Source.Container,
            configuration.ManagedIdentityClientId);
        try
        {
            if (!accountValidated)
            {
                var account = await arm.ReadResourceAsync(
                    target.AccountResourceId, $"restore-target/{target.AccountName}",
                    allowNotFound: false, cancellationToken)
                    ?? throw new InvalidDataException("Target account metadata is missing.");
                var capabilities = account["properties"]?["capabilities"]?.AsArray()
                    .Select(capability => capability?["name"]?.GetValue<string>()).ToArray() ?? [];
                var isGremlin = capabilities.Contains("EnableGremlin", StringComparer.OrdinalIgnoreCase);
                if (api == LtrApi.Gremlin ? !isGremlin :
                    isGremlin || account["kind"]?.GetValue<string>() != "GlobalDocumentDB" ||
                    capabilities.Any(capability =>
                        capability is "EnableCassandra" or "EnableTable" or "EnableMongo"))
                {
                    throw new InvalidOperationException("The target account API does not match the recovery set.");
                }
                accountValidated = true;
            }

            ContainerSnapshot snapshot;
            bool hasData;
            if (api == LtrApi.NoSql)
            {
                var client = GetNoSqlClient(endpoint);
                snapshot = await metadata.ReadContainerAsync(
                    client, target, targetContainer, cancellationToken);
                await throttle.AcquireAsync(snapshot.RequestCharge, cancellationToken);
                using var iterator = client.GetContainer(target.DatabaseName, targetContainer)
                    .GetItemQueryIterator<int>(new QueryDefinition("SELECT TOP 1 VALUE 1 FROM c"),
                        requestOptions: new QueryRequestOptions
                        {
                            MaxItemCount = 1,
                            MaxConcurrency = 1,
                            PriorityLevel = PriorityLevel.Low
                        });
                hasData = false;
                while (iterator.HasMoreResults)
                {
                    var page = await iterator.ReadNextAsync(cancellationToken);
                    await throttle.AcquireAsync(page.RequestCharge, cancellationToken);
                    if (page.Count > 0)
                    {
                        hasData = true;
                        break;
                    }
                }
            }
            else
            {
                snapshot = await metadata.ReadContainerAsync(
                    null, target, targetContainer, cancellationToken);
                gremlinKey ??= await cloud.ReadGremlinKeyAsync(
                    credential, target.AccountResourceId, readOnly: true, cancellationToken);
                using var client = GremlinQueryExecutor.CreateClient(
                    endpoint.Host, target.DatabaseName, targetContainer, gremlinKey);
                var vertices = await queries.SubmitAsync<Dictionary<string, object>>(
                    client, "g.V().limit(1)", cancellationToken);
                hasData = vertices.Count != 0;
                if (!hasData)
                {
                    var edges = await queries.SubmitAsync<Dictionary<string, object>>(
                        client, "g.E().limit(1)", cancellationToken);
                    hasData = edges.Count != 0;
                }
            }
            logger.Information(
                "Restore target read completed. Container={Container} HasData={HasData}",
                targetContainer, hasData);
            return new RestoreTargetSnapshot(true, snapshot.Metadata, hasData);
        }
        catch (CosmosException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            logger.Warning(
                "Pre-created restore target was not found. Container={Container} ActivityId={ActivityId} " +
                "Diagnostics={Diagnostics}", targetContainer, error.ActivityId, error.Diagnostics);
            return new RestoreTargetSnapshot(false, null, false);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            logger.Warning("Pre-created restore target was not found. Container={Container}", targetContainer);
            return new RestoreTargetSnapshot(false, null, false);
        }
    }

    internal RestoreTargetWriter CreateWriter(RestoreConfiguration configuration, ILogger operationLogger) =>
        new(configuration, cloud, credential,
            container => GetNoSqlClient(new Uri($"https://{configuration.Target.AccountName}.{cloud.DocumentSuffix}/"))
                .GetContainer(configuration.Target.Database, container), operationLogger);

    private CosmosClient GetNoSqlClient(Uri endpoint) =>
        cosmosClient ??= new CosmosClient(endpoint.AbsoluteUri, credential, new CosmosClientOptions
        {
            ApplicationName = "CosmosLTRTool-Restore",
            ConnectionMode = ConnectionMode.Gateway
        });

    public void Dispose()
    {
        cosmosClient?.Dispose();
    }
}
