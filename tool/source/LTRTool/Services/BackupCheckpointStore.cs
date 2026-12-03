using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serilog;

namespace CosmosLab.LTRTool;

public sealed class BackupCheckpointStore : IAsyncDisposable
{
    private readonly FileStream operationLock;
    private readonly SqliteConnection connection;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ILogger logger;
    private readonly string operationRoot;
    private bool disposed;

    private BackupCheckpointStore(
        string operationRoot,
        BackupOperationDescriptor descriptor,
        FileStream operationLock,
        SqliteConnection connection,
        string startedUtc,
        ILogger logger)
    {
        this.operationRoot = operationRoot;
        this.operationLock = operationLock;
        this.connection = connection;
        StartedUtc = DateTimeOffset.Parse(
            startedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Fingerprint = descriptor.Fingerprint;
        this.logger = logger.ForContext<BackupCheckpointStore>()
            .ForContext("backupId", descriptor.BackupId)
            .ForContext("operationFingerprint", Fingerprint);
    }

    public string OperationRoot => operationRoot;
    public string Fingerprint { get; }
    public DateTimeOffset StartedUtc { get; }

    public static bool TryDeleteIfUnlocked(
        string workingDirectory,
        CosmosLab.Common.LtrResumeSettings resume,
        BackupOperationDescriptor descriptor,
        ILogger logger)
    {
        if (!resume.Enabled)
        {
            return false;
        }
        var root = GetOperationRoot(workingDirectory, resume, descriptor);
        var lockPath = Path.Combine(root, ".state", "operation.lock");
        if (!File.Exists(lockPath))
        {
            return false;
        }
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(
                lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        try
        {
            lockStream.Dispose();
            Directory.Delete(root, recursive: true);
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException)
        {
            logger.Warning(
                error,
                "Completed backup checkpoint cleanup failed and will be retried. OperationRoot={OperationRoot}",
                root);
            return false;
        }
        logger.Information(
            "Stale completed backup checkpoint removed. BackupId={BackupId} OperationRoot={OperationRoot}",
            descriptor.BackupId, root);
        return true;
    }

    public static bool TryDeleteExpiredIfUnlocked(
        string workingDirectory,
        CosmosLab.Common.LtrResumeSettings resume,
        RecoverySetOperationCheckpoint checkpoint,
        DateTimeOffset now,
        ILogger logger)
    {
        if (!resume.Enabled)
        {
            return false;
        }
        resume.Validate("Backup");
        if (!TryParseStartedUtc(checkpoint.StartedUtc, out var startedUtc) ||
            now - startedUtc < TimeSpan.FromDays(resume.StaleOperationRetentionDays))
        {
            return false;
        }
        ValidateOperationSegment(checkpoint.Api, "API");
        ValidateOperationSegment(checkpoint.AccountName, "account");
        ValidateOperationSegment(checkpoint.BackupId, "backup ID");
        var root = GetOperationRoot(
            workingDirectory,
            resume,
            checkpoint.Api,
            checkpoint.AccountName,
            checkpoint.BackupId);
        if (!Directory.Exists(root))
        {
            return true;
        }

        FileStream lockStream;
        try
        {
            lockStream = new FileStream(
                Path.Combine(root, ".state", "operation.lock"),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (FileNotFoundException)
        {
            logger.Warning(
                "Expired backup checkpoint has no operation lock and was not deleted. OperationRoot={OperationRoot}",
                root);
            return false;
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException)
        {
            logger.Information(
                "Expired backup checkpoint is still active or locked and was not deleted. OperationRoot={OperationRoot}",
                root);
            return false;
        }

        try
        {
            var databasePath = Path.Combine(root, ".state", "checkpoint.sqlite3");
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 30
                }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT fingerprint, started_utc, descriptor
                FROM operation
                WHERE singleton=1;
                """;
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                logger.Warning(
                    "Expired backup checkpoint has no operation identity and was not deleted. OperationRoot={OperationRoot}",
                    root);
                return false;
            }
            var fingerprint = reader.GetString(0);
            var storedStarted = reader.GetString(1);
            var descriptorJson = reader.GetString(2);
            BackupOperationDescriptor? descriptor;
            try
            {
                descriptor = JsonSerializer.Deserialize<BackupOperationDescriptor>(
                    descriptorJson, LtrJson.Options);
            }
            catch (JsonException)
            {
                descriptor = null;
            }
            if (!string.Equals(
                    fingerprint, checkpoint.Fingerprint, StringComparison.Ordinal) ||
                !TryParseStartedUtc(storedStarted, out var storedStartedUtc) ||
                storedStartedUtc != startedUtc ||
                descriptor is null ||
                !string.Equals(
                    descriptor.Fingerprint, checkpoint.Fingerprint, StringComparison.Ordinal) ||
                descriptor.Api != checkpoint.Api ||
                descriptor.AccountName != checkpoint.AccountName ||
                descriptor.BackupId != checkpoint.BackupId)
            {
                logger.Warning(
                    "Expired backup checkpoint identity did not match its Blob operation and was not deleted. OperationRoot={OperationRoot}",
                    root);
                return false;
            }
        }
        catch (Exception error) when (
            error is SqliteException or InvalidDataException or IOException or
                UnauthorizedAccessException)
        {
            logger.Warning(
                error,
                "Expired backup checkpoint could not be validated and was not deleted. OperationRoot={OperationRoot}",
                root);
            return false;
        }
        finally
        {
            lockStream.Dispose();
        }

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException)
        {
            logger.Warning(
                error,
                "Expired backup checkpoint cleanup failed and will be retried. OperationRoot={OperationRoot}",
                root);
            return false;
        }
        logger.Information(
            "Expired backup checkpoint deleted. BackupId={BackupId} " +
            "StartedUtc={StartedUtc} RetentionDays={RetentionDays} OperationRoot={OperationRoot}",
            checkpoint.BackupId, checkpoint.StartedUtc,
            resume.StaleOperationRetentionDays, root);
        return true;
    }

    public static BackupCheckpointStore Create(
        string workingDirectory,
        CosmosLab.Common.LtrResumeSettings resume,
        BackupOperationDescriptor descriptor,
        ILogger logger,
        DateTimeOffset? startedUtcOverride = null)
    {
        if (!resume.Enabled)
        {
            throw new ArgumentException("A checkpoint store cannot be created when resume is disabled.");
        }
        resume.Validate("Backup");
        var root = GetOperationRoot(workingDirectory, resume, descriptor);
        CreatePrivateDirectory(root);
        var stateRoot = Path.Combine(root, ".state");
        CreatePrivateDirectory(stateRoot);
        FileStream operationLock;
        try
        {
            operationLock = new FileStream(
                Path.Combine(stateRoot, "operation.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                4096,
                FileOptions.Asynchronous);
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Another backup process owns the local checkpoint for {descriptor.BackupId}.",
                error);
        }

        var databasePath = Path.Combine(stateRoot, "checkpoint.sqlite3");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString());
        try
        {
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=FULL;
                    PRAGMA temp_store=FILE;
                    CREATE TABLE IF NOT EXISTS operation(
                        singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
                        fingerprint TEXT NOT NULL,
                        started_utc TEXT NOT NULL,
                        descriptor TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS checkpoints(
                        scope TEXT NOT NULL,
                        name TEXT NOT NULL,
                        value TEXT NOT NULL,
                        updated_utc TEXT NOT NULL,
                        PRIMARY KEY(scope, name));
                    CREATE TABLE IF NOT EXISTS files(
                        relative_path TEXT PRIMARY KEY,
                        byte_count INTEGER NOT NULL,
                        item_count INTEGER NOT NULL,
                        sha256 TEXT NOT NULL,
                        request_charge REAL NOT NULL,
                        completed_utc TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS files_path ON files(relative_path);
                    """;
                command.ExecuteNonQuery();
            }

            var normalizedDescriptor = descriptor with
            {
                Resources = [.. descriptor.Resources.OrderBy(
                    resource => resource, StringComparer.Ordinal)]
            };
            var fingerprint = normalizedDescriptor.Fingerprint;
            var descriptorJson = JsonSerializer.Serialize(
                normalizedDescriptor, LtrJson.Options);
            var startedUtc = (startedUtcOverride ?? DateTimeOffset.UtcNow).ToString(
                "O", CultureInfo.InvariantCulture);
            var resetExpired = false;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    INSERT OR IGNORE INTO operation(
                        singleton, fingerprint, started_utc, descriptor)
                    VALUES(1, $fingerprint, $started, $descriptor);
                    """;
                command.Parameters.AddWithValue("$fingerprint", fingerprint);
                command.Parameters.AddWithValue("$started", startedUtc);
                command.Parameters.AddWithValue("$descriptor", descriptorJson);
                command.ExecuteNonQuery();
            }
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT fingerprint, started_utc, descriptor
                    FROM operation
                    WHERE singleton=1;
                    """;
                using var reader = command.ExecuteReader();
                if (!reader.Read() ||
                    !string.Equals(
                        reader.GetString(0), fingerprint, StringComparison.Ordinal) ||
                    reader.GetString(2) != descriptorJson)
                {
                    throw new InvalidOperationException(
                        "The existing backup checkpoint belongs to a different source/configuration. " +
                        "Use a new backup ID or explicitly remove that checkpoint.");
                }
                startedUtc = reader.GetString(1);
                if (startedUtcOverride is not null &&
                    TryParseStartedUtc(startedUtc, out var storedStartedUtc) &&
                    storedStartedUtc != startedUtcOverride.Value)
                {
                    if (storedStartedUtc <= startedUtcOverride.Value.AddDays(
                            -resume.StaleOperationRetentionDays))
                    {
                        resetExpired = true;
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            "The local backup checkpoint and Blob operation have different start times.");
                    }
                }
            }
            if (resetExpired)
            {
                connection.Close();
                connection.Dispose();
                operationLock.Dispose();
                Directory.Delete(root, recursive: true);
                logger.Warning(
                    "Expired local backup checkpoint replaced after the Blob operation was reset. " +
                    "BackupId={BackupId} RetentionDays={RetentionDays} OperationRoot={OperationRoot}",
                    descriptor.BackupId, resume.StaleOperationRetentionDays, root);
                return Create(
                    workingDirectory,
                    resume,
                    descriptor,
                    logger,
                    startedUtcOverride);
            }

            var store = new BackupCheckpointStore(
                root, descriptor, operationLock, connection, startedUtc, logger);
            logger.Information(
                "Backup checkpoint opened. BackupId={BackupId} StartedUtc={StartedUtc} " +
                "OperationRoot={OperationRoot} Fingerprint={Fingerprint}",
                descriptor.BackupId, startedUtc, root, fingerprint);
            return store;
        }
        catch
        {
            connection.Dispose();
            operationLock.Dispose();
            throw;
        }
    }

