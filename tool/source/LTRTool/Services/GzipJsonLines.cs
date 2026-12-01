using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;

namespace CosmosLab.LTRTool;

public static class GzipJsonLines
{
    public static async Task<GzipJsonLineWriter> CreateWriterAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new FileStream(
            path, FileMode.Create, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
            var writer = new StreamWriter(
                gzip, new UTF8Encoding(false), 4096, leaveOpen: false);
            return new GzipJsonLineWriter(writer);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    public static async Task WriteAsync(
        string path,
        IEnumerable<string> lines,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = File.Create(path);
        await using var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
        await using var writer = new StreamWriter(gzip, new UTF8Encoding(false));
        foreach (var line in lines)
        {
            await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
        }
    }

    public static async Task<string[]> ReadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var lines = new List<string>();
        await foreach (var line in ReadLinesAsync(path, cancellationToken))
        {
            lines.Add(line);
        }
        return [.. lines];
    }

    public static async IAsyncEnumerable<string> ReadLinesAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var file = File.OpenRead(path);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, new UTF8Encoding(false, true));
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            yield return line;
        }
    }

    public sealed class GzipJsonLineWriter : IAsyncDisposable
    {
        private readonly StreamWriter writer;

        internal GzipJsonLineWriter(StreamWriter writer)
        {
            this.writer = writer;
        }

        public Task WriteLineAsync(string line, CancellationToken cancellationToken = default) =>
            writer.WriteLineAsync(line.AsMemory(), cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await writer.DisposeAsync();
        }
    }
}
