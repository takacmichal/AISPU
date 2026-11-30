using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SolarOps.Api.Features.Customers;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.MlIntegration;
using SolarOps.Api.Features.Production;
using SolarOps.Api.Infrastructure.Errors;
using SolarOps.Api.Infrastructure.Persistence;
using SolarOps.Api.Infrastructure.Querying;

namespace SolarOps.Api.Features.Maintenance;

public interface IMaintenanceRiskService
{
    /// <summary>
    /// Evaluates one local day and stores the result with the recommendation (#472); a repeated call updates them. Throws a
    /// <see cref="DomainException"/> when the day cannot be evaluated (too little data, open underproduction alarm).
    /// </summary>
    Task AssessAsync(Guid installationId, DateOnly day, CancellationToken ct);

    /// <summary>The latest assessment of every visible installation.</summary>
    Task<PagedResponse<MaintenanceRiskResponse>> ListLatestAsync(PageQuery page, string? cause, CancellationToken ct);

    /// <summary>One assessment; 404 for a missing one or one of another customer.</summary>
    Task<MaintenanceRiskResponse> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Assessments of a visible installation; 404 for a missing or foreign one.</summary>
    Task<MaintenanceRiskHistoryResponse> GetHistoryAsync(Guid installationId, int days, CancellationToken ct);
}