    public async Task<LocalRecoveryFile?> TryReuseFileAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        BackupCheckpointFile? state;
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT relative_path, byte_count, item_count, sha256, request_charge
                FROM files WHERE relative_path=$path;
                """;
            command.Parameters.AddWithValue("$path", relativePath);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }
            state = new BackupCheckpointFile(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetDouble(4));
        }
        finally
        {
            gate.Release();
        }

        var localPath = ResolvePath(relativePath);
        var info = new FileInfo(localPath);
        if (!info.Exists || info.Length != state.ByteCount)
        {
            await InvalidateFileAsync(relativePath, "size", cancellationToken);
            return null;
        }
        var hash = await FileIntegrity.ComputeSha256Async(localPath, cancellationToken);
        if (!string.Equals(hash, state.Sha256, StringComparison.Ordinal))
        {
            await InvalidateFileAsync(relativePath, "sha256", cancellationToken);
            return null;
        }
        logger.Information(
            "Backup file resumed from local checkpoint. File={File} Bytes={Bytes}",
            relativePath, state.ByteCount);
        return new LocalRecoveryFile(
            state.RelativePath,
            localPath,
            state.ItemCount,
            state.ByteCount,
            state.Sha256,
            state.RequestCharge);
    }

    public async Task RecordFileAsync(
        LocalRecoveryFile file,
        CancellationToken cancellationToken = default)
    {
        await RecordFilesAndCheckpointCoreAsync([file], null, cancellationToken);
    }

    public async Task<T?> GetCheckpointAsync<T>(
        string scope,
        string name = "cursor",
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT value FROM checkpoints
                WHERE scope=$scope AND name=$name;
                """;
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$name", name);
            var value = command.ExecuteScalar() as string;
            return value is null ? default : JsonSerializer.Deserialize<T>(value, LtrJson.Options);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SetCheckpointAsync<T>(
        string scope,
        T value,
        string name = "cursor",
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = UpsertCheckpointSql;
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue(
                "$value", JsonSerializer.Serialize(value, LtrJson.Options));
            command.Parameters.AddWithValue(
                "$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
        finally
        {
            gate.Release();
        }
    }

    public Task RecordFileAndCheckpointAsync<T>(
        LocalRecoveryFile file,
        string scope,
        T checkpoint,
        string name = "cursor",
        CancellationToken cancellationToken = default) =>
        RecordFilesAndCheckpointCoreAsync(
            [file],
            new CheckpointWrite(
                scope,
                name,
                JsonSerializer.Serialize(checkpoint, LtrJson.Options)),
            cancellationToken);

    public Task RecordFilesAndCheckpointAsync<T>(
        IReadOnlyList<LocalRecoveryFile> files,
        string scope,
        T checkpoint,
        string name = "cursor",
        CancellationToken cancellationToken = default) =>
        RecordFilesAndCheckpointCoreAsync(
            files,
            new CheckpointWrite(
                scope,
                name,
                JsonSerializer.Serialize(checkpoint, LtrJson.Options)),
            cancellationToken);

    public async Task<LocalRecoveryFile[]> GetFilesAsync(
        string relativePathPrefix,
        CancellationToken cancellationToken = default)
    {
        List<string> paths;
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT relative_path FROM files
                WHERE relative_path LIKE $prefix ESCAPE '\'
                ORDER BY relative_path;
                """;
            command.Parameters.AddWithValue(
                "$prefix", EscapeLike(relativePathPrefix) + "%");
            using var reader = command.ExecuteReader();
            paths = [];
            while (reader.Read())
            {
                paths.Add(reader.GetString(0));
            }
        }
        finally
        {
            gate.Release();
        }
        var files = new List<LocalRecoveryFile>(paths.Count);
        foreach (var path in paths)
        {
            var file = await TryReuseFileAsync(path, cancellationToken);
            if (file is not null)
            {
                files.Add(file);
            }
        }
        return [.. files];
    }

    public async Task ResetAsync(
        string checkpointScope,
        string relativePathPrefix,
        CancellationToken cancellationToken = default)
    {
        var directory = ResolvePath(
            relativePathPrefix.EndsWith('/') ? relativePathPrefix[..^1] : relativePathPrefix);
        var paths = (await GetFilesAsync(relativePathPrefix, cancellationToken))
            .Select(file => file.RelativePath).ToArray();
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var transaction = connection.BeginTransaction();
            using (var checkpoint = connection.CreateCommand())
            {
                checkpoint.Transaction = transaction;
                checkpoint.CommandText =
                    "DELETE FROM checkpoints WHERE scope=$scope;";
                checkpoint.Parameters.AddWithValue("$scope", checkpointScope);
                checkpoint.ExecuteNonQuery();
            }
            using (var files = connection.CreateCommand())
            {
                files.Transaction = transaction;
                files.CommandText =
                    "DELETE FROM files WHERE relative_path LIKE $prefix ESCAPE '\\';";
                files.Parameters.AddWithValue(
                    "$prefix", EscapeLike(relativePathPrefix) + "%");
                files.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        finally
        {
            gate.Release();
        }
        foreach (var relativePath in paths)
        {
            File.Delete(ResolvePath(relativePath));
        }
        if (Directory.Exists(directory) &&
            !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory, recursive: true);
        }
        logger.Warning(
            "Backup checkpoint reset. Scope={Scope} FilePrefix={FilePrefix}",
            checkpointScope, relativePathPrefix);
    }

    private async Task RecordFilesAndCheckpointCoreAsync(
        IReadOnlyList<LocalRecoveryFile> files,
        CheckpointWrite? checkpoint,
        CancellationToken cancellationToken)
    {
        foreach (var file in files)
        {
            var expectedLocalPath = ResolvePath(file.RelativePath);
            if (!string.Equals(
                    Path.GetFullPath(file.LocalPath),
                    expectedLocalPath,
                    OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "The checkpoint file path does not match its relative path.");
            }
        }
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var transaction = connection.BeginTransaction();
            foreach (var file in files)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO files(
                        relative_path, byte_count, item_count, sha256, request_charge, completed_utc)
                    VALUES($path,$bytes,$items,$sha,$ru,$completed)
                    ON CONFLICT(relative_path) DO UPDATE SET
                        byte_count=excluded.byte_count,
                        item_count=excluded.item_count,
                        sha256=excluded.sha256,
                        request_charge=excluded.request_charge,
                        completed_utc=excluded.completed_utc;
                    """;
                command.Parameters.AddWithValue("$path", file.RelativePath);
                command.Parameters.AddWithValue("$bytes", file.ByteCount);
                command.Parameters.AddWithValue("$items", file.ItemCount);
                command.Parameters.AddWithValue("$sha", file.Sha256);
                command.Parameters.AddWithValue("$ru", file.RequestCharge);
                command.Parameters.AddWithValue(
                    "$completed", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
            }
            if (checkpoint is not null)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = UpsertCheckpointSql;
                command.Parameters.AddWithValue("$scope", checkpoint.Scope);
                command.Parameters.AddWithValue("$name", checkpoint.Name);
                command.Parameters.AddWithValue("$value", checkpoint.Value);
                command.Parameters.AddWithValue(
                    "$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task InvalidateFileAsync(
        string relativePath,
        string reason,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM files WHERE relative_path=$path;";
            command.Parameters.AddWithValue("$path", relativePath);
            command.ExecuteNonQuery();
        }
        finally
        {
            gate.Release();
        }
        var path = ResolvePath(relativePath);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"The invalid checkpoint file '{relativePath}' could not be removed.", error);
        }
        logger.Warning(
            "Backup checkpoint file invalidated. File={File} Reason={Reason}",
            relativePath, reason);
    }

    private string ResolvePath(string relativePath)
    {
        if (relativePath.Contains(':', StringComparison.Ordinal) ||
            relativePath.StartsWith('/') ||
            relativePath.StartsWith('\\') ||
            relativePath.Split(['/', '\\'], StringSplitOptions.None)
                .Any(part => part is "" or "." or ".."))
        {
            throw new InvalidDataException("Backup checkpoint path is unsafe.");
        }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(operationRoot)) +
            Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(
            root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(
                root,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
        {
            throw new InvalidDataException("Backup checkpoint path escapes its operation root.");
        }
        return path;
    }

    private static string GetOperationRoot(
        string workingDirectory,
        CosmosLab.Common.LtrResumeSettings resume,
        BackupOperationDescriptor descriptor) =>
        GetOperationRoot(
            workingDirectory, resume, descriptor.Api, descriptor.AccountName, descriptor.BackupId);

    private static string GetOperationRoot(
        string workingDirectory,
        CosmosLab.Common.LtrResumeSettings resume,
        string api,
        string accountName,
        string backupId) =>
        Path.Combine(
            workingDirectory,
            resume.StateDirectory,
            api,
            accountName,
            backupId);

    private static bool TryParseStartedUtc(
        string value,
        out DateTimeOffset startedUtc) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out startedUtc);

    private static void ValidateOperationSegment(string value, string description)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value is "." or ".." ||
            Path.IsPathRooted(value) ||
            value.IndexOfAny(['/', '\\']) >= 0 ||
            value.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Backup operation {description} is not safe for cleanup.");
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

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        connection.Close();
        await connection.DisposeAsync();
        await operationLock.DisposeAsync();
        gate.Dispose();
    }

    private const string UpsertCheckpointSql = """
        INSERT INTO checkpoints(scope,name,value,updated_utc)
        VALUES($scope,$name,$value,$updated)
        ON CONFLICT(scope,name) DO UPDATE SET
            value=excluded.value,
            updated_utc=excluded.updated_utc;
        """;

    private sealed record CheckpointWrite(string Scope, string Name, string Value);
}
