namespace CosmosLab.LTRTool;

public enum RestoreMode
{
    Plan,
    Apply
}

public sealed record RestoreOptions(
    string ConfigurationPath, string LogLevel, RestoreMode Mode = RestoreMode.Plan)
{
    public static RestoreOptions Parse(string[] arguments)
    {
        if (arguments.Length == 0 || arguments[0] != "restore")
        {
            throw new ArgumentException("Expected the restore command.");
        }
        var values = LtrOptions.ParseArguments(arguments);
        if (values.Remove("--help", out _))
        {
            throw new LtrHelpRequestedException(Usage);
        }
        if (!values.Remove("--config", out var path))
        {
            throw new ArgumentException("Restore requires an explicit --config FILE.");
        }
        var mode = RestoreMode.Plan;
        if (values.Remove("--mode", out var modeText))
        {
            mode = modeText.ToUpperInvariant() switch
            {
                "PLAN" => RestoreMode.Plan,
                "APPLY" => RestoreMode.Apply,
                _ => throw new ArgumentException("Restore --mode must be Plan or Apply.")
            };
        }
        var level = values.Remove("--log-level", out var logLevel)
            ? logLevel
            : Environment.GetEnvironmentVariable("COSMOS_LTR_LOG_LEVEL") ?? "Verbose";
        if (values.Count != 0)
        {
            throw new ArgumentException($"Unknown restore option '{values.Keys.First()}'.");
        }
        return new RestoreOptions(path, level, mode);
    }

    public static string Usage => """
LTRTool restore --config FILE [--mode Plan|Apply] [--log-level Verbose]

The config is the same unified configuration used for backup; it must contain a restore section.
Plan (default) is read-only. Apply creates records in pre-created, empty NoSQL or Gremlin
targets in a separate account. It requires CreateOnly and an isolated target with no other writers.
No schema, throughput, or backup blobs are changed. Apply does not overwrite, delete, roll back,
or resume. If writes may have started, use a fresh empty target after failure.
Reports and staging files are retained in restore workingDirectory.
Exit codes: 0 = plan ready or Apply completed, 2 = blocked or invalid arguments,
1 = operation failed, 130 = cancelled.
""";
}
