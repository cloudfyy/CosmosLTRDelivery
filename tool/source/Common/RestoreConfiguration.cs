using System.Globalization;
using System.Text.Json.Serialization;

namespace CosmosLab.Common;

public enum RestoreWriteMode
{
    CreateOnly,
    Upsert
}

public sealed record RestoreSourceSettings(
    string BlobEndpoint,
    string Container,
    string Account,
    string Month);

public sealed record RestoreTargetSettings(
    string AccountResourceId,
    string Database,
    Dictionary<string, string> Containers)
{
    [JsonIgnore]
    public string AccountName => AccountResourceId.Trim('/').Split('/')[7];
}

public sealed record RestoreConfiguration(
    string CloudName,
    RestoreSourceSettings Source,
    RestoreTargetSettings Target,
    string? ManagedIdentityClientId = null,
    string? WorkingDirectory = null,
    RestoreWriteMode WriteMode = RestoreWriteMode.CreateOnly,
    double MaxRuPerSecond = 200,
    LtrResumeSettings? Resume = null)
{
    public static RestoreConfiguration Load(string path)
    {
        var configuration = LtrConfiguration.Load(path);
        if (configuration.Restore is null)
        {
            throw new InvalidDataException(
                "The unified configuration does not contain a restore section.");
        }
        var restore = configuration.Restore;
        var resolved = new RestoreConfiguration(
            configuration.CloudName,
            restore.Source,
            restore.Target,
            restore.ManagedIdentityClientId,
            restore.WorkingDirectory,
            restore.WriteMode,
            restore.MaxRuPerSecond,
            restore.Resume);
        resolved.Validate();
        return resolved;
    }

    public void Validate()
    {
        var cloud = CloudEnvironment.For(CloudName);
        ArgumentNullException.ThrowIfNull(Source);
        ArgumentNullException.ThrowIfNull(Target);
        LtrConfiguration.ValidateEndpoint(Source.BlobEndpoint, cloud.BlobSuffix, "Restore Blob endpoint");
        LabConfiguration.ValidateBlobContainerName(Source.Container);
        LabConfiguration.ValidateCosmosAccountName(Source.Account);
        if (!DateTime.TryParseExact(Source.Month, "yyyy-MM", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
        {
            throw new ArgumentException("Restore source month must use yyyy-MM.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(Target.AccountResourceId);
        LtrConfiguration.ValidateAccountResourceId(Target.AccountResourceId);
        LabConfiguration.ValidateCosmosAccountName(Target.AccountName);
        ValidateName(Target.AccountResourceId.Trim('/').Split('/')[3], "Target resource group");
        ValidateName(Target.Database, "Target database");
        ArgumentNullException.ThrowIfNull(Target.Containers);
        if (Target.Containers.Count is < 1 or > 25 ||
            Target.Containers.Values.Distinct(StringComparer.Ordinal).Count() != Target.Containers.Count)
        {
            throw new ArgumentException(
                "Restore target containers must map 1-25 source names to distinct target names.");
        }
        foreach (var mapping in Target.Containers)
        {
            ValidateName(mapping.Key, "Source container/graph");
            ValidateName(mapping.Value, "Target container/graph");
        }
        if (ManagedIdentityClientId is not null &&
            !Guid.TryParse(ManagedIdentityClientId, out _))
        {
            throw new ArgumentException("Restore managedIdentityClientId must be a GUID when provided.");
        }
        if (WorkingDirectory is not null && string.IsNullOrWhiteSpace(WorkingDirectory))
        {
            throw new ArgumentException("Restore workingDirectory cannot be empty when provided.");
        }
        if (!Enum.IsDefined(WriteMode))
        {
            throw new ArgumentException("Restore writeMode must be CreateOnly or Upsert.");
        }
        if (!double.IsFinite(MaxRuPerSecond) || MaxRuPerSecond is < 1 or > 1_000_000)
        {
            throw new ArgumentException("Restore maxRuPerSecond must be from 1 to 1000000.");
        }
        Resume?.Validate("Restore");
    }

    private static void ValidateName(string value, string description)
    {
        LabConfiguration.ValidateIdentifier(value, description);
        if (value is "." or "..")
        {
            throw new ArgumentException($"{description} cannot be '.' or '..'.");
        }
    }
}
