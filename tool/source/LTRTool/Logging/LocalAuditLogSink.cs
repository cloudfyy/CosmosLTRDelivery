using System.Globalization;
using Serilog.Core;
using Serilog.Events;

namespace CosmosLab.LTRTool;

internal sealed class LocalAuditLogSink : ILogEventSink
{
    private readonly object gate = new();
    private readonly FileStream stream;
    private Exception? failure;
    private bool completed;

    public LocalAuditLogSink(
        string rootDirectory,
        string relativeDirectory,
        string fileName,
        int retentionDays,
        DateTimeOffset now)
    {
        Directory.CreateDirectory(rootDirectory);
        var directory = System.IO.Path.Combine(
            rootDirectory,
            relativeDirectory.Replace('/', System.IO.Path.DirectorySeparatorChar));
        CreatePrivateDirectory(directory);
        DeleteExpiredFiles(directory, fileNamePrefix: "ltr-", now, retentionDays);
        Path = System.IO.Path.Combine(directory, fileName);
        stream = new FileStream(
            Path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            64 * 1024,
            FileOptions.WriteThrough);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                Path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public string Path { get; }

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        lock (gate)
        {
            if (completed)
            {
                return;
            }
            try
            {
                var bytes = AuditLogEventSerializer.Serialize(logEvent);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception error)
            {
                failure ??= error;
            }
        }
    }

    public void Complete()
    {
        lock (gate)
        {
            if (completed)
            {
                ThrowIfFailed();
                return;
            }
            completed = true;
            try
            {
                stream.Flush(flushToDisk: true);
            }
            catch (Exception error)
            {
                failure ??= error;
            }
            finally
            {
                stream.Dispose();
            }
            ThrowIfFailed();
        }
    }

    private void ThrowIfFailed()
    {
        if (failure is not null)
        {
            throw new IOException(
                $"Local audit log sink failed for '{Path}'.",
                failure);
        }
    }

    private static void DeleteExpiredFiles(
        string directory,
        string fileNamePrefix,
        DateTimeOffset now,
        int retentionDays)
    {
        var cutoff = now.AddDays(-retentionDays);
        foreach (var file in Directory.EnumerateFiles(
            directory, $"{fileNamePrefix}*.jsonl", SearchOption.TopDirectoryOnly))
        {
            if (File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime)
            {
                File.Delete(file);
            }
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        const UnixFileMode mode =
            UnixFileMode.UserRead |
            UnixFileMode.UserWrite |
            UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, mode);
        File.SetUnixFileMode(path, mode);
    }
}
