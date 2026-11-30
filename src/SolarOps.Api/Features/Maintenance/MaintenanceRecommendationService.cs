using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Features.Weather;
using SolarOps.Api.Infrastructure.Errors;
using SolarOps.Api.Infrastructure.Persistence;
using SolarOps.Api.Infrastructure.Querying;

namespace SolarOps.Api.Features.Maintenance;

public interface IMaintenanceRecommendationService
{
    /// <summary>
    /// Creates or updates the proposed recommendation of the installation, or removes it when the risk is below the
    /// threshold. Only changes the shared <see cref="AppDbContext"/>; the caller saves it together with the assessment.
    /// </summary>
    /// <param name="assessment">New assessment; an older day than the latest one changes nothing.</param>
    /// <param name="dailyEnergyKwh">Mean expected energy per day.</param>
    /// <param name="ct">Cancellation.</param>
    Task ProposeAsync(MaintenanceRiskAssessment assessment, double dailyEnergyKwh, CancellationToken ct);

    Task<PagedResponse<MaintenanceRecommendationResponse>> ListAsync(PageQuery page, string? state, string? action, CancellationToken ct);

    Task<MaintenanceRecommendationResponse> GetAsync(Guid id, CancellationToken ct);
}

/// <summary>
/// Recommendations of ADR #462: collects what the decision depends on (forecast rain, planned visits) and stores its result.
/// They contain costs of the company, so only the back office reads them and no customer scope is needed.
/// </summary>
internal sealed class MaintenanceRecommendationService(
    AppDbContext db,
    TimeProvider timeProvider,
    IOptions<PrescriptionOptions> options) : IMaintenanceRecommendationService
{
    /// <summary>The stored forecast covers 48 hours (#104).</summary>
    private const int RainForecastHours = 48;

    private static readonly Dictionary<string, Expression<Func<RecommendationRow, object>>> SortMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // The priority is derived from the expected loss and stored as text, so the loss also sorts by priority.
        ["expectedLossKwh"] = x => x.Recommendation.ExpectedLossKwh,
        ["netBenefitEur"] = x => x.Recommendation.NetBenefitEur,
        ["dueOn"] = x => x.Recommendation.DueOn,
        ["createdAt"] = x => x.Recommendation.CreatedAt,
        ["installationName"] = x => x.InstallationName,
    };

    public async Task ProposeAsync(MaintenanceRiskAssessment assessment, double dailyEnergyKwh, CancellationToken ct)
    {
        var installationId = assessment.InstallationId;
        if (await db.Set<MaintenanceRiskAssessment>().AnyAsync(a => a.InstallationId == installationId && a.Day > assessment.Day, ct))
        {
            return;
        }

        var settings = options.Value;
        var now = timeProvider.GetUtcNow();
        var today = DailyFeatureBuilder.LocalDay(now, MaintenanceRiskService.Zone);
        var input = new PrescriptionInput(
            assessment.Risk,
            assessment.RiskThreshold,
            assessment.LikelyCause,
            assessment.Probabilities,
            dailyEnergyKwh,
            await IsRainExpectedAsync(installationId, now, settings.RainForecastMm, ct),
            await PlannedVisitAsync(installationId, now, today, settings.Actions[MaintenanceAction.PreventiveInspection].DueDays, ct),
            today);
        var result = PrescriptionRules.Decide(input, settings);

        var proposed = await db.Set<MaintenanceRecommendation>()
            .FirstOrDefaultAsync(r => r.InstallationId == installationId && r.State == RecommendationState.Proposed, ct);
        if (result is null)
        {
            // Nobody has decided about it and its reason is gone; the assessments keep the history of the risk.
            if (proposed is not null)
            {
                db.Remove(proposed);
            }
        }
        else if (proposed is null)
        {
            db.Add(MaintenanceRecommendation.Create(assessment, input, result, settings, now));
        }
        else
        {
            proposed.Update(assessment, input, result, settings, now);
        }
    }

    public async Task<PagedResponse<MaintenanceRecommendationResponse>> ListAsync(
        PageQuery page, string? state, string? action, CancellationToken ct)
    {
        var stateFilter = EnumFilter.Parse<RecommendationState>(state, "state");
        var actionFilter = EnumFilter.Parse<MaintenanceAction>(action, "action");
        var recommendations = db.Set<MaintenanceRecommendation>().AsNoTracking();
        if (stateFilter is { } wantedState)
        {
            recommendations = recommendations.Where(r => r.State == wantedState);
        }

        if (actionFilter is { } wantedAction)
        {
            recommendations = recommendations.Where(r => r.Action == wantedAction);
        }

        var rows = Rows(recommendations);
        if (page.SearchTerm is { } term)
        {
            var pattern = SqlLike.Contains(term);
            rows = rows.Where(x => EF.Functions.ILike(x.InstallationName, pattern, SqlLike.EscapeCharacter));
        }

        var result = await rows
            .ApplySort(page, SortMap, x => x.Recommendation.Id, "expectedLossKwh", defaultDescending: true)
            .ToPagedAsync(page, ct);
        return result.Map(x => MaintenanceRecommendationResponse.From(x.Recommendation, x.InstallationName));
    }

    public async Task<MaintenanceRecommendationResponse> GetAsync(Guid id, CancellationToken ct)
    {
        var row = await Rows(db.Set<MaintenanceRecommendation>().AsNoTracking().Where(r => r.Id == id)).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Maintenance recommendation", id);
        return MaintenanceRecommendationResponse.From(row.Recommendation, row.InstallationName);
    }

    private IQueryable<RecommendationRow> Rows(IQueryable<MaintenanceRecommendation> recommendations) =>
        recommendations.Join(
            db.Set<Installation>().AsNoTracking(),
            r => r.InstallationId,
            i => i.Id,
            (r, i) => new RecommendationRow { Recommendation = r, InstallationName = i.Name });

    /// <summary>
    /// True when a local day gets enough rain within the forecast. Without a stored forecast or its precipitation it is false,
    /// so the rule about rain does not apply.
    /// </summary>
    private async Task<bool> IsRainExpectedAsync(Guid installationId, DateTimeOffset now, double limitMm, CancellationToken ct)
    {
        // Open-Meteo labels an hour by its end (ADR #189).
        var from = now.UtcDateTime;
        var to = from.AddHours(RainForecastHours);
        var hours = await db.Set<WeatherForecast>()
            .AsNoTracking()
            .Where(f => f.InstallationId == installationId && f.ForecastTime > from && f.ForecastTime <= to && f.PrecipitationMm > 0)
            .Select(f => new { f.ForecastTime, Millimetres = f.PrecipitationMm!.Value })
            .ToListAsync(ct);
        var zone = MaintenanceRiskService.Zone;
        return hours
            .GroupBy(h => DailyFeatureBuilder.LocalDay(
                new DateTimeOffset(DateTime.SpecifyKind(h.ForecastTime, DateTimeKind.Utc)).AddHours(-1), zone))
            .Any(day => Math.Round(day.Sum(h => h.Millimetres), 6) >= limitMm);
    }

    /// <summary>Local day of the nearest planned visit of the installation at most <paramref name="withinDays"/> days ahead.</summary>
    private async Task<DateOnly?> PlannedVisitAsync(
        Guid installationId, DateTimeOffset now, DateOnly today, int withinDays, CancellationToken ct)
    {
        var (_, end) = DailyFeatureBuilder.DayBounds(today.AddDays(withinDays), MaintenanceRiskService.Zone);
        var start = await db.Set<ServiceVisit>()
            .AsNoTracking()
            .Where(v => v.State == ServiceVisitState.Planned && v.PlannedStart >= now && v.PlannedStart < end)
            .Where(v => db.Set<ServiceTicket>().Any(t => t.Id == v.ServiceTicketId && t.InstallationId == installationId))
            .MinAsync(v => (DateTimeOffset?)v.PlannedStart, ct);
        return start is { } visit ? DailyFeatureBuilder.LocalDay(visit, MaintenanceRiskService.Zone) : null;
    }

    private sealed class RecommendationRow
    {
        public required MaintenanceRecommendation Recommendation { get; init; }

        public required string InstallationName { get; init; }
    }
}
