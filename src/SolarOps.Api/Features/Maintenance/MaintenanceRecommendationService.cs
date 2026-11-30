using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Features.Weather;
using SolarOps.Api.Infrastructure.CurrentUser;
using SolarOps.Api.Infrastructure.Errors;
using SolarOps.Api.Infrastructure.Persistence;
using SolarOps.Api.Infrastructure.Querying;

namespace SolarOps.Api.Features.Maintenance;

public interface IMaintenanceRecommendationService
{
    /// <summary>
    /// Creates or updates the proposed recommendation of the installation. Removes it when the risk is below the threshold or
    /// a person decided about the same cause a short time ago (#473). Only changes the shared <see cref="AppDbContext"/>; the caller saves it together with the assessment.
    /// </summary>
    /// <param name="assessment">New assessment; an older day than the latest one changes nothing.</param>
    /// <param name="dailyEnergyKwh">Mean expected energy per day.</param>
    /// <param name="ct">Cancellation.</param>
    Task ProposeAsync(MaintenanceRiskAssessment assessment, double dailyEnergyKwh, CancellationToken ct);

    Task<PagedResponse<MaintenanceRecommendationResponse>> ListAsync(PageQuery page, string? state, string? action, CancellationToken ct);

    Task<MaintenanceRecommendationResponse> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Accepts the version the user saw and creates its ticket, or supplements an open one, in one transaction.</summary>
    Task<MaintenanceRecommendationResponse> AcceptAsync(Guid id, DateTimeOffset seenUpdatedAt, CancellationToken ct);

    /// <summary>Rejects the version the user saw.</summary>
    Task<MaintenanceRecommendationResponse> RejectAsync(Guid id, DateTimeOffset seenUpdatedAt, string reason, CancellationToken ct);
}

