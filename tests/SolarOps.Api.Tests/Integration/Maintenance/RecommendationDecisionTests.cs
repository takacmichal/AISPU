using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.MlIntegration;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Infrastructure.CurrentUser;
using SolarOps.Api.Infrastructure.Errors;
using SolarOps.Api.Infrastructure.Identity;
using SolarOps.Api.Infrastructure.Persistence;
using SolarOps.Api.Tests.Infrastructure;
using SolarOps.Api.Tests.Integration.Customers;

namespace SolarOps.Api.Tests.Integration.Maintenance;

/// <summary>
/// Accepting and rejecting recommendations (#473). The seeded plant gets RemoteDiagnostics for a string outage unless a test
/// changes the answer of the fake ML server; today is June 21 in Bratislava.
/// </summary>
public sealed class RecommendationDecisionTests(PostgresFixture postgres) : MaintenanceTestBase(postgres)
{
    private static readonly DateOnly Today = Day.AddDays(1);

    /// <summary>The local midnight at the start of <see cref="Today"/>.</summary>
    private static readonly DateTimeOffset Midnight = DayStart.AddDays(1);

    private static string AcceptUrl(Guid id) => $"/api/maintenance/recommendations/{id}/accept";

    private static string RejectUrl(Guid id) => $"/api/maintenance/recommendations/{id}/reject";

    // ---------------------------------------------------------------- accept

    [Theory]
    [InlineData(Roles.Admin)]
    [InlineData(Roles.Operator)]
    public async Task Accept_CreatesATicketFromTheRecommendation(string role)
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        var user = Guid.CreateVersion7();
        using var client = Factory.CreateApiClient(user, role);

        var accepted = await AcceptAsync(client, recommendation);

        var ticket = await Factory.ExecuteDbAsync(db =>
            db.Set<ServiceTicket>().AsNoTracking().SingleAsync(t => t.InstallationId == installationId));
        Assert.Equal((RecommendationState.Accepted, (Guid?)ticket.Id), (accepted.State, accepted.TicketId));
        Assert.Equal(((Guid?)user, (DateTimeOffset?)Now), (accepted.DecidedBy, accepted.DecidedAt));
        Assert.Equal((recommendation.Priority, ServiceTicketState.New), (ticket.Priority, ticket.State));
        Assert.Equal((ServiceTicketOrigin.Manual, user), (ticket.Origin, ticket.CreatedBy));
        Assert.StartsWith("Údržba: ", ticket.Title, StringComparison.Ordinal);
        Assert.Equal(PrescriptionText.TicketDescription(recommendation), ticket.Description);

