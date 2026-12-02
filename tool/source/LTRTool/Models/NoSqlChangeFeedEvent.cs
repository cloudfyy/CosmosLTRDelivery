using System.Text.Json;

namespace CosmosLab.LTRTool;

public enum NoSqlChangeFeedOperation
{
    Create,
    Replace,
    Delete
}

public sealed record NoSqlChangeFeedEvent(
    NoSqlChangeFeedOperation OperationType,
    JsonElement? Current,
    JsonElement? Previous,
    JsonElement Metadata,
    string? Id,
    JsonElement? PartitionKey,
    bool IsTimeToLiveExpired)
{
    public static NoSqlChangeFeedEvent Parse(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                "An All Versions and Deletes Change Feed record must be a JSON object.");
        }
        if (!TryGetProperty(envelope, "metadata", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                "An All Versions and Deletes Change Feed record omitted object field 'metadata'.");
        }
        if (!TryGetProperty(metadata, "operationType", out var operationValue) ||
            operationValue.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException(
                "An All Versions and Deletes Change Feed record omitted metadata.operationType.");
        }
        var operation = operationValue.GetString()?.ToLowerInvariant() switch
        {
            "create" => NoSqlChangeFeedOperation.Create,
            "replace" => NoSqlChangeFeedOperation.Replace,
            "delete" => NoSqlChangeFeedOperation.Delete,
            _ => throw new InvalidDataException(
                $"Unsupported All Versions and Deletes operation type '{operationValue.GetString()}'.")
        };
        var current = OptionalObject(envelope, "current");
        var previous = OptionalObject(envelope, "previous");
        if (operation is NoSqlChangeFeedOperation.Create or NoSqlChangeFeedOperation.Replace &&
            current is null)
        {
            throw new InvalidDataException(
                $"{operation} Change Feed events must contain a current item.");
        }
        if (operation == NoSqlChangeFeedOperation.Delete && current is not null)
        {
            throw new InvalidDataException(
                "Delete Change Feed events must not contain a current item.");
        }

        string? id = null;
        JsonElement? partitionKey = null;
        var isTimeToLiveExpired = false;
        if (operation == NoSqlChangeFeedOperation.Delete)
        {
            if (!TryGetProperty(metadata, "id", out var idValue) ||
                idValue.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(idValue.GetString()))
            {
                throw new InvalidDataException(
                    "Delete Change Feed events must contain metadata.id.");
            }
            if (!TryGetProperty(metadata, "partitionKey", out var keyValue) ||
                keyValue.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(
                    "Delete Change Feed events must contain a metadata.partitionKey object.");
            }
            id = idValue.GetString();
            partitionKey = keyValue.Clone();
            if (TryGetProperty(metadata, "timeToLiveExpired", out var ttlExpired) ||
                TryGetProperty(metadata, "isTimeToLiveExpired", out ttlExpired))
            {
                isTimeToLiveExpired = ttlExpired.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String when bool.TryParse(ttlExpired.GetString(), out var value) => value,
                    _ => throw new InvalidDataException(
                        "Delete Change Feed metadata.timeToLiveExpired must be Boolean.")
                };
            }
        }

        return new NoSqlChangeFeedEvent(
            operation,
            current,
            previous,
            metadata.Clone(),
            id,
            partitionKey,
            isTimeToLiveExpired);
    }

    public static bool TryGetProperty(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static JsonElement? OptionalObject(
        JsonElement envelope,
        string propertyName)
    {
        if (!TryGetProperty(envelope, propertyName, out var value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"Change Feed field '{propertyName}' must be an object or null.");
        }
        return value.Clone();
    }
}