/// <summary>
/// Recommendations of ADR #462: collects what the decision depends on (forecast rain, planned visits), stores its result and
/// lets a person accept or reject it (#473).
/// They contain costs of the company, so only the back office reads them and no customer scope is needed.
/// </summary>
internal sealed class MaintenanceRecommendationService(
    AppDbContext db,
    IAnomalyTicketService tickets,
    ICurrentUser currentUser,
    TimeProvider timeProvider,
    IOptions<PrescriptionOptions> options) : IMaintenanceRecommendationService
{
    /// <summary>The stored forecast covers 48 hours (#104).</summary>
    private const int RainForecastHours = 48;

    private const string ChangedMessage = "The recommendation has changed meanwhile. Reload it and decide again.";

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
        var (_, visitsUntil) = DailyFeatureBuilder.DayBounds(
            today.AddDays(settings.Actions[MaintenanceAction.PreventiveInspection].DueDays), MaintenanceRiskService.Zone);
        var visit = await PlannedVisitAsync(installationId, now, visitsUntil, ct);
        var input = new PrescriptionInput(
            assessment.Risk,
            assessment.RiskThreshold,
            assessment.LikelyCause,
            assessment.Probabilities,
            dailyEnergyKwh,
            await IsRainExpectedAsync(installationId, now, settings.RainForecastMm, ct),
            visit is null ? null : DailyFeatureBuilder.LocalDay(visit.Start, MaintenanceRiskService.Zone),
            today);
        var result = PrescriptionRules.Decide(input, settings);
        if (result is not null && await IsPausedAsync(installationId, input.LikelyCause!.Value, today, settings.DecisionPauseDays, ct))
        {
            result = null;
        }

        var proposed = await db.Set<MaintenanceRecommendation>()
            .FirstOrDefaultAsync(r => r.InstallationId == installationId && r.State == RecommendationState.Proposed, ct);
        if (result is null)
        {
            // Nobody has decided about it and its reason is gone or paused; the assessments keep the history of the risk.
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

    public async Task<MaintenanceRecommendationResponse> AcceptAsync(Guid id, DateTimeOffset seenUpdatedAt, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var recommendation = await LoadForDecisionAsync(id, ct);
        recommendation.EnsureCanBeAccepted();
        EnsureSeen(recommendation, seenUpdatedAt);

        var installationName = await db.Set<Installation>()
            .Where(i => i.Id == recommendation.InstallationId)
            .Select(i => i.Name)
            .SingleAsync(ct);
        var ticket = await tickets.OpenOrSupplementAsync(
            new AnomalyTicketRequest(
                recommendation.InstallationId,
                PrescriptionText.TicketTitle(installationName),
                PrescriptionText.TicketDescription(recommendation),
                recommendation.Priority,
                ServiceTicketOrigin.Manual,
                userId,
                recommendation.Rationale,
                await InspectionTicketAsync(recommendation, ct)),
            ct);
        recommendation.Accept(ticket.TicketId, userId, timeProvider.GetUtcNow());
        await SaveDecisionAsync(ct);
        return await GetAsync(id, ct);
    }

    public async Task<MaintenanceRecommendationResponse> RejectAsync(
        Guid id, DateTimeOffset seenUpdatedAt, string reason, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var recommendation = await LoadForDecisionAsync(id, ct);
        recommendation.Reject(reason, userId, timeProvider.GetUtcNow());
        EnsureSeen(recommendation, seenUpdatedAt);
        await SaveDecisionAsync(ct);
        return await GetAsync(id, ct);
    }

    private async Task<MaintenanceRecommendation> LoadForDecisionAsync(Guid id, CancellationToken ct) =>
        await db.Set<MaintenanceRecommendation>().FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new NotFoundException("Maintenance recommendation", id);

    /// <summary>
    /// The daily evaluation may have replaced a cheap check with an expensive action since the page was loaded. The row
    /// version only protects one request, so the user also says which version the decision is about.
    /// </summary>
    private static void EnsureSeen(MaintenanceRecommendation recommendation, DateTimeOffset seenUpdatedAt)
    {
        if (recommendation.UpdatedAt != seenUpdatedAt)
        {
            throw new DomainException(ChangedMessage);
        }
    }

    /// <summary>
    /// The ticket of the visit during which the inspection should be done, so its technician sees it. 409 when the visit
    /// is no longer planned on that day; the next evaluation decides again. Null for other actions.
    /// </summary>
    private async Task<Guid?> InspectionTicketAsync(MaintenanceRecommendation recommendation, CancellationToken ct)
    {
        if (recommendation.Action != MaintenanceAction.PreventiveInspection)
        {
            return null;
        }

        var (from, to) = DailyFeatureBuilder.DayBounds(recommendation.DueOn, MaintenanceRiskService.Zone);
        var visit = await PlannedVisitAsync(recommendation.InstallationId, from, to, ct)
            ?? throw new DomainException("The visit for the inspection is no longer planned on that day. Wait for the next evaluation.");
        return visit.TicketId;
    }

    private async Task SaveDecisionAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new DomainException(ChangedMessage);
        }
    }

    /// <summary>True when a person decided about the same cause less than <paramref name="pauseDays"/> local days ago.</summary>
    private Task<bool> IsPausedAsync(Guid installationId, FaultCause cause, DateOnly today, int pauseDays, CancellationToken ct)
    {
        var (since, _) = DailyFeatureBuilder.DayBounds(today.AddDays(1 - pauseDays), MaintenanceRiskService.Zone);
        return db.Set<MaintenanceRecommendation>().AnyAsync(
            r => r.InstallationId == installationId
                && r.State != RecommendationState.Proposed
                && r.LikelyCause == cause
                && r.DecidedAt >= since,
            ct);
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

    /// <summary>The nearest planned visit of the installation that starts in <c>[from, to)</c>.</summary>
    private Task<PlannedVisit?> PlannedVisitAsync(Guid installationId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        db.Set<ServiceVisit>()
            .AsNoTracking()
            .Where(v => v.State == ServiceVisitState.Planned && v.PlannedStart >= from && v.PlannedStart < to)
            .Where(v => db.Set<ServiceTicket>().Any(t => t.Id == v.ServiceTicketId && t.InstallationId == installationId))
            .OrderBy(v => v.PlannedStart)
            .ThenBy(v => v.Id)
            .Select(v => new PlannedVisit(v.PlannedStart, v.ServiceTicketId))
            .FirstOrDefaultAsync(ct);

    private sealed record PlannedVisit(DateTimeOffset Start, Guid TicketId);

    private sealed class RecommendationRow
    {
        public required MaintenanceRecommendation Recommendation { get; init; }

        public required string InstallationName { get; init; }
    }
}
