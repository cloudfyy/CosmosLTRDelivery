using CosmosLab.LTRTool;
using System.Text.Json;
using Serilog;
using CosmosLab.Common;

var loggingConfigured = false;
try
{
    if (args.FirstOrDefault() == "restore")
    {
        var restoreOptions = RestoreOptions.Parse(args);
        var restoreConfiguration = RestoreConfiguration.Load(restoreOptions.ConfigurationPath);
        using var restoreLogger = LtrLogging.Create(
            restoreConfiguration.CloudName, restoreOptions.LogLevel);
        Log.Logger = restoreLogger;
        loggingConfigured = true;
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            var restoreCloud = CloudEnvironment.For(restoreConfiguration.CloudName);
            var restoreCredential = restoreCloud.CreateCredential(
                restoreConfiguration.ManagedIdentityClientId);
            using var restoreTarget = new RestoreTargetReader(
                restoreCloud, restoreCredential, restoreConfiguration.MaxRuPerSecond, restoreLogger);
            var restoreSource = new BlobRecoverySetSource(
                restoreConfiguration.Source, restoreCredential, restoreConfiguration.Resume);
            var plan = await new RestoreApplication(
                    restoreConfiguration, restoreSource, restoreTarget, restoreLogger)
                .RunAsync(cancellation.Token);
            Console.WriteLine(JsonSerializer.Serialize(plan, LtrJson.Options));
            return plan.Status == "Ready" ? 0 : 2;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
    var options = LtrOptions.Parse(args);
    using var logger = LtrLogging.Create(options);
    Log.Logger = logger;
    loggingConfigured = true;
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
    return 0;
}
catch (ArgumentException error)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}
catch (LtrHelpRequestedException help)
{
    Console.WriteLine(help.Usage);
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("LTR operation cancelled. Restore staging files, if any, were retained.");
    return 130;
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
    return 1;
}
finally
{
    Log.CloseAndFlush();
}
