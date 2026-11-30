using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.MlIntegration;
using SolarOps.Api.Infrastructure.Errors;
using SolarOps.Api.Infrastructure.Jobs;
using SolarOps.Api.Infrastructure.Persistence;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>Outcome of one run over the monitored installations.</summary>
public sealed record MaintenanceRiskRunResult(DateOnly Day, int Installations, int Succeeded, int Skipped, int Failed);

/// <summary>Evaluates the fault risk of every monitored installation for the previous local day (#471).</summary>
public interface IMaintenanceRiskRun
{
    /// <param name="onlyMissing">True leaves out installations whose day is already evaluated; false evaluates them again.</param>
    /// <param name="ct">Cancellation.</param>
    Task<MaintenanceRiskRunResult> RunAsync(bool onlyMissing, CancellationToken ct);
}

/// <summary>
/// The same rules as <see cref="MlScheduledAnalysis"/>: one scope per installation, an installation that cannot be
/// evaluated is skipped, and an unavailable service (also a missing model) stops the run.
/// </summary>
internal sealed class MaintenanceRiskRun(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<MaintenanceRiskRun> logger) : IMaintenanceRiskRun
{
    public async Task<MaintenanceRiskRunResult> RunAsync(bool onlyMissing, CancellationToken ct)
    {
        var day = DailyFeatureBuilder.LocalDay(timeProvider.GetUtcNow(), MaintenanceRiskService.Zone).AddDays(-1);
        List<Guid> installations;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var monitored = db.Set<Installation>().AsNoTracking().Where(i => i.MonitoringEnabled);
            if (onlyMissing)
            {
                monitored = monitored.Where(i =>
                    !db.Set<MaintenanceRiskAssessment>().Any(a => a.InstallationId == i.Id && a.Day == day));
            }

            installations = await monitored.Select(i => i.Id).ToListAsync(ct);
        }

        var succeeded = 0;
        var skipped = 0;
        var failed = 0;
        foreach (var (installationId, index) in installations.Select((id, index) => (id, index)))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IMaintenanceRiskService>().AssessAsync(installationId, day, ct);
                succeeded++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (DomainException ex)
            {
                skipped++;
                logger.LogDebug("Skipping the fault risk of installation {InstallationId}: {Reason}", installationId, ex.Message);
            }
            catch (MlServiceException ex) when (ex.IsUnavailable)
            {
                failed += installations.Count - index;
                logger.LogError(ex, "The ML service is unavailable; the fault risk of {Remaining} installation(s) waits for the next run", installations.Count - index);
                break;
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogError(ex, "Evaluating the fault risk of installation {InstallationId} failed", installationId);
            }
        }

        var result = new MaintenanceRiskRunResult(day, installations.Count, succeeded, skipped, failed);
        if (result.Installations > 0)
        {
            logger.LogInformation(
                "Fault risk of {Day} finished: {Succeeded}/{Installations} installations, {Skipped} skipped, {Failed} failed",
                result.Day,
                result.Succeeded,
                result.Installations,
                result.Skipped,
                result.Failed);
        }

        return result;
    }
}

/// <summary>Looks every <see cref="MaintenanceOptions.CheckIntervalMinutes"/> for installations with the previous day not evaluated.</summary>
internal sealed class MaintenanceRiskBackgroundService(
    IMaintenanceRiskRun run,
    IOptions<MaintenanceOptions> options,
    IOptions<MlOptions> mlOptions,
    ILogger<MaintenanceRiskBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled || !mlOptions.Value.IsConfigured)
        {
            logger.LogInformation("The daily fault risk evaluation is off (Maintenance:Enabled or Ml:BaseUrl).");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(settings.CheckIntervalMinutes));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await run.RunAsync(onlyMissing: true, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The daily fault risk evaluation failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}

/// <summary>
/// One run for a cron Container Apps Job (ADR #277); evaluates all installations again. Ignores
/// <see cref="MaintenanceOptions.Enabled"/>, which only turns off the schedule inside the API.
/// </summary>
internal sealed class MaintenanceRiskJob(IMaintenanceRiskRun run, IOptions<MlOptions> mlOptions, ILogger<MaintenanceRiskJob> logger) : IJob
{
    public string Name => "maintenance-risk";

    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        if (!mlOptions.Value.IsConfigured)
        {
            logger.LogError("Ml:BaseUrl is not set, the fault risk cannot be evaluated");
            return false;
        }

        return (await run.RunAsync(onlyMissing: false, cancellationToken)).Failed == 0;
    }
}
