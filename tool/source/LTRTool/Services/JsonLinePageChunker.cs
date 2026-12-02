using System.Text;

namespace CosmosLab.LTRTool;

public sealed record JsonLinePageChunk(
    string[] Lines,
    long UncompressedBytes);

public static class JsonLinePageChunker
{
    public static JsonLinePageChunk[] Chunk(
        IEnumerable<string> lines,
        long maxUncompressedBytes)
    {
        if (maxUncompressedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxUncompressedBytes),
                "The maximum uncompressed page size must be positive.");
        }

        var chunks = new List<JsonLinePageChunk>();
        var currentLines = new List<string>();
        long currentBytes = 0;
        foreach (var line in lines)
        {
            ArgumentNullException.ThrowIfNull(line);
            var lineBytes = checked(
                Encoding.UTF8.GetByteCount(line) +
                Encoding.UTF8.GetByteCount(Environment.NewLine));
            if (currentLines.Count > 0 &&
                checked(currentBytes + lineBytes) > maxUncompressedBytes)
            {
                chunks.Add(new JsonLinePageChunk([.. currentLines], currentBytes));
                currentLines = [];
                currentBytes = 0;
            }
            currentLines.Add(line);
            currentBytes = checked(currentBytes + lineBytes);
        }
        if (currentLines.Count > 0)
        {
            chunks.Add(new JsonLinePageChunk([.. currentLines], currentBytes));
        }
        return [.. chunks];
    }
}
