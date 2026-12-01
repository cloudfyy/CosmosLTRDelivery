using CosmosLab.Common;
using System.Text.Json;
using Serilog;
using Serilog.Context;

namespace CosmosLab.LTRTool;

public sealed class RestoreApplication(
    RestoreConfiguration configuration,
    IRecoverySetSource source,
    IRestoreTargetReader target,
    ILogger logger)
{
    public async Task<RestorePlan> RunAsync(CancellationToken cancellationToken = default)
    {
        configuration.Validate();
        var restoreId = $"restore-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}";
        using var context = LogContext.PushProperty("restoreId", restoreId);
        var root = Path.GetFullPath(Path.Combine(
            configuration.WorkingDirectory ?? Path.Combine(Path.GetTempPath(), "cosmos-ltr-restore"),
            restoreId));
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(root);
        }
        else
        {
            Directory.CreateDirectory(root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        logger.Information(
            "Restore planning started. Stage={Stage} SourceAccount={SourceAccount} Month={Month} " +
            "TargetAccount={TargetAccount} WriteMode={WriteMode} WorkingDirectory={WorkingDirectory}",
            "start", configuration.Source.Account, configuration.Source.Month,
            configuration.Target.AccountName, configuration.WriteMode, root);
        try
        {
            var sourceReader = new RecoverySetReader(source, logger);
            var builder = new RestorePlanBuilder(sourceReader, target, logger);
            var plan = await builder.BuildAsync(configuration, root, restoreId, cancellationToken);
            await using (var stream = new FileStream(
                plan.PlanPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, plan,
                    new JsonSerializerOptions(LtrJson.Options) { WriteIndented = true }, cancellationToken);
            }
            logger.Information(
                "Restore planning completed. Stage={Stage} Status={Status} Resources={ResourceCount} " +
                "Errors={ErrorCount} PlanPath={PlanPath} DataWritten={DataWritten}",
                "completed", plan.Status, plan.Resources.Length,
                plan.Findings.Count(finding => finding.Severity == "Error"), plan.PlanPath, false);
            return plan;
        }
        catch (Exception error)
        {
            logger.Error(error,
                "Restore planning failed. Stage={Stage} WorkingDirectory={WorkingDirectory} DataWritten={DataWritten}",
                "failed", root, false);
            throw;
        }
    }
}
