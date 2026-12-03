using CosmosLab.LTRTool;
using System.Text.Json;
using Serilog;
using CosmosLab.Common;

LtrLoggingSession? logging = null;
var loggingConfigured = false;
var exitCode = 1;
try
{
    if (args.FirstOrDefault() == "restore")
    {
        var restoreOptions = RestoreOptions.Parse(args);
        var ltrConfiguration = LtrConfiguration.Load(restoreOptions.ConfigurationPath);
        var restoreConfiguration = RestoreConfiguration.Load(restoreOptions.ConfigurationPath);
        var restoreCloud = CloudEnvironment.For(restoreConfiguration.CloudName);
        var restoreCredential = restoreCloud.CreateCredential(
            restoreConfiguration.ManagedIdentityClientId);
        var restoreWorkingDirectory = Path.GetFullPath(
            restoreConfiguration.WorkingDirectory ??
            Path.Combine(Path.GetTempPath(), "cosmos-ltr-restore"));
        logging = LtrLogging.Create(
            "restore",
            restoreConfiguration.CloudName,
            restoreOptions.LogLevel,
            restoreWorkingDirectory,
            ltrConfiguration.Logging,
            new Uri(ltrConfiguration.Storage.BlobEndpoint),
            restoreCredential);
        var restoreLogger = logging.Logger;
        Log.Logger = restoreLogger;
        loggingConfigured = true;
        Log.Information(
            "Audit logging started. RunId={RunId} LocalLogPath={LocalLogPath} BlobLogPath={BlobLogPath}",
            logging.RunId, logging.LocalLogPath, logging.BlobLogPath);
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            using var restoreTarget = new RestoreTargetReader(
                restoreCloud, restoreCredential, restoreConfiguration.MaxRuPerSecond, restoreLogger);
            var restoreSource = new BlobRecoverySetSource(
                restoreConfiguration.Source, restoreCredential, restoreConfiguration.Resume);
            var application = new RestoreApplication(
                restoreConfiguration, restoreSource, restoreTarget, restoreLogger);
            if (restoreOptions.Mode == RestoreMode.Apply)
            {
                using var writer = restoreTarget.CreateWriter(restoreConfiguration, restoreLogger);
                var result = await application.RunApplyAsync(writer, cancellation.Token);
                Console.WriteLine(JsonSerializer.Serialize(result, LtrJson.Options));
                exitCode = result.Status == "Completed" ? 0 : 2;
            }
            else
            {
                var plan = await application.RunAsync(cancellation.Token);
                Console.WriteLine(JsonSerializer.Serialize(plan, LtrJson.Options));
                exitCode = plan.Status == "Ready" ? 0 : 2;
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
    else
    {
        var options = LtrOptions.Parse(args);
        var ltrConfiguration = LtrConfiguration.Load(options.ConfigurationPath);
        if (!string.Equals(
                ltrConfiguration.CloudName,
                options.CloudName,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The configuration cloud '{ltrConfiguration.CloudName}' does not match '{options.CloudName}'.");
        }
        var cloud = CloudEnvironment.For(options.CloudName);
        var credential = cloud.CreateCredential(
            options.ManagedIdentityClientId ??
            ltrConfiguration.Backup?.ManagedIdentityClientId);
        var blobEndpoint = options.StorageBlobEndpoint is not null
            ? new Uri(options.StorageBlobEndpoint)
            : options.StorageAccountName is not null
                ? new Uri($"https://{options.StorageAccountName}.{cloud.BlobSuffix}/")
                : new Uri(ltrConfiguration.Storage.BlobEndpoint);
        var operation = options.Command == LtrCommand.Inventory ? "inventory" : "backup";
        logging = LtrLogging.Create(
            operation,
            options.CloudName,
            options.LogLevel,
            options.ResolveWorkingDirectory(ltrConfiguration),
            ltrConfiguration.Logging,
            blobEndpoint,
            credential);
        var logger = logging.Logger;
        Log.Logger = logger;
        loggingConfigured = true;
        Log.Information(
            "Audit logging started. RunId={RunId} LocalLogPath={LocalLogPath} BlobLogPath={BlobLogPath}",
            logging.RunId, logging.LocalLogPath, logging.BlobLogPath);
        await using var application = new LtrApplication(options, logger);
        if (options.Command == LtrCommand.Inventory)
        {
            var result = await application.InventoryAsync();
            Console.WriteLine(JsonSerializer.Serialize(
                new
                {
                    operation = "inventory",
                    status = result.Status,
                    result
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Log.Information(
                "LTR inventory completed for {RecoverySetCount} recovery sets",
                result.RecoverySets.Length);
        }
        else
        {
            var result = await application.RunAsync();
            Log.Information("LTR export completed {@Result}", result);
        }
        exitCode = 0;
    }
}
catch (ArgumentException error)
{
    if (loggingConfigured)
    {
        Log.Error(error, "LTR operation arguments or configuration were rejected");
    }
    Console.Error.WriteLine(error.Message);
    exitCode = 2;
}
catch (LtrHelpRequestedException help)
{
    Console.WriteLine(help.Usage);
    exitCode = 0;
}
catch (OperationCanceledException)
{
    if (loggingConfigured)
    {
        Log.Warning("LTR operation cancelled");
    }
    Console.Error.WriteLine("LTR operation cancelled. Restore staging files, if any, were retained.");
    exitCode = 130;
}
catch (Exception error)
{
    if (loggingConfigured)
    {
        Log.Fatal(error, "LTR operation failed");
    }
    else
    {
        Console.Error.WriteLine($"LTR operation failed: {error}");
    }
    exitCode = 1;
}
finally
{
    if (logging is not null)
    {
        try
        {
            await logging.DisposeAsync();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Audit logging flush failed: {error}");
            exitCode = 1;
        }
    }
    else
    {
        Log.CloseAndFlush();
    }
}
return exitCode;
