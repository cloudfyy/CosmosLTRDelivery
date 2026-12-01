using System.Text.Json;
using System.Text.Json.Nodes;

namespace CosmosLab.LTRTool;

public static class GremlinRecoveryFormat
{
    public static string PartitionKeyProperty(JsonObject containerMetadata)
    {
        var paths = containerMetadata["partitionKey"]?["paths"]?.AsArray();
        if (paths is not { Count: 1 } ||
            paths[0] is not JsonValue value ||
            !value.TryGetValue<string>(out var path) ||
            !path.StartsWith('/') ||
            path.Length < 2 ||
            path[1..].Contains('/'))
        {
            throw new InvalidDataException(
                "Gremlin recovery requires one top-level partition-key path.");
        }
        var property = path[1..];
        if (property is "id" or "label" || property.IndexOfAny(['\\', '\0', '\r', '\n']) >= 0)
        {
            throw new InvalidDataException("The Gremlin partition-key property is unsupported.");
        }
        return property;
    }

    public static string BuildVertexQuery(int skip, int count)
    {
        ValidateRange(skip, count);
        return $"g.V().range({skip},{checked(skip + count)})";
    }

    public static string BuildEdgeQuery(string partitionKeyProperty, int skip, int count)
    {
        ValidateRange(skip, count);
        var property = JsonSerializer.Serialize(partitionKeyProperty);
        return
            $"g.E().range({skip},{checked(skip + count)})" +
            ".project('id','label','properties','outId','outLabel','outPartition','inId','inLabel','inPartition')" +
            ".by(id()).by(label()).by(valueMap())" +
            $".by(outV().id()).by(outV().label()).by(outV().values({property}))" +
            $".by(inV().id()).by(inV().label()).by(inV().values({property}))";
    }

    public static string NormalizeVertex(JsonElement element, string partitionKeyProperty)
    {
        RequireObject(element);
        var properties = RequireObjectProperty(element, "properties");
        var partitionKeys = new List<JsonElement>();
        if (element.TryGetProperty("_partition", out var partition))
        {
            partitionKeys.Add(partition);
        }
        if (element.TryGetProperty(partitionKeyProperty, out partition))
        {
            partitionKeys.Add(partition);
        }
        if (properties.TryGetProperty(partitionKeyProperty, out var values))
        {
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != 1)
            {
                throw new InvalidDataException(
                    "A Gremlin vertex partition-key property must contain exactly one value.");
            }
            var value = values[0];
            if (!value.TryGetProperty("value", out var scalar))
            {
                throw new InvalidDataException(
                    "A Gremlin vertex partition-key property omitted its value.");
            }
            partitionKeys.Add(scalar);
        }
        var key = RequireConsistentScalar(partitionKeys, "vertex partition key");
        var record = new JsonObject
        {
            ["schemaVersion"] = RecoverySetSchema.CurrentVersion,
            ["type"] = "vertex",
            ["id"] = RequiredString(element, "id"),
            ["label"] = RequiredString(element, "label"),
            ["partitionKey"] = JsonNode.Parse(key.GetRawText()),
            ["properties"] = JsonNode.Parse(properties.GetRawText())!.AsObject()
        };
        return record.ToJsonString(LtrJson.Options);
    }

    public static string NormalizeEdge(JsonElement element)
    {
        RequireObject(element);
        var record = new JsonObject
        {
            ["schemaVersion"] = RecoverySetSchema.CurrentVersion,
            ["type"] = "edge",
            ["id"] = RequiredString(element, "id"),
            ["label"] = RequiredString(element, "label"),
            ["outVertex"] = NormalizeEndpoint(
                element, "outId", "outLabel", "outPartition"),
            ["inVertex"] = NormalizeEndpoint(
                element, "inId", "inLabel", "inPartition"),
            ["properties"] = JsonNode.Parse(
                RequireObjectProperty(element, "properties").GetRawText())!.AsObject()
        };
        return record.ToJsonString(LtrJson.Options);
    }

    private static JsonObject NormalizeEndpoint(
        JsonElement edge,
        string idProperty,
        string labelProperty,
        string partitionProperty)
    {
        var partition = RequireProperty(edge, partitionProperty);
        if (partition.ValueKind == JsonValueKind.Array)
        {
            if (partition.GetArrayLength() != 1)
            {
                throw new InvalidDataException(
                    $"Gremlin edge endpoint '{partitionProperty}' must be a single value.");
            }
            partition = partition[0];
        }
        RequireScalar(partition, $"edge endpoint {partitionProperty}");
        return new JsonObject
        {
            ["id"] = RequiredString(edge, idProperty),
            ["label"] = RequiredString(edge, labelProperty),
            ["partitionKey"] = JsonNode.Parse(partition.GetRawText())!
        };
    }

    private static JsonElement RequireConsistentScalar(
        IReadOnlyList<JsonElement> values,
        string description)
    {
        if (values.Count == 0)
        {
            throw new InvalidDataException($"The Gremlin {description} is missing.");
        }
        var normalized = values.Select(value => value.GetRawText())
            .Distinct(StringComparer.Ordinal).ToArray();
        if (normalized.Length != 1)
        {
            throw new InvalidDataException($"The Gremlin {description} values disagree.");
        }
        RequireScalar(values[0], description);
        return values[0];
    }

    private static JsonElement RequireObjectProperty(JsonElement element, string property) =>
        RequireProperty(element, property) is { ValueKind: JsonValueKind.Object } value
            ? value
            : throw new InvalidDataException(
                $"The Gremlin record field '{property}' must be a JSON object.");

    private static JsonElement RequireProperty(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
            ? value
            : throw new InvalidDataException($"The Gremlin record omitted '{property}'.");

    private static string RequiredString(JsonElement element, string property)
    {
        var value = RequireProperty(element, property);
        if (value.ValueKind != JsonValueKind.String ||
            string.IsNullOrEmpty(value.GetString()))
        {
            throw new InvalidDataException(
                $"The Gremlin record field '{property}' must be a nonempty string.");
        }
        return value.GetString()!;
    }

    private static void RequireObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("A Gremlin recovery record must be a JSON object.");
        }
    }

    private static void RequireScalar(JsonElement element, string description)
    {
        if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or
                JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
        {
            throw new InvalidDataException(
                $"The Gremlin {description} must be a scalar JSON value.");
        }
    }

    private static void ValidateRange(int skip, int count)
    {
        if (skip < 0 || count is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(count), "Gremlin page count must be from 1 to 1000 and skip cannot be negative.");
        }
    }
}
