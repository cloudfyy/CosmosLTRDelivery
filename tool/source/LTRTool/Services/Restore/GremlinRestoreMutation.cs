using System.Text;
using System.Text.Json;

namespace CosmosLab.LTRTool;

internal sealed record GremlinRestoreMutation(string Query, Dictionary<string, object> Bindings)
{
    public static GremlinRestoreMutation Build(
        JsonElement record, string kind, string partitionKeyPath)
    {
        var bindings = new Dictionary<string, object>(StringComparer.Ordinal);
        var query = new StringBuilder();

        string Bind(object value)
        {
            var name = $"v{bindings.Count}";
            bindings.Add(name, value);
            return name;
        }

        string Endpoint(JsonElement vertex) =>
            $"g.V([{Bind(Scalar(vertex.GetProperty("partitionKey")))},{Bind(Scalar(vertex.GetProperty("id")))}])" +
            $".hasLabel({Bind(Scalar(vertex.GetProperty("label")))})";

        void Property(string name, JsonElement value, bool multiple = false, JsonElement meta = default)
        {
            query.Append(".property(");
            if (multiple)
            {
                query.Append("list,");
            }
            query.Append(Bind(name)).Append(',').Append(Bind(Scalar(value)));
            if (meta.ValueKind == JsonValueKind.Object)
            {
                foreach (var attribute in meta.EnumerateObject())
                {
                    query.Append(',').Append(Bind(attribute.Name)).Append(',')
                        .Append(Bind(Scalar(attribute.Value)));
                }
            }
            query.Append(')');
        }

        var vertex = kind == "vertex";
        if (vertex)
        {
            query.Append("g.addV(").Append(Bind(Scalar(record.GetProperty("label")))).Append(')');
        }
        else if (kind == "edge")
        {
            query.Append(Endpoint(record.GetProperty("outVertex")))
                .Append(".addE(").Append(Bind(Scalar(record.GetProperty("label"))))
                .Append(").to(").Append(Endpoint(record.GetProperty("inVertex"))).Append(')');
        }
        else
        {
            throw new InvalidDataException("Gremlin Apply requires a vertex or edge record.");
        }
        Property("id", record.GetProperty("id"));

        var partitionKeyProperty = partitionKeyPath[1..];
        var properties = record.GetProperty("properties");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Name is "id" or "label" || !keys.Add(property.Name))
            {
                throw new InvalidDataException("Gremlin Apply does not accept duplicate or reserved property names.");
            }
            if (vertex)
            {
                var values = property.Value;
                var count = values.GetArrayLength();
                if (count == 0)
                {
                    throw new InvalidDataException("A Gremlin vertex property has no values to restore.");
                }
                if (property.Name == partitionKeyProperty &&
                    (count != 1 || !JsonElement.DeepEquals(
                        values[0].GetProperty("value"), record.GetProperty("partitionKey"))))
                {
                    throw new InvalidDataException("A Gremlin vertex property disagrees with its partition key.");
                }
                foreach (var value in values.EnumerateArray())
                {
                    value.TryGetProperty("properties", out var meta);
                    Property(property.Name, value.GetProperty("value"), count > 1, meta);
                }
            }
            else
            {
                var value = property.Value;
                if (value.ValueKind == JsonValueKind.Array)
                {
                    if (value.GetArrayLength() != 1)
                    {
                        throw new InvalidDataException("Gremlin Apply requires one value per edge property.");
                    }
                    value = value[0];
                }
                Property(property.Name, value);
            }
        }
        if (vertex && !keys.Contains(partitionKeyProperty))
        {
            Property(partitionKeyProperty, record.GetProperty("partitionKey"));
        }
        return new GremlinRestoreMutation(query.ToString(), bindings);
    }

    private static object Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt32(out var integer) => integer,
        JsonValueKind.Number when value.TryGetInt64(out var wideInteger) => wideInteger,
        JsonValueKind.Number when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        _ => throw new InvalidDataException("Gremlin Apply requires supported non-null scalar values.")
    };
}
