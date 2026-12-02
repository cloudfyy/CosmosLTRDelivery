using System.Text.Json;
using System.Text.Json.Serialization;

namespace CosmosLab.Common;

public sealed record LtrNoSqlSettings(
    string Endpoint,
    string Database,
    string[] Containers,
    string? AccountResourceId = null);

public sealed record LtrGremlinSettings(
    string AccountResourceId,
    string Hostname,
    string Database,
    string[] Graphs);

public sealed record LtrStorageSettings(
    string BlobEndpoint,
    string[]? Containers = null,
    string? ReplicaBlobEndpoint = null);

public sealed record LtrLoggingSettings(
    bool LocalEnabled = true,
    string LocalDirectory = ".ltr-logs",
    int LocalRetentionDays = 30,
    bool BlobEnabled = false,
    string? BlobContainer = null,
    string BlobPrefix = "cosmos-ltr/audit",
    int BlobFlushIntervalSeconds = 5,
    int BlobBatchSize = 256)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(LocalDirectory) ||
            Path.IsPathRooted(LocalDirectory) ||
            LocalDirectory.Split(['/', '\\'], StringSplitOptions.None)
                .Any(segment => segment is "" or "." or "..") ||
            LocalDirectory.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Logging localDirectory must be a safe relative path.");
        }
        if (LocalRetentionDays is < 1 or > 3_650)
        {
            throw new ArgumentException(
                "Logging localRetentionDays must be from 1 to 3650.");
        }
        if (BlobEnabled)
        {
            if (string.IsNullOrWhiteSpace(BlobContainer))
            {
                throw new ArgumentException(
                    "Logging blobContainer is required when Blob audit logging is enabled.");
            }
            LabConfiguration.ValidateBlobContainerName(BlobContainer);
        }
        if (string.IsNullOrWhiteSpace(BlobPrefix) ||
            BlobPrefix.StartsWith('/') ||
            BlobPrefix.StartsWith('\\') ||
            BlobPrefix.Contains('\\') ||
            BlobPrefix.Split('/', StringSplitOptions.None)
                .Any(segment => segment is "" or "." or ".."))
        {
            throw new ArgumentException(
                "Logging blobPrefix must be a safe relative Blob prefix.");
        }
        if (BlobFlushIntervalSeconds is < 1 or > 60)
        {
            throw new ArgumentException(
                "Logging blobFlushIntervalSeconds must be from 1 to 60.");
        }
        if (BlobBatchSize is < 1 or > 1_000)
        {
            throw new ArgumentException(
                "Logging blobBatchSize must be from 1 to 1000.");
        }
    }
}

public enum NoSqlChangeFeedMode
{
    LatestVersion,
    AllVersionsAndDeletes
}

public sealed record LtrResumeSettings(
    bool Enabled = true,
    string StateDirectory = ".ltr-resume",
    int TransferBlockSizeMiB = 32,
    int LeaseDurationSeconds = 60,
    int StaleOperationRetentionDays = 7,
    int NoSqlPageSize = 500,
    int NoSqlMaxPageBytesMiB = 64,
    int GremlinPageSize = 500,
    int GremlinMaxPageBytesMiB = 64,
    int WriteConcurrency = 4)
{
    public void Validate(string scope)
    {
        if (string.IsNullOrWhiteSpace(StateDirectory) ||
            Path.IsPathRooted(StateDirectory) ||
            StateDirectory.Split(['/', '\\'], StringSplitOptions.None)
                .Any(segment => segment is "" or "." or "..") ||
            StateDirectory.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"{scope} resume stateDirectory must be a safe relative path.");
        }
        if (TransferBlockSizeMiB is < 1 or > 256)
        {
            throw new ArgumentException(
                $"{scope} resume transferBlockSizeMiB must be from 1 to 256.");
        }
        if (LeaseDurationSeconds is < 15 or > 60)
        {
            throw new ArgumentException(
                $"{scope} resume leaseDurationSeconds must be from 15 to 60.");
        }
        if (StaleOperationRetentionDays is < 1 or > 365)
        {
            throw new ArgumentException(
                $"{scope} resume staleOperationRetentionDays must be from 1 to 365.");
        }
        if (NoSqlPageSize is < 1 or > 1_000)
        {
            throw new ArgumentException(
                $"{scope} resume noSqlPageSize must be from 1 to 1000.");
        }
        if (NoSqlMaxPageBytesMiB is < 1 or > 1_024)
        {
            throw new ArgumentException(
                $"{scope} resume noSqlMaxPageBytesMiB must be from 1 to 1024.");
        }
        if (GremlinPageSize is < 1 or > 1_000)
        {
            throw new ArgumentException(
                $"{scope} resume gremlinPageSize must be from 1 to 1000.");
        }
        if (GremlinMaxPageBytesMiB is < 1 or > 1_024)
        {
            throw new ArgumentException(
                $"{scope} resume gremlinMaxPageBytesMiB must be from 1 to 1024.");
        }
        if (WriteConcurrency is < 1 or > 64)
        {
            throw new ArgumentException(
                $"{scope} resume writeConcurrency must be from 1 to 64.");
        }
    }

    [JsonIgnore]
    public int TransferBlockSizeBytes =>
        checked(TransferBlockSizeMiB * 1024 * 1024);

    [JsonIgnore]
    public long NoSqlMaxPageBytes => checked(NoSqlMaxPageBytesMiB * 1024L * 1024);

    [JsonIgnore]
    public long GremlinMaxPageBytes => checked(GremlinMaxPageBytesMiB * 1024L * 1024);
}