        var comment = Assert.Single(await CommentsAsync(ticket.Id));
        Assert.Equal((false, user), (comment.IsPublic, comment.AuthorId));
        Assert.Contains(recommendation.Rationale, comment.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Accept_TheCustomerSeesTheTicket_ButNotTheCosts()
    {
        var user = await NewUserAsync();
        using var sales = Factory.CreateApiClient(Guid.CreateVersion7(), Roles.Sales);
        var owner = await CustomerTestData.CreateAsync(sales, CustomerTestData.Person("decision@example.sk") with { UserId = user });
        var installationId = await SeedPlantAsync(customerId: owner.Id);
        using var op = Operator();
        var accepted = await AcceptAsync(op, await ProposeAsync(installationId));
        using var customer = Factory.CreateApiClient(user, Roles.Customer);

        foreach (var url in new[] { "", "/comments", "/history" }.Select(path => $"/api/tickets/{accepted.TicketId}{path}"))
        {
            using var response = await customer.GetAsync(url);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain("€", body, StringComparison.Ordinal);
            Assert.DoesNotContain("12,50", body, StringComparison.Ordinal);
        }

        using var recommendation = await customer.GetAsync($"/api/maintenance/recommendations/{accepted.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, recommendation.StatusCode);
    }

    [Fact]
    public async Task Accept_SupplementsTheTicketOfAnAlarm_InsteadOfADuplicate()
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        var alarmTicket = await OpenAlarmTicketAsync(installationId);
        await SeedTicketAsync(installationId); // newer, but the ticket of the detection is preferred
        using var client = Operator();

        var accepted = await AcceptAsync(client, recommendation);

        Assert.Equal(alarmTicket, accepted.TicketId);
        Assert.Equal(2, await TicketCountAsync(installationId));
        var comment = Assert.Single(await CommentsAsync(alarmTicket));
        Assert.False(comment.IsPublic);
        Assert.Contains("vzdialená diagnostika", comment.Body, StringComparison.Ordinal);
        Assert.Contains(recommendation.Rationale, comment.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AlarmAfterAccepting_SupplementsTheTicketOfTheRecommendation()
    {
        var installationId = await SeedPlantAsync();
        using var client = Operator();
        var accepted = await AcceptAsync(client, await ProposeAsync(installationId));

        Assert.Equal(accepted.TicketId, await OpenAlarmTicketAsync(installationId));

        Assert.Equal(1, await TicketCountAsync(installationId));
    }

    [Theory]
    [InlineData(ServiceTicketState.Resolved)]
    [InlineData(ServiceTicketState.Closed)]
    public async Task Accept_IgnoresFinishedTickets(ServiceTicketState finished)
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        var old = await SeedTicketAsync(installationId);
        await Factory.ExecuteDbAsync(db =>
            db.Database.ExecuteSqlAsync($"UPDATE service_tickets SET state = {finished.ToString()} WHERE id = {old}"));
        using var client = Operator();

        Assert.NotEqual(old, (await AcceptAsync(client, recommendation)).TicketId);
    }

    [Fact]
    public async Task AcceptInspection_WritesToTheTicketOfTheVisit_EvenWhenAnotherOneIsPreferred()
    {
        var installationId = await SeedPlantAsync();
        var visitTicket = await SeedTicketAsync(installationId);
        await SeedVisitAsync(visitTicket, daysAhead: 3);
        var recommendation = await ProposeAsync(installationId);
        Assert.Equal(MaintenanceAction.PreventiveInspection, recommendation.Action);
        Clock.Advance(TimeSpan.FromMinutes(1));
        await OpenUnrelatedDetectionTicketAsync(installationId);
        using var client = Operator();

        Assert.Equal(visitTicket, (await AcceptAsync(client, recommendation)).TicketId);
        Assert.Equal(2, await TicketCountAsync(installationId));
    }

    [Fact]
    public async Task AcceptInspection_WithoutItsVisit_Returns409()
    {
        var installationId = await SeedPlantAsync();
        var visit = await SeedVisitAsync(await SeedTicketAsync(installationId), daysAhead: 3);
        var recommendation = await ProposeAsync(installationId);
        await Factory.ExecuteDbAsync(db =>
            db.Database.ExecuteSqlAsync($"UPDATE service_visits SET planned_start = planned_start + INTERVAL '1 day' WHERE id = {visit}"));
        using var client = Operator();

        using var response = await client.PostJsonAsync(AcceptUrl(recommendation.Id), Accept(recommendation));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(RecommendationState.Proposed, (await LoadAsync(recommendation.Id)).State);
    }

    [Fact]
    public async Task AcceptMonitoring_Returns409_AndCreatesNoTicket()
    {
        var installationId = await SeedPlantAsync();
        await SeedRainAsync(installationId);
        Ml.Cause = "soiling";
        var recommendation = await ProposeAsync(installationId);
        Assert.Equal(MaintenanceAction.Monitor, recommendation.Action);
        using var client = Operator();

        using var response = await client.PostJsonAsync(AcceptUrl(recommendation.Id), Accept(recommendation));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, await TicketCountAsync(installationId));
    }

    // ---------------------------------------------------------------- reject and repeated decisions

    [Fact]
    public async Task Reject_StoresTheReason_AndCreatesNoTicket()
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        using var client = Operator();

        var rejected = await RejectAsync(client, recommendation, " Diagnostika prebehla včera. ");

        Assert.Equal((RecommendationState.Rejected, "Diagnostika prebehla včera."), (rejected.State, rejected.RejectionReason));
        Assert.Equal(((DateTimeOffset?)Now, (Guid?)null), (rejected.DecidedAt, rejected.TicketId));
        Assert.NotNull(rejected.DecidedBy);
        Assert.Equal(0, await TicketCountAsync(installationId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondDecision_Returns409_AndChangesNothing(bool acceptedFirst)
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        using var client = Operator();
        var first = acceptedFirst ? await AcceptAsync(client, recommendation) : await RejectAsync(client, recommendation, "Dôvod");

        using var accept = await client.PostJsonAsync(AcceptUrl(recommendation.Id), Accept(recommendation));
        using var reject = await client.PostJsonAsync(RejectUrl(recommendation.Id), Reject(recommendation, "Iný dôvod"));

        Assert.Equal((HttpStatusCode.Conflict, HttpStatusCode.Conflict), (accept.StatusCode, reject.StatusCode));
        var stored = await LoadAsync(recommendation.Id);
        Assert.Equal((first.State, first.TicketId, first.RejectionReason), (stored.State, stored.TicketId, stored.RejectionReason));
        Assert.Equal(acceptedFirst ? 1 : 0, await TicketCountAsync(installationId));
    }

    // ---------------------------------------------------------------- concurrency

    [Fact]
    public async Task Decision_AboutAVersionChangedByTheDailyRun_Returns409()
    {
        var installationId = await SeedPlantAsync();
        var seen = await ProposeAsync(installationId);
        Clock.Advance(TimeSpan.FromDays(1));
        Ml.Cause = "soiling";
        await RunAsync();
        using var client = Operator();

        using var accept = await client.PostJsonAsync(AcceptUrl(seen.Id), Accept(seen));
        using var reject = await client.PostJsonAsync(RejectUrl(seen.Id), Reject(seen, "Dôvod"));

        Assert.Equal((HttpStatusCode.Conflict, HttpStatusCode.Conflict), (accept.StatusCode, reject.StatusCode));
        var current = await LoadAsync(seen.Id);
        Assert.Equal((RecommendationState.Proposed, MaintenanceAction.CustomerCheck), (current.State, current.Action));
        Assert.Equal(RecommendationState.Accepted, (await AcceptAsync(client, current)).State);
    }

    [Fact]
    public async Task ParallelAccepts_CreateOneTicket()
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        using var client = Operator();

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 5).Select(_ => client.PostJsonAsync(AcceptUrl(recommendation.Id), Accept(recommendation))));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, await TicketCountAsync(installationId));
    }

    [Fact]
    public async Task Accept_WhenSomebodyDecidesBeforeItSaves_FailsWithoutATicket()
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        await using var scope = Factory.Services.CreateAsyncScope();
        var tickets = new InterruptedTickets(
            scope.ServiceProvider.GetRequiredService<IAnomalyTicketService>(),
            () => DecideDirectlyAsync(recommendation.Id, RecommendationState.Rejected));
        var service = ActivatorUtilities.CreateInstance<MaintenanceRecommendationService>(
            scope.ServiceProvider, tickets, new FixedUser(Guid.CreateVersion7()));

        await Assert.ThrowsAsync<DomainException>(() =>
            service.AcceptAsync(recommendation.Id, recommendation.UpdatedAt, CancellationToken.None));

        Assert.Equal(RecommendationState.Rejected, (await LoadAsync(recommendation.Id)).State);
        Assert.Equal(0, await TicketCountAsync(installationId));
    }

    [Theory]
    [InlineData(0.8, "string_outage")] // the run would update the recommendation
    [InlineData(0.2, null)] // the run would delete it
    public async Task DailyRun_WhenSomebodyDecidesBeforeItSaves_KeepsTheDecisionAndStoresTheAssessment(double risk, string? cause)
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        Clock.Advance(TimeSpan.FromDays(1));
        (Ml.Risk, Ml.Cause) = (risk, cause);
        Ml.Requests.Clear();
        await using var scope = Factory.Services.CreateAsyncScope();
        var recommendations = new InterruptedRecommendations(
            scope.ServiceProvider.GetRequiredService<IMaintenanceRecommendationService>(),
            () => DecideDirectlyAsync(recommendation.Id, RecommendationState.Accepted));
        var service = ActivatorUtilities.CreateInstance<MaintenanceRiskService>(scope.ServiceProvider, recommendations);

        await service.AssessAsync(installationId, Day.AddDays(1), CancellationToken.None);

        var all = await Factory.ExecuteDbAsync(db => db.Set<MaintenanceRecommendation>().AsNoTracking().ToListAsync());
        var kept = Assert.Single(all);
        Assert.Equal((recommendation.Id, RecommendationState.Accepted, 0.7), (kept.Id, kept.State, kept.Risk));
        var assessment = await Factory.ExecuteDbAsync(db =>
            db.Set<MaintenanceRiskAssessment>().AsNoTracking().SingleAsync(a => a.Day == Day.AddDays(1)));
        Assert.Equal(risk, assessment.Risk);
        Assert.Single(Ml.Requests); // the model is not asked again
    }

    // ---------------------------------------------------------------- pause after a decision

    [Theory]
    [InlineData(true, 13, false)]
    [InlineData(true, 14, true)]
    [InlineData(false, 13, false)]
    [InlineData(false, 14, true)]
    public async Task SameCause_IsProposedAgainAfterFourteenDays(bool accepted, int daysLater, bool proposed)
    {
        var installationId = await SeedPlantAsync();
        var recommendation = await ProposeAsync(installationId);
        using var client = Operator();
        _ = accepted ? await AcceptAsync(client, recommendation) : await RejectAsync(client, recommendation, "Dôvod");

        // Only the decision is moved, the plant has data for two days.
        var decidedAt = Midnight.AddDays(-daysLater).AddHours(12);
        await Factory.ExecuteDbAsync(db =>
            db.Database.ExecuteSqlAsync($"UPDATE maintenance_recommendations SET decided_at = {decidedAt} WHERE id = {recommendation.Id}"));
        await RunAsync();

        Assert.Equal(proposed ? 1 : 0, await ProposedCountAsync(installationId));
    }

    [Fact]
    public async Task AnotherCause_IsProposedDuringThePause_AndGoesAwayWhenThePausedOneReturns()
    {
        var installationId = await SeedPlantAsync();
        using var client = Operator();
        await RejectAsync(client, await ProposeAsync(installationId), "Dôvod");

        Ml.Cause = "soiling";
        await RunAsync();
        Assert.Equal(1, await ProposedCountAsync(installationId));

        Ml.Cause = "string_outage";
        await RunAsync();
        Assert.Equal(0, await ProposedCountAsync(installationId));
    }

    [Fact]
    public async Task Pause_AppliesOnlyToItsInstallation()
    {
        using var client = Operator();
        await RejectAsync(client, await ProposeAsync(await SeedPlantAsync()), "Dôvod");
        var other = await SeedPlantAsync();

        await RunAsync();

        Assert.Equal(1, await ProposedCountAsync(other));
    }

    // ---------------------------------------------------------------- authorization and validation

    [Fact]
    public async Task Decisions_Anonymous_Return401()
    {
        using var client = Factory.CreateApiClient();

        foreach (var url in new[] { AcceptUrl(Guid.CreateVersion7()), RejectUrl(Guid.CreateVersion7()) })
        {
            using var response = await client.PostJsonAsync(url, new { });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Designer)]
    [InlineData(Roles.Technician)]
    [InlineData(Roles.Customer)]
    public async Task Decisions_OtherRoles_Return403_AndChangeNothing(string role)
    {
        var recommendation = await ProposeAsync(await SeedPlantAsync());
        using var client = Factory.CreateApiClient(Guid.CreateVersion7(), role);

        using var accept = await client.PostJsonAsync(AcceptUrl(recommendation.Id), Accept(recommendation));
        using var reject = await client.PostJsonAsync(RejectUrl(recommendation.Id), Reject(recommendation, "Dôvod"));

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (accept.StatusCode, reject.StatusCode));
        Assert.Equal(RecommendationState.Proposed, (await LoadAsync(recommendation.Id)).State);
    }

    [Fact]
    public async Task Decisions_UnknownRecommendation_Return404()
    {
        using var client = Operator();

        using var accept = await client.PostJsonAsync(AcceptUrl(Guid.CreateVersion7()), new { updatedAt = Now });
        using var reject = await client.PostJsonAsync(RejectUrl(Guid.CreateVersion7()), new { updatedAt = Now, reason = "Dôvod" });

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (accept.StatusCode, reject.StatusCode));
    }

    [Fact]
    public async Task Decisions_InvalidBody_Return400()
    {
        var recommendation = await ProposeAsync(await SeedPlantAsync());
        using var client = Operator();

        async Task<HttpStatusCode> PostAsync(string url, object body)
        {
            using var response = await client.PostJsonAsync(url, body);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(AcceptUrl(recommendation.Id), new { }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(RejectUrl(recommendation.Id), new { reason = "Dôvod" }));
        foreach (var reason in new[] { null, "", "   ", new string('x', MaintenanceRecommendation.ReasonMaxLength + 1) })
        {
            Assert.Equal(
                HttpStatusCode.BadRequest,
                await PostAsync(RejectUrl(recommendation.Id), new { updatedAt = recommendation.UpdatedAt, reason }));
        }

        Assert.Equal(RecommendationState.Proposed, (await LoadAsync(recommendation.Id)).State);
    }

    // ---------------------------------------------------------------- helpers

    private static object Accept(MaintenanceRecommendation seen) => new { updatedAt = seen.UpdatedAt };

    private static object Reject(MaintenanceRecommendation seen, string reason) => new { updatedAt = seen.UpdatedAt, reason };

    private static async Task<MaintenanceRecommendationResponse> AcceptAsync(HttpClient client, MaintenanceRecommendation seen)
    {
        using var response = await client.PostJsonAsync(AcceptUrl(seen.Id), Accept(seen));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.ReadJsonAsync<MaintenanceRecommendationResponse>();
    }

    private static async Task<MaintenanceRecommendationResponse> RejectAsync(
        HttpClient client, MaintenanceRecommendation seen, string reason)
    {
        using var response = await client.PostJsonAsync(RejectUrl(seen.Id), Reject(seen, reason));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.ReadJsonAsync<MaintenanceRecommendationResponse>();
    }

    private async Task<MaintenanceRecommendation> ProposeAsync(Guid installationId)
    {
        await RunAsync();
        return await Factory.ExecuteDbAsync(db => db.Set<MaintenanceRecommendation>().AsNoTracking()
            .SingleAsync(r => r.InstallationId == installationId && r.State == RecommendationState.Proposed));
    }

    private Task<MaintenanceRecommendation> LoadAsync(Guid id) =>
        Factory.ExecuteDbAsync(db => db.Set<MaintenanceRecommendation>().AsNoTracking().SingleAsync(r => r.Id == id));

    private Task<int> ProposedCountAsync(Guid installationId) =>
        Factory.ExecuteDbAsync(db => db.Set<MaintenanceRecommendation>()
            .CountAsync(r => r.InstallationId == installationId && r.State == RecommendationState.Proposed));

    private Task<int> TicketCountAsync(Guid installationId) =>
        Factory.ExecuteDbAsync(db => db.Set<ServiceTicket>().CountAsync(t => t.InstallationId == installationId));

    private Task<List<ServiceTicketComment>> CommentsAsync(Guid ticketId) =>
        Factory.ExecuteDbAsync(db => db.Set<ServiceTicketComment>().AsNoTracking().Where(c => c.ServiceTicketId == ticketId).ToListAsync());

    /// <summary>A decision of somebody else in another connection, as a concurrent request would make it.</summary>
    private Task DecideDirectlyAsync(Guid id, RecommendationState state) =>
        Factory.ExecuteDbAsync(db => db.Database.ExecuteSqlAsync(
            $"UPDATE maintenance_recommendations SET state = {state.ToString()}, decided_at = {Clock.GetUtcNow()} WHERE id = {id}"));

    /// <summary>What the hourly analysis does with an ongoing alarm.</summary>
    private async Task<Guid> OpenAlarmTicketAsync(Guid installationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IAnomalyTicketService>().OpenOrSupplementAsync(
            new AnomalyTicketRequest(installationId, "Podvýroba", "Alarm podvýroby", ServiceTicketPriority.High), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().SaveChangesAsync();
        return result.TicketId;
    }

    private Task OpenUnrelatedDetectionTicketAsync(Guid installationId) =>
        SeedTicketAsync(installationId, ServiceTicketOrigin.AnomalyDetected);

    private Task<Guid> SeedTicketAsync(Guid installationId, ServiceTicketOrigin origin = ServiceTicketOrigin.Manual) =>
        Factory.ExecuteDbAsync(async db =>
        {
            var customerId = await db.Set<Installation>().Where(i => i.Id == installationId).Select(i => i.CustomerId).SingleAsync();
            var ticket = ServiceTicket.Create(
                installationId, customerId, "Servis", "Plánovaný servis", ServiceTicketPriority.Low, origin, [], Guid.CreateVersion7(),
                Clock.GetUtcNow().AddMinutes(1));
            db.Add(ticket);
            await db.SaveChangesAsync();
            return ticket.Id;
        });

    private Task<Guid> SeedVisitAsync(Guid ticketId, int daysAhead) =>
        Factory.ExecuteDbAsync(async db =>
        {
            var user = Guid.CreateVersion7();
            var visit = ServiceVisit.Plan(ticketId, user, Midnight.AddDays(daysAhead).AddHours(9), 60, user, Now);
            db.Add(visit);
            await db.SaveChangesAsync();
            return visit.Id;
        });

    private Task SeedRainAsync(Guid installationId) =>
        Factory.ExecuteDbAsync(async db =>
        {
            db.Add(SolarOps.Api.Features.Weather.WeatherForecast.Create(
                installationId,
                new SolarOps.Api.Features.Weather.WeatherForecastPoint(Midnight.AddHours(10).UtcDateTime, 0, 0, 0, 90, 15, 2, 8),
                48.15,
                17.11,
                Now.UtcDateTime));
            await db.SaveChangesAsync();
        });

    private sealed class FixedUser(Guid id) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public Guid? UserId => id;

        public IReadOnlyCollection<string> Roles => [];

        public bool IsInRole(string role) => false;

        public Guid RequireUserId() => id;
    }

    /// <summary>Runs <paramref name="interrupt"/> after the ticket is prepared and before anything is saved.</summary>
    private sealed class InterruptedTickets(IAnomalyTicketService inner, Func<Task> interrupt) : IAnomalyTicketService
    {
        public async Task<AnomalyTicketResult> OpenOrSupplementAsync(AnomalyTicketRequest request, CancellationToken ct)
        {
            var result = await inner.OpenOrSupplementAsync(request, ct);
            await interrupt();
            return result;
        }

        public Task EscalateAsync(Guid ticketId, ServiceTicketPriority priority, string reason, CancellationToken ct) =>
            inner.EscalateAsync(ticketId, priority, reason, ct);
    }

    /// <summary>Runs <paramref name="interrupt"/> once, after the first proposal is prepared and before it is saved.</summary>
    private sealed class InterruptedRecommendations(IMaintenanceRecommendationService inner, Func<Task> interrupt)
        : IMaintenanceRecommendationService
    {
        private bool _interrupted;

        public async Task ProposeAsync(MaintenanceRiskAssessment assessment, double dailyEnergyKwh, CancellationToken ct)
        {
            await inner.ProposeAsync(assessment, dailyEnergyKwh, ct);
            if (!_interrupted)
            {
                _interrupted = true;
                await interrupt();
            }
        }

        public Task<SolarOps.Api.Infrastructure.Querying.PagedResponse<MaintenanceRecommendationResponse>> ListAsync(
            SolarOps.Api.Infrastructure.Querying.PageQuery page, string? state, string? action, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<MaintenanceRecommendationResponse> GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<MaintenanceRecommendationResponse> AcceptAsync(Guid id, DateTimeOffset seenUpdatedAt, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<MaintenanceRecommendationResponse> RejectAsync(
            Guid id, DateTimeOffset seenUpdatedAt, string reason, CancellationToken ct) => throw new NotSupportedException();
    }
}
