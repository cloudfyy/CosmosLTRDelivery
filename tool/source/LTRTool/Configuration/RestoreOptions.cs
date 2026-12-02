namespace CosmosLab.LTRTool;

public sealed record RestoreOptions(string ConfigurationPath, string LogLevel)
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
        if (values.Remove("--mode", out var mode) &&
            !mode.Equals("Plan", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Only --mode Plan is implemented. Restore planning never writes target data.");
        }
        var level = values.Remove("--log-level", out var logLevel)
            ? logLevel
            : Environment.GetEnvironmentVariable("COSMOS_LTR_LOG_LEVEL") ?? "Verbose";
        if (values.Count != 0)
        {
            throw new ArgumentException($"Unknown restore option '{values.Keys.First()}'.");
        }
        return new RestoreOptions(path, level);
    }

    public static string Usage => """
LTRTool restore --config FILE [--mode Plan] [--log-level Verbose]

Read-only recovery-set validation and planning for pre-created NoSQL/Gremlin targets.
The config is the same unified configuration used for backup; it must contain a restore section.
No target data, schema, throughput, or backup blobs are changed.
Apply, overwrite execution, and resume execution are not implemented.
The JSON plan and staging files are retained in restore workingDirectory.
Exit codes: 0 = plan ready, 2 = plan blocked or invalid arguments, 1 = operation failed.
""";
}
