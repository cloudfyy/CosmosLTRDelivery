using System.Globalization;
using System.Text;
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
        var text = output.ToString();
        return Encoding.UTF8.GetBytes(
            text.EndsWith('\n') ? text : $"{text}\n");
    }
}
