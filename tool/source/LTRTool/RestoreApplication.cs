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
    private static readonly JsonSerializerOptions ReportOptions =
        new(LtrJson.Options) { WriteIndented = true };

    public Task<RestorePlan> RunAsync(CancellationToken cancellationToken = default) =>
        PrepareAndRunAsync(
            forApply: false, static (plan, _, _) => Task.FromResult(plan), cancellationToken);

    internal Task<RestoreApplyResult> RunApplyAsync(
        IRestoreTargetWriter writer, CancellationToken cancellationToken = default)
    {
        if (configuration.WriteMode != RestoreWriteMode.CreateOnly)
        {
            throw new ArgumentException("Apply requires restore.writeMode CreateOnly.");
        }
        return PrepareAndRunAsync(
            forApply: true, (plan, index, token) => ApplyAsync(plan, index, writer, token),
            cancellationToken);
    }

    private async Task<T> PrepareAndRunAsync<T>(
        bool forApply,
        Func<RestorePlan, RestoreDataInspector, CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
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
            "Restore preflight started. Stage={Stage} Mode={Mode} SourceAccount={SourceAccount} Month={Month} " +
            "TargetAccount={TargetAccount} WriteMode={WriteMode} WorkingDirectory={WorkingDirectory}",
            "start", forApply ? "Apply" : "Plan", configuration.Source.Account, configuration.Source.Month,
            configuration.Target.AccountName, configuration.WriteMode, root);
        var indexPath = Path.Combine(root, "analysis", "identities.db");
        try
        {
            var recoverySet = await new RecoverySetReader(source, logger).ReadAsync(
                configuration, Path.Combine(root, "source"), cancellationToken);
            using var index = new RestoreDataInspector(
                indexPath, logger.ForContext("stage", "sourceValidation"), capturePayloads: forApply);
            var plan = await new RestorePlanBuilder(target, logger).BuildAsync(
                configuration, recoverySet, index, root, restoreId, forApply, cancellationToken);
            await WriteReportAsync(plan.PlanPath, plan, cancellationToken);
            logger.Information(
                "Restore preflight completed. Status={Status} Resources={ResourceCount} " +
                "Errors={ErrorCount} PlanPath={PlanPath}",
                plan.Status, plan.Resources.Length,
                plan.Findings.Count(finding => finding.Severity == "Error"), plan.PlanPath);
            return await execute(plan, index, cancellationToken);
        }
        finally
        {
            if (forApply && File.Exists(indexPath))
            {
                try
                {
                    File.Delete(indexPath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    logger.Warning(error,
                        "Could not remove the temporary Apply index. IndexPath={IndexPath}", indexPath);
                }
            }
        }
    }

    private async Task<RestoreApplyResult> ApplyAsync(
        RestorePlan plan, RestoreDataInspector index, IRestoreTargetWriter writer,
        CancellationToken cancellationToken)
    {
        var reportPath = Path.Combine(plan.WorkingDirectory, "apply.json");
        var writesStarted = false;
        long recordsCreated = 0;
        var verifiedResources = 0;
        var status = plan.Status == "Ready" ? "Failed" : "Blocked";
        RestoreApplyResult report;
        try
        {
            if (plan.Status == "Ready")
            {
                var api = Enum.Parse<LtrApi>(plan.Api);
                var kinds = api == LtrApi.NoSql ? new[] { "item" } : ["vertex", "edge"];
                foreach (var resource in plan.Resources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    logger.Information(
                        "Creating restore records. Stage={Stage} TargetContainer={Container}",
                        "apply", resource.TargetContainer);
                    var initialCount = recordsCreated;
                    foreach (var kind in kinds)
                    {
                        foreach (var record in index.ReadPayloads(resource.SourceContainer, kind, cancellationToken))
                        {
                            writesStarted = true;
                            await writer.CreateAsync(resource, kind, record, cancellationToken);
                            recordsCreated++;
                        }
                    }
                    var expected = new RestoreTargetCounts(
                        resource.ExpectedDocuments, resource.Vertices, resource.Edges);
                    var actual = await writer.CountAsync(api, resource.TargetContainer, cancellationToken);
                    if (actual != expected ||
                        recordsCreated - initialCount != expected.Documents + expected.Vertices + expected.Edges)
                    {
                        logger.Error(
                            "Restore readback count mismatch. Container={Container} Expected={@Expected} Actual={@Actual}",
                            resource.TargetContainer, expected, actual);
                        throw new InvalidDataException(
                            $"Restore readback did not match the plan for '{resource.TargetContainer}'.");
                    }
                    verifiedResources++;
                    logger.Information(
                        "Restore target verified. Container={Container} Documents={Documents} Vertices={Vertices} Edges={Edges}",
                        resource.TargetContainer, actual.Documents, actual.Vertices, actual.Edges);
                }
                cancellationToken.ThrowIfCancellationRequested();
                status = "Completed";
            }
        }
        finally
        {
            if (status == "Failed" && cancellationToken.IsCancellationRequested)
            {
                status = "Cancelled";
            }
            report = new RestoreApplyResult(
                "restoreApply", status, plan.RestoreId, plan.PlanPath, reportPath,
                writesStarted, recordsCreated, verifiedResources);
            try
            {
                await WriteReportAsync(reportPath, report, CancellationToken.None);
            }
            catch (Exception error) when (
                (status is "Failed" or "Cancelled") && error is IOException or UnauthorizedAccessException)
            {
                logger.Error(error, "Could not persist failed Apply report. ReportPath={ReportPath}", reportPath);
            }
            if (writesStarted && status != "Completed")
            {
                logger.Warning(
                    "Apply did not complete; the target may contain partial writes. Use a fresh empty target. " +
                    "Status={Status} RecordsCreated={RecordsCreated} ReportPath={ReportPath}",
                    status, recordsCreated, reportPath);
            }
        }
        return report;
    }

    private static async Task WriteReportAsync<T>(
        string path, T report, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, report, ReportOptions, cancellationToken);
    }
}
