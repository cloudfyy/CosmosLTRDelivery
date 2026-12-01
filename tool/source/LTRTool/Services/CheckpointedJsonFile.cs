using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CosmosLab.LTRTool;

public static class CheckpointedJsonFile
{
    public static async Task<LocalRecoveryFile> WriteAsync(
        string workRoot,
        string relativePath,
        JsonNode node,
        double requestCharge,
        BackupCheckpointStore checkpoints,
        CancellationToken cancellationToken)
    {
        if (await checkpoints.TryReuseFileAsync(
                relativePath, cancellationToken) is { } existing)
        {
            return existing;
        }
        var path = Path.Combine(
            workRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(
                temporaryPath,
                node.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    WriteIndented = true
                }),
                new UTF8Encoding(false),
                cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
        var file = await FileIntegrity.CreateRecordAsync(
            relativePath, workRoot, 1, requestCharge, cancellationToken);
        await checkpoints.RecordFileAsync(file, cancellationToken);
        return file;
    }
}
