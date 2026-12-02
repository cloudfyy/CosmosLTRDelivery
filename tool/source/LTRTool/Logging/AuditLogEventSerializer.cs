using System.Globalization;
using System.Text;
using System.Text.Json;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace CosmosLab.LTRTool;

internal static class AuditLogEventSerializer
{
    private static readonly CompactJsonFormatter Formatter = new();

    public static byte[] Serialize(LogEvent logEvent)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        Formatter.Format(logEvent, output);
        var text = RemoveCaseDuplicateProperties(output.ToString());
        return Encoding.UTF8.GetBytes(
            text.EndsWith('\n') ? text : $"{text}\n");
    }

    private static string RemoveCaseDuplicateProperties(string json)
    {
        using var document = JsonDocument.Parse(json);
        var retained = new List<KeyValuePair<string, JsonElement>>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var duplicate = retained.FindIndex(existing =>
                existing.Key.Equals(property.Name, StringComparison.OrdinalIgnoreCase));
            if (duplicate >= 0)
            {
                retained.RemoveAt(duplicate);
            }
            retained.Add(new KeyValuePair<string, JsonElement>(
                property.Name, property.Value.Clone()));
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in retained)
            {
                writer.WritePropertyName(property.Key);
                property.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