public sealed record LtrBackupSettings(
    string? ManagedIdentityClientId = null,
    int RetentionMonths = 13,
    string? NoSqlContainer = null,
    string? GremlinContainer = null,
    string? WorkingDirectory = null,
    LtrResumeSettings? Resume = null,
    NoSqlChangeFeedMode NoSqlChangeFeedMode = NoSqlChangeFeedMode.AllVersionsAndDeletes);

public sealed record LtrRestoreSettings(
    RestoreSourceSettings Source,
    RestoreTargetSettings Target,
    string? ManagedIdentityClientId = null,
    string? WorkingDirectory = null,
    RestoreWriteMode WriteMode = RestoreWriteMode.CreateOnly,
    double MaxRuPerSecond = 200,
    LtrResumeSettings? Resume = null);

public sealed record LtrConfiguration(
    string CloudName,
    LtrStorageSettings Storage,
    LtrNoSqlSettings? NoSql = null,
    LtrGremlinSettings? Gremlin = null,
    LtrBackupSettings? Backup = null,
    string? PrivateEndpointSubnet = null,
    LtrRestoreSettings? Restore = null,
    LtrLoggingSettings? Logging = null)
{
    public static LtrConfiguration Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "LTR configuration file was not found.",
                path);
        }
        var configuration = JsonSerializer.Deserialize<LtrConfiguration>(
            File.ReadAllText(path),
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                Converters =
                {
                    new JsonStringEnumConverter<NoSqlChangeFeedMode>(allowIntegerValues: false),
                    new JsonStringEnumConverter<RestoreWriteMode>(allowIntegerValues: false)
                }
            }) ?? throw new InvalidDataException("The LTR configuration is empty.");
        configuration.Validate();
        return configuration;
    }

    public void Validate()
    {
        var cloud = CloudEnvironment.For(CloudName);
        ArgumentNullException.ThrowIfNull(Storage);
        ValidateEndpoint(Storage.BlobEndpoint, cloud.BlobSuffix, "Storage Blob endpoint");
        if (!string.IsNullOrWhiteSpace(Storage.ReplicaBlobEndpoint))
        {
            ValidateEndpoint(
                Storage.ReplicaBlobEndpoint,
                cloud.BlobSuffix,
                "Storage replica Blob endpoint");
        }
        if (Storage.Containers is not null)
        {
            ValidateNames(Storage.Containers, 1, 25, "backup storage containers");
        }
        Logging?.Validate();

        if (NoSql is not null)
        {
            ValidateEndpoint(NoSql.Endpoint, cloud.DocumentSuffix, "NoSQL endpoint");
            LabConfiguration.ValidateIdentifier(NoSql.Database, "NoSQL database");
            ValidateNames(NoSql.Containers, 1, 25, "NoSQL containers");
            if (!string.IsNullOrWhiteSpace(NoSql.AccountResourceId))
            {
                ValidateAccountResourceId(NoSql.AccountResourceId);
            }
        }

        if (Gremlin is not null)
        {
            LabConfiguration.ValidateIdentifier(Gremlin.Database, "Gremlin database");
            ValidateNames(Gremlin.Graphs, 1, 25, "Gremlin graphs");
            ValidateAccountResourceId(Gremlin.AccountResourceId);
            var accountName = Gremlin.AccountResourceId.Trim('/').Split('/')[^1];
            if (!string.Equals(
                Gremlin.Hostname.TrimEnd('.'),
                $"{accountName}.{cloud.GremlinSuffix}",
                StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "The Gremlin accountResourceId and hostname must identify the same account.");
            }
        }

        if (Backup is not null)
        {
            if (!string.IsNullOrWhiteSpace(Backup.ManagedIdentityClientId) &&
                !Guid.TryParse(Backup.ManagedIdentityClientId, out _))
            {
                throw new ArgumentException(
                    "Backup managedIdentityClientId must be a GUID when provided.");
            }
            if (Backup.RetentionMonths is < 1 or > 120)
            {
                throw new ArgumentException(
                    "Backup retentionMonths must be from 1 to 120.");
            }
            if (Backup.WorkingDirectory is not null &&
                string.IsNullOrWhiteSpace(Backup.WorkingDirectory))
            {
                throw new ArgumentException(
                    "Backup workingDirectory cannot be empty when provided.");
            }
            if (!Enum.IsDefined(Backup.NoSqlChangeFeedMode))
            {
                throw new ArgumentException(
                    "Backup noSqlChangeFeedMode must be LatestVersion or AllVersionsAndDeletes.");
            }
            if (!string.IsNullOrWhiteSpace(Backup.NoSqlContainer))
            {
                LabConfiguration.ValidateIdentifier(
                    Backup.NoSqlContainer,
                    "NoSQL backup storage container");
            }
            if (!string.IsNullOrWhiteSpace(Backup.GremlinContainer))
            {
                LabConfiguration.ValidateIdentifier(
                    Backup.GremlinContainer,
                    "Gremlin backup storage container");
            }
            Backup.Resume?.Validate("Backup");
        }
        if (Restore is not null)
        {
            new RestoreConfiguration(
                CloudName,
                Restore.Source,
                Restore.Target,
                Restore.ManagedIdentityClientId,
                Restore.WorkingDirectory,
                Restore.WriteMode,
                Restore.MaxRuPerSecond,
                Restore.Resume).Validate();
        }
    }

    private static void ValidateNames(
        string[] names,
        int minimum,
        int maximum,
        string description)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Length < minimum ||
            names.Length > maximum ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length)
        {
            throw new ArgumentException(
                $"{description} must contain {minimum} to {maximum} distinct names.");
        }
        foreach (var name in names)
        {
            LabConfiguration.ValidateIdentifier(name, description);
        }
    }

    internal static void ValidateEndpoint(
        string endpoint,
        string hostSuffix,
        string description)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port != 443 ||
            uri.UserInfo != "" ||
            uri.AbsolutePath != "/" ||
            uri.Query != "" ||
            uri.Fragment != "" ||
            !uri.Host.EndsWith($".{hostSuffix}", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"{description} must be an HTTPS account endpoint in {hostSuffix}.");
        }
    }

    internal static void ValidateAccountResourceId(string resourceId)
    {
        var segments = resourceId.Trim('/').Split('/');
        if (segments.Length != 8 ||
            segments[0] != "subscriptions" ||
            !Guid.TryParse(segments[1], out _) ||
            segments[2] != "resourceGroups" ||
            string.IsNullOrWhiteSpace(segments[3]) ||
            segments[4] != "providers" ||
            segments[5] != "Microsoft.DocumentDB" ||
            segments[6] != "databaseAccounts" ||
            string.IsNullOrWhiteSpace(segments[7]))
        {
            throw new ArgumentException(
                "Cosmos accountResourceId must be a full Azure resource ID.");
        }
    }
}
