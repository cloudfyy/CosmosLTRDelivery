using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class RestoreDataInspector : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ILogger logger;
    private readonly bool capturePayloads;
    private SqliteTransaction? transaction;

    public RestoreDataInspector(string indexPath, ILogger logger, bool capturePayloads = false)
    {
        this.logger = logger.ForContext<RestoreDataInspector>();
        this.capturePayloads = capturePayloads;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(indexPath))!);
        using (new FileStream(indexPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = indexPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA temp_store=FILE;
                PRAGMA cache_size=-8192;
                CREATE TABLE identities(
                    resource TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    partition_key TEXT NOT NULL,
                    id TEXT NOT NULL,
                    label TEXT NOT NULL,
                    payload TEXT,
                    PRIMARY KEY(resource, kind, partition_key, id));
                CREATE INDEX vertex_lookup ON identities(resource, kind, id, label);
                """;
            command.ExecuteNonQuery();
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Task<RestoreDataInspection> InspectAsync(
        ValidatedRecoverySet recoverySet,
        ContainerRecoveryMetadata container,
        CancellationToken cancellationToken = default) =>
        InspectAsync(
            recoverySet.Manifest, recoverySet.Files, container,
            ReadPartitionKeyPaths(container.ContainerProperties), cancellationToken);

    internal Task<RestoreDataInspection> InspectBackupAsync(
        RecoveryManifest manifest,
        IReadOnlyDictionary<string, string> localFiles,
        ContainerRecoveryMetadata container,
        CancellationToken cancellationToken)
    {
        // Gremlin ARM metadata can omit the partition-key version; local graph checks only need the path.
        var paths = container.Api == nameof(LtrApi.Gremlin)
            ? new[] { $"/{GremlinRecoveryFormat.PartitionKeyProperty(container.ContainerProperties)}" }
            : ReadPartitionKeyPaths(container.ContainerProperties);
        return InspectAsync(manifest, localFiles, container, paths, cancellationToken);
    }

    private async Task<RestoreDataInspection> InspectAsync(
        RecoveryManifest manifest,
        IReadOnlyDictionary<string, string> localFiles,
        ContainerRecoveryMetadata container,
        string[] paths,
        CancellationToken cancellationToken)
    {
        logger.Information(
            "Inspecting recovery records. Database={Database} Container={Container} Api={Api}",
            container.Database, container.Container, container.Api);
        var dataPrefix = $"data/{container.Database}/{container.Container}/";
        var deltaPrefix = $"changefeed/{container.Database}/{container.Container}/";
        var data = manifest.Files.Where(file =>
            file.Path.StartsWith(dataPrefix, StringComparison.Ordinal))
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        var delta = manifest.Files.Where(file =>
            file.Path.StartsWith(deltaPrefix, StringComparison.Ordinal))
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        var expiringTtl = IsPositive(container.ContainerProperties["defaultTtl"]);
        long baseRecords = 0;
        long deltaRecords = 0;
        long vertices = 0;
        long edges = 0;
        var vertexCountsByLabel = new Dictionary<string, long>(StringComparer.Ordinal);
        var edgeCountsByLabel = new Dictionary<string, long>(StringComparer.Ordinal);
        using var currentTransaction = connection.BeginTransaction();
        transaction = currentTransaction;
        try
        {
            if (container.Api == "NoSql")
            {
                if (data.Length == 0 || data.Any(file =>
                        !IsPartFile(file.Path[dataPrefix.Length..], "part-")) ||
                    delta.Any(file => !IsPartFile(file.Path[deltaPrefix.Length..], "delta-")))
                {
                    throw new InvalidDataException("NoSQL data/delta filenames do not match schema version 1.");
                }
                var positions = manifest.ChangeFeedPositions.Where(position =>
                    position.Database == container.Database && position.Container == container.Container).ToArray();
                var changeFeedModeValid = container.ChangeFeedMode is
                    "LatestVersion" or "AllVersionsAndDeletes";
                if (container.ChangeFeedSealed
                        ? !changeFeedModeValid || positions.Length != delta.Length
                        : delta.Length != 0 || positions.Length != 0)
                {
                    throw new InvalidDataException("NoSQL Change Feed files and sealing metadata disagree.");
                }
                foreach (var file in data.Concat(delta))
                {
                    var isDelta = file.Path.StartsWith(deltaPrefix, StringComparison.Ordinal);
                    var count = await ScanAsync(localFiles, file, item =>
                    {
                        if (isDelta &&
                            container.ChangeFeedMode == "AllVersionsAndDeletes")
                        {
                            var change = NoSqlChangeFeedEvent.Parse(item);
                            if (change.OperationType == NoSqlChangeFeedOperation.Delete)
                            {
                                var deleteKey = ReadChangeFeedDeleteKey(
                                    paths, change.PartitionKey!.Value);
                                Delete(
                                    container.Container, "item", deleteKey, change.Id!);
                                expiringTtl |= change.IsTimeToLiveExpired;
                                return;
                            }
                            item = change.Current!.Value;
                        }
                        var id = RequiredString(item, "id");
                        var key = JsonSerializer.Serialize(paths.Select(path =>
                            ScalarKey(ReadPath(item, path))).ToArray());
                        if (!Insert(container.Container, "item", key, id, "", item, overlay: isDelta) && !isDelta)
                        {
                            throw new InvalidDataException("Duplicate id and partition key in the full export.");
                        }
                        expiringTtl |= HasPositiveTtl(item);
                    }, cancellationToken);
                    if (isDelta)
                    {
                        deltaRecords += count;
                    }
                    else
                    {
                        baseRecords += count;
                    }
                }
                if (baseRecords != container.ItemCount ||
                    positions.Sum(position => position.ChangeCount) != deltaRecords)
                {
                    throw new InvalidDataException("NoSQL record counts disagree with the recovery metadata.");
                }
            }
            else
            {
                var vertexPrefix = $"{dataPrefix}vertices/";
                var edgePrefix = $"{dataPrefix}edges/";
                var vertexFiles = data.Where(file =>
                    file.Path.StartsWith(vertexPrefix, StringComparison.Ordinal)).ToArray();
                var edgeFiles = data.Where(file =>
                    file.Path.StartsWith(edgePrefix, StringComparison.Ordinal)).ToArray();
                if (paths.Length != 1 || SplitPath(paths[0]).Length != 1 ||
                    delta.Length != 0 || vertexFiles.Length + edgeFiles.Length != data.Length ||
                    vertexFiles.Any(file =>
                        !IsPartFile(file.Path[vertexPrefix.Length..], "part-")) ||
                    edgeFiles.Any(file =>
                        !IsPartFile(file.Path[edgePrefix.Length..], "part-")))
                {
                    throw new InvalidDataException(
                        "Gremlin requires one top-level partition key and schema-v2 vertex/edge files.");
                }
                vertices = await ScanManyAsync(localFiles, vertexFiles, vertex =>
                {
                    ValidateGraphRecord(vertex, "vertex");
                    ValidateGraphProperties(vertex, vertex: true);
                    var id = RequiredString(vertex, "id");
                    var label = RequiredString(vertex, "label");
                    var key = ScalarKey(RequiredProperty(vertex, "partitionKey"));
                    IncrementLabel(vertexCountsByLabel, label);
                    if (capturePayloads)
                    {
                        _ = GremlinRestoreMutation.Build(vertex, "vertex", paths[0]);
                    }
                    if (!Insert(container.Container, "vertex", key, id, label, vertex))
                    {
                        throw new InvalidDataException("Duplicate Gremlin vertex identity.");
                    }
                    expiringTtl |= HasPositiveGraphTtl(vertex);
                }, cancellationToken);
                edges = await ScanManyAsync(localFiles, edgeFiles, edge =>
                {
                    ValidateGraphRecord(edge, "edge");
                    ValidateGraphProperties(edge, vertex: false);
                    var id = RequiredString(edge, "id");
                    var label = RequiredString(edge, "label");
                    IncrementLabel(edgeCountsByLabel, label);
                    var outVertex = RequiredEndpoint(edge, "outVertex");
                    var inVertex = RequiredEndpoint(edge, "inVertex");
                    var outKey = ResolveVertex(
                        container.Container, outVertex.Id, outVertex.PartitionKey, outVertex.Label);
                    _ = ResolveVertex(
                        container.Container, inVertex.Id, inVertex.PartitionKey, inVertex.Label);
                    if (capturePayloads)
                    {
                        _ = GremlinRestoreMutation.Build(edge, "edge", paths[0]);
                    }
                    if (!Insert(container.Container, "edge", outKey, id, label, edge))
                    {
                        throw new InvalidDataException("Duplicate Gremlin edge identity.");
                    }
                    expiringTtl |= HasPositiveGraphTtl(edge);
                }, cancellationToken);
                baseRecords = vertices + edges;
                if (baseRecords != container.ItemCount)
                {
                    throw new InvalidDataException("Gremlin record counts disagree with the recovery metadata.");
                }
                if (container.GremlinStatistics is null ||
                    container.GremlinStatistics.VertexCount != vertices ||
                    container.GremlinStatistics.EdgeCount != edges ||
                    !DictionaryEquals(
                        container.GremlinStatistics.VertexCountsByLabel,
                        vertexCountsByLabel) ||
                    !DictionaryEquals(
                        container.GremlinStatistics.EdgeCountsByLabel,
                        edgeCountsByLabel))
                {
                    throw new InvalidDataException(
                        "Gremlin vertex/edge counts are missing or disagree with the recovery metadata.");
                }
            }
            var expectedDocuments = Count(container.Container, "item");
            currentTransaction.Commit();
            logger.Information(
                "Recovery records inspected. Container={Container} BaseRecords={BaseRecords} " +
                "DeltaRecords={DeltaRecords} Documents={Documents} Vertices={Vertices} Edges={Edges}",
                container.Container, baseRecords, deltaRecords, expectedDocuments, vertices, edges);
            return new RestoreDataInspection(
                paths, baseRecords, deltaRecords, expectedDocuments, vertices, edges, expiringTtl);
        }
        finally
        {
            transaction = null;
        }
    }

    public static string[] ReadPartitionKeyPaths(JsonObject metadata)
    {
        if (metadata["partitionKey"] is not JsonObject definition ||
            definition["paths"] is not JsonArray pathArray || pathArray.Count == 0 ||
            definition["kind"] is not JsonValue kindValue ||
            !kindValue.TryGetValue<string>(out var kind) || kind is not ("Hash" or "MultiHash"))
        {
            throw new InvalidDataException("Partition-key paths or kind are missing or unsupported.");
        }
        var paths = pathArray.Select(path =>
            path is JsonValue value && value.TryGetValue<string>(out var text) ? text :
                throw new InvalidDataException("Missing partition-key path.")).ToArray();
        _ = PartitionVersion(metadata);
        foreach (var path in paths)
        {
            _ = SplitPath(path);
        }
        return paths;
    }

    internal static string PartitionVersion(JsonObject metadata)
    {
        var value = metadata["partitionKey"]?["version"]?.ToString();
        if (value is null || value.TrimStart('V', 'v') is not ("1" or "2"))
        {
            throw new InvalidDataException("Partition-key version is missing or unsupported.");
        }
        return value.TrimStart('V', 'v');
    }

    private static async Task<long> ScanAsync(
        IReadOnlyDictionary<string, string> localFiles,
        RecoveryFile file,
        Action<JsonElement> inspect,
        CancellationToken cancellationToken)
    {
        long lineNumber = 0;
        await foreach (var line in GzipJsonLines.ReadLinesAsync(
            localFiles[file.Path], cancellationToken))
        {
            lineNumber++;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("Each recovery record must be a JSON object.");
                }
                inspect(document.RootElement);
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    $"Invalid JSON in '{file.Path}' at line {lineNumber}.");
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException(
                    $"{error.Message} File='{file.Path}', line={lineNumber}.");
            }
        }
        if (lineNumber != file.ItemCount)
        {
            throw new InvalidDataException($"Record count mismatch in '{file.Path}'.");
        }
        return lineNumber;
    }

    private static async Task<long> ScanManyAsync(
        IReadOnlyDictionary<string, string> localFiles,
        IEnumerable<RecoveryFile> files,
        Action<JsonElement> inspect,
        CancellationToken cancellationToken)
    {
        long count = 0;
        foreach (var file in files)
        {
            count += await ScanAsync(localFiles, file, inspect, cancellationToken);
        }
        return count;
    }

    private bool Insert(
        string resource, string kind, string key, string id, string label,
        JsonElement record, bool overlay = false)
    {
        using var command = CreateCommand("""
            INSERT INTO identities(resource,kind,partition_key,id,label,payload)
            VALUES($resource,$kind,$key,$id,$label,$payload)
            ON CONFLICT(resource,kind,partition_key,id)
                DO UPDATE SET payload=excluded.payload WHERE $overlay;
            """);
        command.Parameters.AddWithValue("$resource", resource);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$label", label);
        command.Parameters.AddWithValue("$payload", capturePayloads ? record.GetRawText() : DBNull.Value);
        command.Parameters.AddWithValue("$overlay", capturePayloads && overlay);
        return command.ExecuteNonQuery() == 1;
    }

    internal IEnumerable<JsonElement> ReadPayloads(
        string resource, string kind, CancellationToken cancellationToken)
    {
        if (!capturePayloads)
        {
            throw new InvalidOperationException("The inspection did not prepare restore payloads.");
        }
        using var command = CreateCommand("""
            SELECT payload FROM identities WHERE resource=$resource AND kind=$kind
            ORDER BY partition_key,id;
            """);
        command.Parameters.AddWithValue("$resource", resource);
        command.Parameters.AddWithValue("$kind", kind);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var record = JsonDocument.Parse(reader.GetString(0));
            yield return record.RootElement;
        }
    }

    private void Delete(string resource, string kind, string key, string id)
    {
        using var command = CreateCommand("""
            DELETE FROM identities
            WHERE resource=$resource AND kind=$kind AND partition_key=$key AND id=$id;
            """);
        command.Parameters.AddWithValue("$resource", resource);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private string ResolveVertex(string resource, string id, string? key, string? label)
    {
        using var command = CreateCommand("""
            SELECT partition_key FROM identities
            WHERE resource=$resource AND kind='vertex' AND id=$id
                AND ($key IS NULL OR partition_key=$key)
                AND ($label IS NULL OR label=$label)
            LIMIT 2;
            """);
        command.Parameters.AddWithValue("$resource", resource);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$key", (object?)key ?? DBNull.Value);
        command.Parameters.AddWithValue("$label", (object?)label ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new InvalidDataException("A Gremlin edge references a missing vertex.");
        }
        var result = reader.GetString(0);
        if (reader.Read())
        {
            throw new InvalidDataException(
                "A Gremlin edge endpoint is ambiguous across partitions; a richer backup format is required.");
        }
        return result;
    }

    private long Count(string resource, string kind)
    {
        using var command = CreateCommand(
            "SELECT COUNT(*) FROM identities WHERE resource=$resource AND kind=$kind;");
        command.Parameters.AddWithValue("$resource", resource);
        command.Parameters.AddWithValue("$kind", kind);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private SqliteCommand CreateCommand(string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static void ValidateGraphProperties(JsonElement item, bool vertex)
    {
        if (!item.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Gremlin properties must be an object.");
        }
        foreach (var property in properties.EnumerateObject())
        {
            if (vertex)
            {
                if (property.Value.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException("Gremlin vertex properties must retain their value arrays.");
                }
                foreach (var value in property.Value.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Object ||
                        !value.TryGetProperty("value", out var scalar))
                    {
                        throw new InvalidDataException("Gremlin vertex property omitted its value.");
                    }
                    ValidateGraphScalar(scalar);
                    if (value.TryGetProperty("properties", out var meta))
                    {
                        if (meta.ValueKind != JsonValueKind.Object)
                        {
                            throw new InvalidDataException("Gremlin meta-properties must be an object.");
                        }
                        foreach (var metaProperty in meta.EnumerateObject())
                        {
                            ValidateGraphScalar(metaProperty.Value);
                        }
                    }
                }
            }
            else
            {
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var value in property.Value.EnumerateArray())
                    {
                        ValidateGraphScalar(value);
                    }
                }
                else
                {
                    ValidateGraphScalar(property.Value);
                }
            }
        }
    }

    private static void ValidateGraphScalar(JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or
                JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidDataException("Unsupported Gremlin property value type.");
        }
    }

    private static string RequiredString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrEmpty(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException($"A recovery record omitted string field '{name}'.");

    private static JsonElement RequiredProperty(JsonElement item, string name) =>
        item.TryGetProperty(name, out var property)
            ? property
            : throw new InvalidDataException($"A recovery record omitted field '{name}'.");

    private static void ValidateGraphRecord(JsonElement item, string expectedType)
    {
        var schema = RequiredProperty(item, "schemaVersion");
        if (schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var version) ||
            version != RecoverySetSchema.CurrentVersion)
        {
            throw new InvalidDataException("Unsupported Gremlin record schema version.");
        }
        if (RequiredString(item, "type") != expectedType)
        {
            throw new InvalidDataException(
                $"Expected a Gremlin {expectedType} record.");
        }
    }

    private static GraphEndpoint RequiredEndpoint(JsonElement edge, string name)
    {
        var endpoint = RequiredProperty(edge, name);
        if (endpoint.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"Gremlin edge endpoint '{name}' must be an object.");
        }
        return new GraphEndpoint(
            RequiredString(endpoint, "id"),
            RequiredString(endpoint, "label"),
            ScalarKey(RequiredProperty(endpoint, "partitionKey")));
    }

    private static bool HasPositiveTtl(JsonElement item) =>
        item.TryGetProperty("ttl", out var ttl) &&
        ttl.ValueKind == JsonValueKind.Number && ttl.TryGetInt32(out var seconds) && seconds > 0;

    private static bool HasPositiveGraphTtl(JsonElement item)
    {
        if (!item.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object ||
            !properties.TryGetProperty("ttl", out var ttlValues))
        {
            return false;
        }
        if (ttlValues.ValueKind != JsonValueKind.Array)
        {
            return ttlValues.ValueKind == JsonValueKind.Number &&
                ttlValues.TryGetInt32(out var scalar) && scalar > 0;
        }
        foreach (var value in ttlValues.EnumerateArray())
        {
            var scalar = value;
            if (value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("value", out var nested))
            {
                scalar = nested;
            }
            if (scalar.ValueKind == JsonValueKind.Number &&
                scalar.TryGetInt32(out var seconds) && seconds > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static void IncrementLabel(
        IDictionary<string, long> counts,
        string label)
    {
        counts[label] = counts.TryGetValue(label, out var current) ? current + 1 : 1;
    }

    private static bool DictionaryEquals(
        IReadOnlyDictionary<string, long> expected,
        IReadOnlyDictionary<string, long> actual) =>
        expected.Count == actual.Count &&
        expected.All(entry =>
            actual.TryGetValue(entry.Key, out var count) && count == entry.Value);

    private static bool IsPositive(JsonNode? value) =>
        value is JsonValue json && json.TryGetValue<int>(out var number) && number > 0;

    private static bool IsPartFile(string name, string prefix) =>
        name.StartsWith(prefix, StringComparison.Ordinal) &&
        name.EndsWith(".json.gz", StringComparison.Ordinal) &&
        name[prefix.Length..^8] is { Length: > 0 } number && number.All(char.IsAsciiDigit);

    internal static JsonElement ReadPath(JsonElement item, string path)
    {
        foreach (var segment in SplitPath(path))
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(segment, out item))
            {
                return default;
            }
        }
        return item;
    }

    private static string ReadChangeFeedDeleteKey(
        IEnumerable<string> paths,
        JsonElement partitionKey)
    {
        var values = new List<string>();
        foreach (var path in paths)
        {
            var value = ReadPath(partitionKey, path);
            if (value.ValueKind == JsonValueKind.Undefined)
            {
                var segments = SplitPath(path);
                if (segments.Length == 1 &&
                    partitionKey.TryGetProperty(segments[0], out var direct))
                {
                    value = direct;
                }
                else if (segments.Length > 0 &&
                    partitionKey.TryGetProperty(segments[^1], out var leaf))
                {
                    value = leaf;
                }
            }
            if (value.ValueKind == JsonValueKind.Undefined)
            {
                throw new InvalidDataException(
                    $"Delete metadata omitted partition-key path '{path}'.");
            }
            values.Add(ScalarKey(value));
        }
        return JsonSerializer.Serialize(values);
    }

    private static string[] SplitPath(string path)
    {
        if (!path.StartsWith('/') || path.Length < 2)
        {
            throw new InvalidDataException("Invalid partition-key path.");
        }
        var segments = new List<string>();
        var index = 1;
        while (index < path.Length)
        {
            var start = index;
            if (path[index] == '"')
            {
                index++;
                while (index < path.Length)
                {
                    if (path[index] == '\\')
                    {
                        index += 2;
                    }
                    else if (path[index++] == '"')
                    {
                        break;
                    }
                }
                if (index > path.Length || path[index - 1] != '"')
                {
                    throw new InvalidDataException("Invalid quoted partition-key path.");
                }
                segments.Add(JsonSerializer.Deserialize<string>(path[start..index])!);
            }
            else
            {
                while (index < path.Length && path[index] != '/')
                {
                    index++;
                }
                var segment = path[start..index];
                if (segment.Length == 0 || segment.IndexOfAny(['"', '\\', '~']) >= 0)
                {
                    throw new InvalidDataException("Unsupported partition-key path syntax.");
                }
                segments.Add(segment);
            }
            if (index < path.Length && path[index++] != '/' || index == path.Length && path[^1] == '/')
            {
                throw new InvalidDataException("Invalid partition-key path separator.");
            }
        }
        return [.. segments];
    }

    private static string ScalarKey(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined => "undefined",
        JsonValueKind.Null => "null",
        JsonValueKind.String => $"string:{JsonSerializer.Serialize(value.GetString())}",
        JsonValueKind.True => "bool:true",
        JsonValueKind.False => "bool:false",
        JsonValueKind.Number when value.TryGetDouble(out var number) && double.IsFinite(number) =>
            $"number:{(number == 0 ? 0 : number).ToString("R", CultureInfo.InvariantCulture)}",
        _ => throw new InvalidDataException("Partition-key values must be scalar JSON values.")
    };

    private sealed record GraphEndpoint(string Id, string Label, string PartitionKey);

    public void Dispose()
    {
        connection.Dispose();
    }
}