/// <summary>
/// Fault risk of the installations (#471). The features come from the stored predictions (expected power and weather) and
/// the telemetry; the ML service evaluates them. Reading never calls the service.
/// </summary>
internal sealed class MaintenanceRiskService(
    AppDbContext db,
    IMlServiceClient ml,
    PlantParametersLoader plants,
    IProductionService production,
    IMaintenanceRecommendationService recommendations,
    ICustomerScope customerScope,
    TimeProvider timeProvider) : IMaintenanceRiskService
{
    /// <summary>An hour with fewer of its 12 five-minute samples counts as missing, as in the training data (ADR #183).</summary>
    private const int MinSamplesPerHour = 9;

    /// <summary>Attempts to store a day when people decide about its recommendation at the same time.</summary>
    private const int MaxStoreAttempts = 3;

    private static readonly Dictionary<string, Expression<Func<RiskRow, object>>> SortMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["risk"] = x => x.Assessment.Risk,
        ["day"] = x => x.Assessment.Day,
        ["installationName"] = x => x.InstallationName,
        ["likelyCause"] = x => x.Assessment.LikelyCause!,
    };

    /// <summary>Calendar of the evaluated days, the same as of the daily production.</summary>
    public static TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById(ProductionQuery.DefaultTimeZone);

    public async Task AssessAsync(Guid installationId, DateOnly day, CancellationToken ct)
    {
        var (dayStart, dayEnd) = DailyFeatureBuilder.DayBounds(day, Zone);
        var plant = await plants.LoadAsync(installationId, ct);
        await EnsureNoAlarmAsync(installationId, dayStart, dayEnd, ct);

        var installation = await db.Set<Installation>()
            .AsNoTracking()
            .Where(i => i.Id == installationId)
            .Select(i => new { i.CommissionedOn, i.CreatedAt })
            .SingleAsync(ct);
        var hours = await LoadHoursAsync(installationId, day, dayEnd, ct);
        var features = DailyFeatureBuilder.Build(
            day,
            hours,
            await LoadRainAsync(installationId, day, dayEnd, ct),
            plant.RatedPowerW,
            installation.CommissionedOn?.Year ?? installation.CreatedAt.Year,
            Zone);

        var evaluation = RiskEvaluation.From(await ml.AssessRiskAsync(new MlRiskRequest(installationId, day, features), ct));
        await StoreAsync(installationId, day, evaluation, MeanDailyEnergyKwh(hours, day), ct);
    }

    public async Task<PagedResponse<MaintenanceRiskResponse>> ListLatestAsync(PageQuery page, string? cause, CancellationToken ct)
    {
        var causeFilter = EnumFilter.Parse<FaultCause>(cause, "cause");
        var all = db.Set<MaintenanceRiskAssessment>().AsNoTracking();
        var latest = all.Where(a => !all.Any(later => later.InstallationId == a.InstallationId && later.Day > a.Day));
        if (causeFilter is { } wanted)
        {
            latest = latest.Where(a => a.LikelyCause == wanted);
        }

        var rows = Rows(latest, await VisibleInstallationsAsync(ct));
        if (page.SearchTerm is { } term)
        {
            var pattern = SqlLike.Contains(term);
            rows = rows.Where(x => EF.Functions.ILike(x.InstallationName, pattern, SqlLike.EscapeCharacter));
        }

        var result = await rows
            .ApplySort(page, SortMap, x => x.Assessment.Id, "risk", defaultDescending: true)
            .ToPagedAsync(page, ct);
        return result.Map(x => MaintenanceRiskResponse.From(x.Assessment, x.InstallationName));
    }

    public async Task<MaintenanceRiskResponse> GetAsync(Guid id, CancellationToken ct)
    {
        var assessment = db.Set<MaintenanceRiskAssessment>().AsNoTracking().Where(a => a.Id == id);
        var row = await Rows(assessment, await VisibleInstallationsAsync(ct)).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Maintenance risk assessment", id);
        return MaintenanceRiskResponse.From(row.Assessment, row.InstallationName);
    }

    public async Task<MaintenanceRiskHistoryResponse> GetHistoryAsync(Guid installationId, int days, CancellationToken ct)
    {
        var visible = (await VisibleInstallationsAsync(ct)).Where(i => i.Id == installationId);
        if (!await visible.AnyAsync(ct))
        {
            throw new NotFoundException("Installation", installationId);
        }

        var from = DailyFeatureBuilder.LocalDay(timeProvider.GetUtcNow(), Zone).AddDays(-days);
        var assessments = db.Set<MaintenanceRiskAssessment>()
            .AsNoTracking()
            .Where(a => a.InstallationId == installationId && a.Day >= from);
        var rows = await Rows(assessments, visible).OrderBy(x => x.Assessment.Day).ToListAsync(ct);
        return new MaintenanceRiskHistoryResponse(
            installationId,
            rows.Select(x => MaintenanceRiskResponse.From(x.Assessment, x.InstallationName)).ToList());
    }

    private static IQueryable<RiskRow> Rows(IQueryable<MaintenanceRiskAssessment> assessments, IQueryable<Installation> installations) =>
        assessments.Join(
            installations,
            a => a.InstallationId,
            i => i.Id,
            (a, i) => new RiskRow { Assessment = a, InstallationName = i.Name });

    private async Task<IQueryable<Installation>> VisibleInstallationsAsync(CancellationToken ct)
    {
        var scope = await customerScope.GetAsync(ct);
        var installations = db.Set<Installation>().AsNoTracking();
        if (!scope.IsRestricted)
        {
            return installations;
        }

        var own = scope.OwnCustomerId;
        return installations.Where(i => i.CustomerId == own);
    }

    /// <summary>
    /// Days with an underproduction alarm are not in the training data: the alarm and its ticket already handle them
    /// (ADR #461). Alarm times label an hour by its end, so the hour itself starts one hour earlier.
    /// </summary>
    private async Task EnsureNoAlarmAsync(Guid installationId, DateTimeOffset dayStart, DateTimeOffset dayEnd, CancellationToken ct)
    {
        var firstLabel = dayStart.AddHours(1);
        var lastLabel = dayEnd;
        var hasAlarm = await db.Set<UnderproductionAlarm>().AnyAsync(
            a => a.InstallationId == installationId
                && a.Start <= lastLabel
                && (a.Ongoing || (a.End ?? a.LastUnderproductionAt) >= firstLabel),
            ct);
        if (hasAlarm)
        {
            throw new DomainException("The day has an underproduction alarm, which is handled by its ticket.");
        }
    }

    private async Task<List<FeatureHour>> LoadHoursAsync(Guid installationId, DateOnly day, DateTimeOffset dayEnd, CancellationToken ct)
    {
        var (from, _) = DailyFeatureBuilder.DayBounds(day.AddDays(1 - DailyFeatureBuilder.HistoryDays), Zone);
        var expected = await db.Set<StoredPrediction>()
            .AsNoTracking()
            .Where(p => p.InstallationId == installationId && p.HourStart >= from && p.HourStart < dayEnd)
            .Select(p => new { p.HourStart, p.ExpectedPowerW, p.GhiWm2, p.TemperatureC })
            .ToListAsync(ct);
        var actual = await production.GetAsync(
            installationId, new ProductionPeriod(from, dayEnd, ProductionGranularity.Hour, ProductionQuery.DefaultTimeZone), ct);

        // The mean power of an hour in W equals its energy in Wh.
        var measured = actual.Points
            .Where(p => p.SampleCount >= MinSamplesPerHour)
            .ToDictionary(p => p.PeriodStart.ToUniversalTime(), p => p.EnergyKwh * 1000);
        return expected
            .Select(p => new FeatureHour(
                p.HourStart,
                measured.TryGetValue(p.HourStart.ToUniversalTime(), out var power) ? power : null,
                p.ExpectedPowerW,
                p.GhiWm2,
                p.TemperatureC))
            .ToList();
    }

    private async Task<Dictionary<DateOnly, double>> LoadRainAsync(
        Guid installationId, DateOnly day, DateTimeOffset dayEnd, CancellationToken ct)
    {
        var (from, _) = DailyFeatureBuilder.DayBounds(day.AddDays(1 - DailyFeatureBuilder.MaxDaysSinceRain), Zone);
        var hours = await db.Set<StoredPrediction>()
            .AsNoTracking()
            .Where(p => p.InstallationId == installationId && p.HourStart >= from && p.HourStart < dayEnd && p.PrecipitationMm > 0)
            .Select(p => new { p.HourStart, Millimetres = p.PrecipitationMm!.Value })
            .ToListAsync(ct);
        var zone = Zone;
        return hours
            .GroupBy(h => DailyFeatureBuilder.LocalDay(h.HourStart, zone))
            .ToDictionary(g => g.Key, g => g.Sum(h => h.Millimetres));
    }

    /// <summary>Mean expected energy of the days with predictions among the last 14 (ADR #462).</summary>
    private static double MeanDailyEnergyKwh(IEnumerable<FeatureHour> hours, DateOnly day)
    {
        var zone = Zone;
        var first = day.AddDays(1 - PrescriptionRules.HorizonDays);
        // The mean power of an hour in W equals its energy in Wh.
        return hours
            .GroupBy(h => DailyFeatureBuilder.LocalDay(h.HourStart, zone))
            .Where(g => g.Key >= first && g.Key <= day)
            .Select(g => g.Sum(h => h.ExpectedPowerW) / 1000)
            .DefaultIfEmpty(0)
            .Average();
    }

    private async Task StoreAsync(
        Guid installationId, DateOnly day, RiskEvaluation evaluation, double dailyEnergyKwh, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var now = timeProvider.GetUtcNow();
            var stored = await db.Set<MaintenanceRiskAssessment>()
                .FirstOrDefaultAsync(a => a.InstallationId == installationId && a.Day == day, ct);
            if (stored is null)
            {
                stored = MaintenanceRiskAssessment.Create(installationId, day, evaluation, now);
                db.Add(stored);
            }
            else
            {
                stored.Apply(evaluation, now);
            }

            await recommendations.ProposeAsync(stored, dailyEnergyKwh, ct);

            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxStoreAttempts)
            {
                // Somebody decided about the recommendation meanwhile. Nothing was saved: start again from the new state,
                // so the decision stays and the day does not lose its assessment. The model is not asked again.
                db.ChangeTracker.Clear();
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                throw new DomainException("Another run has just evaluated this day of the installation.");
            }
        }
    }

    private sealed class RiskRow
    {
        public required MaintenanceRiskAssessment Assessment { get; init; }

        public required string InstallationName { get; init; }
    }
}
