using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Features.Weather;
using SolarOps.Api.Infrastructure.Identity;
using SolarOps.Api.Infrastructure.Persistence;
using SolarOps.Api.Infrastructure.Querying;
using SolarOps.Api.Tests.Infrastructure;

namespace SolarOps.Api.Tests.Integration.Maintenance;

/// <summary>
/// Recommendations of the daily evaluation (#472). Today is June 21 in Bratislava; the seeded plant expects 16 kWh per day
/// and the fake ML server reports a string outage unless a test changes it.
/// </summary>
public sealed class MaintenanceRecommendationTests(PostgresFixture postgres) : MaintenanceTestBase(postgres)
{
    private const string Url = "/api/maintenance/recommendations";

    private static readonly DateOnly Today = Day.AddDays(1);

    /// <summary>22:00 UTC, the local midnight at the start of <see cref="Today"/>.</summary>
    private static readonly DateTimeOffset Midnight = DayStart.AddDays(1);

    // ---------------------------------------------------------------- daily evaluation

    [Fact]
    public async Task Run_StoresTheRecommendationWithEverythingItWasDecidedFrom()
    {
        var installationId = await SeedPlantAsync();

        await RunAsync();

        var assessment = await Factory.ExecuteDbAsync(db =>
            db.Set<MaintenanceRiskAssessment>().AsNoTracking().SingleAsync(a => a.InstallationId == installationId));
        var stored = await SingleAsync(installationId);
        Assert.Equal((assessment.Id, Day), (stored.AssessmentId, stored.Day));
        Assert.Equal(RecommendationState.Proposed, stored.State);
        Assert.Equal((MaintenanceAction.RemoteDiagnostics, PrescriptionRule.LowCostCheck), (stored.Action, stored.Rule));
        Assert.Equal((0.7, 0.45, FaultCause.StringOutage), (stored.Risk, stored.RiskThreshold, stored.LikelyCause));
        Assert.Equal((FakeMlServer.DefaultVersion, 0.14), (stored.ModelVersion, stored.AlertProbability));
        Assert.Equal(16, stored.DailyEnergyKwh, 6);
        Assert.Equal(4.243, stored.ExpectedLossKwh, 3);
        Assert.Equal(0.55m, stored.ExpectedLossEur);
        Assert.Equal((12.50m, 0.08m, -12.42m), (stored.CostEur, stored.BenefitEur, stored.NetBenefitEur));
        Assert.Equal((Today.AddDays(2), ServiceTicketPriority.Low), (stored.DueOn, stored.Priority));
        Assert.Equal((false, null), (stored.RainExpected, stored.PlannedVisitOn));
        Assert.Contains("čistý prínos −12,42 €", stored.Rationale, StringComparison.Ordinal);
        Assert.Equal((Now, Now), (stored.CreatedAt, stored.UpdatedAt));

        using var calculation = JsonDocument.Parse(stored.CalculationJson);
        Assert.Equal(0.45, calculation.RootElement.GetProperty("input").GetProperty("probabilities").GetProperty("stringOutage").GetDouble());
        var options = calculation.RootElement.GetProperty("options");
        Assert.Equal(205, options.GetProperty("actions").GetProperty("TechnicianVisit").GetProperty("costEur").GetDecimal());
        Assert.Equal(7.5, options.GetProperty("causes").GetProperty("StringOutage").GetProperty("avoidableDays").GetDouble());
        Assert.Equal(
            ["RemoteDiagnostics", "TechnicianVisit"],
            calculation.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task Run_NextDayWithTheSameAction_UpdatesTheRecommendation_ButNotItsDate()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();
        var first = await SingleAsync(installationId);

        Clock.Advance(TimeSpan.FromDays(1));
        Ml.Risk = 0.8;
        await RunAsync();

        var second = await SingleAsync(installationId);
        Assert.Equal((first.Id, first.CreatedAt, first.DueOn), (second.Id, second.CreatedAt, second.DueOn));
        Assert.Equal((Day.AddDays(1), 0.8, Now.AddDays(1)), (second.Day, second.Risk, second.UpdatedAt));
        Assert.Contains("termín 23. 6. 2026", second.Rationale, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_NextDayWithAnotherAction_SetsANewDate()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();

        Clock.Advance(TimeSpan.FromDays(1));
        Ml.Cause = "soiling";
        await RunAsync();

        var stored = await SingleAsync(installationId);
        Assert.Equal((MaintenanceAction.CustomerCheck, Today.AddDays(1 + 5)), (stored.Action, stored.DueOn));
    }

    [Fact]
    public async Task Run_RiskBelowTheThreshold_CreatesNothing_AndRemovesTheProposedOne()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();
        Assert.Equal(1, await CountAsync());

        Ml.Risk = 0.2;
        Ml.Cause = null;
        await RunAsync();
        Assert.Equal(0, await CountAsync());

        var other = await SeedPlantAsync();
        await RunAsync();
        Assert.Equal(0, await CountAsync());
        Assert.NotEqual(installationId, other);
    }

    [Theory]
    [InlineData(RecommendationState.Accepted)]
    [InlineData(RecommendationState.Rejected)]
    public async Task Run_NeverChangesADecidedRecommendation(RecommendationState decided)
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();
        var first = await SingleAsync(installationId);
        await SetStateAsync(first.Id, decided);

        Ml.Risk = 0.2;
        Ml.Cause = null;
        await RunAsync();

        var kept = await SingleAsync(installationId);
        Assert.Equal((first.Id, decided, 0.7), (kept.Id, kept.State, kept.Risk));
    }

    [Fact]
    public async Task EvaluatingAnOlderDay_DoesNotChangeTheRecommendation()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();

        Ml.Cause = "soiling";
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaintenanceRiskService>()
            .AssessAsync(installationId, Day.AddDays(-1), CancellationToken.None);

        var stored = await SingleAsync(installationId);
        Assert.Equal((Day, FaultCause.StringOutage), (stored.Day, stored.LikelyCause));
        Assert.Equal(2, await Factory.ExecuteDbAsync(db => db.Set<MaintenanceRiskAssessment>().CountAsync()));
    }

    [Fact]
    public async Task Run_ServiceUnavailable_KeepsTheRecommendation()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();

        Ml.FailWith = HttpStatusCode.ServiceUnavailable;
        await RunAsync();

        Assert.Equal(MaintenanceAction.RemoteDiagnostics, (await SingleAsync(installationId)).Action);
    }

    // ---------------------------------------------------------------- rain

    // Labels are hours after 22:00 UTC, the local midnight; a label is the END of its hour. The clock is at 0.5.
    [Theory]
    [InlineData(new[] { 10 }, new[] { 5.0 }, true)]
    [InlineData(new[] { 10 }, new[] { 4.9 }, false)]
    [InlineData(new[] { 10, 12 }, new[] { 2.5, 2.5 }, true)] // the same day adds up
    [InlineData(new[] { 10, 24 }, new[] { 2.5, 2.5 }, true)] // the label of midnight belongs to the day before it
    [InlineData(new[] { 24, 25 }, new[] { 2.5, 2.5 }, false)] // two different days
    [InlineData(new[] { 48 }, new[] { 5.0 }, true)]
    [InlineData(new[] { 49 }, new[] { 5.0 }, false)] // later than 48 hours
    [InlineData(new[] { 0 }, new[] { 9.0 }, false)] // already over
    public async Task Run_SoilingWithEnoughRainInTheForecast_IsOnlyMonitored(int[] labels, double[] millimetres, bool rain)
    {
        var installationId = await SeedPlantAsync();
        await SeedRainAsync(installationId, labels, millimetres);
        Ml.Cause = "soiling";

        await RunAsync();

        var stored = await SingleAsync(installationId);
        Assert.Equal(rain, stored.RainExpected);
        Assert.Equal(rain ? MaintenanceAction.Monitor : MaintenanceAction.CustomerCheck, stored.Action);
    }

    [Fact]
    public async Task Run_IgnoresRainOfAnotherInstallation_AndAForecastWithoutPrecipitation()
    {
        var installationId = await SeedPlantAsync();
        await SeedRainAsync(installationId, [10], [null]);
        await SeedRainAsync(Guid.CreateVersion7(), [10], [20]);
        Ml.Cause = "soiling";

        await RunAsync();

        Assert.False((await SingleAsync(installationId)).RainExpected);
    }

    // ---------------------------------------------------------------- planned visit

    [Theory]
    [InlineData(0, true)]
    [InlineData(14, true)]
    [InlineData(15, false)]
    public async Task Run_WithAVisitWithinFourteenDays_RecommendsThePreventiveInspection(int daysAhead, bool inspection)
    {
        var installationId = await SeedPlantAsync();
        await SeedVisitAsync(installationId, daysAhead);

        await RunAsync();

        var stored = await SingleAsync(installationId);
        Assert.Equal(inspection ? MaintenanceAction.PreventiveInspection : MaintenanceAction.RemoteDiagnostics, stored.Action);
        Assert.Equal(inspection ? Today.AddDays(daysAhead) : null, stored.PlannedVisitOn);
        Assert.Equal(inspection ? Today.AddDays(daysAhead) : Today.AddDays(2), stored.DueOn);
    }

    [Fact]
    public async Task Run_UsesTheNearestPlannedVisitOfThisInstallation()
    {
        var installationId = await SeedPlantAsync();
        var other = await SeedPlantAsync(data: false, monitoring: false);
        await SeedVisitAsync(other, 1);
        var cancelled = await SeedVisitAsync(installationId, 2);
        await Factory.ExecuteDbAsync(db =>
            db.Database.ExecuteSqlAsync($"UPDATE service_visits SET state = 'Cancelled' WHERE id = {cancelled}"));
        await SeedVisitAsync(installationId, 9);
        await SeedVisitAsync(installationId, 6);

        await RunAsync();

        Assert.Equal(Today.AddDays(6), (await SingleAsync(installationId)).PlannedVisitOn);
    }

    // ---------------------------------------------------------------- database

    [Fact]
    public async Task Database_AllowsOneProposedRecommendation_AndAnyNumberOfDecidedOnes()
    {
        var installationId = await SeedPlantAsync(data: false);
        await SetStateAsync(await SeedAsync(installationId), RecommendationState.Accepted);
        await SetStateAsync(await SeedAsync(installationId), RecommendationState.Rejected);
        await SeedAsync(installationId);

        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => SeedAsync(installationId));

        Assert.True(duplicate.IsUniqueViolation("ux_maintenance_recommendations_proposed"));
    }

    // ---------------------------------------------------------------- endpoints

    [Fact]
    public async Task Endpoints_Anonymous_Return401()
    {
        using var client = Factory.CreateApiClient();

        foreach (var url in new[] { Url, $"{Url}/{Guid.CreateVersion7()}" })
        {
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Designer)]
    [InlineData(Roles.Technician)]
    [InlineData(Roles.Customer)] // also for its own installation: the costs are internal
    public async Task Endpoints_OtherRoles_Return403(string role)
    {
        var id = await SeedAsync(await SeedPlantAsync(data: false));
        using var client = Factory.CreateApiClient(Guid.CreateVersion7(), role);

        foreach (var url in new[] { Url, $"{Url}/{id}" })
        {
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Theory]
    [InlineData(Roles.Admin)]
    [InlineData(Roles.Operator)]
    public async Task Detail_ReturnsTheRecommendation_And404ForAMissingOne(string role)
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();
        var stored = await SingleAsync(installationId);
        using var client = Factory.CreateApiClient(Guid.CreateVersion7(), role);

        var detail = await client.GetJsonAsync<MaintenanceRecommendationResponse>($"{Url}/{stored.Id}");

        Assert.Equal((stored.Id, stored.Rationale, stored.NetBenefitEur), (detail.Id, detail.Rationale, detail.NetBenefitEur));
        Assert.False(string.IsNullOrEmpty(detail.InstallationName));
        using var raw = await client.GetAsync($"{Url}/{stored.Id}");
        Assert.Contains("\"action\":\"RemoteDiagnostics\"", await raw.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var missing = await client.GetAsync($"{Url}/{Guid.CreateVersion7()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task List_SortsByLossFirst_FiltersAndPages()
    {
        var small = await SeedAsync(await SeedPlantAsync(data: false), dailyEnergyKwh: 10, cause: FaultCause.StringOutage);
        var large = await SeedAsync(await SeedPlantAsync(data: false), dailyEnergyKwh: 900, cause: FaultCause.Shading);
        var decided = await SeedAsync(await SeedPlantAsync(data: false), dailyEnergyKwh: 100, cause: FaultCause.StringOutage);
        await SetStateAsync(decided, RecommendationState.Rejected);
        using var client = Operator();

        async Task<List<Guid>> IdsAsync(string query) =>
            (await client.GetJsonAsync<PagedResponse<MaintenanceRecommendationResponse>>($"{Url}?{query}")).Items.Select(i => i.Id).ToList();

        Assert.Equal([large, decided, small], await IdsAsync(""));
        Assert.Equal([large, small], await IdsAsync("state=proposed"));
        Assert.Equal([decided, small], await IdsAsync("action=RemoteDiagnostics"));
        Assert.Equal([small], await IdsAsync("state=Proposed&action=RemoteDiagnostics"));
        Assert.Equal([small, decided, large], await IdsAsync("sortBy=expectedLossKwh&sortDir=asc"));
        Assert.Equal([decided], await IdsAsync("page=2&pageSize=1"));
        Assert.Empty(await IdsAsync("q=nonexistent-installation"));
        foreach (var key in new[] { "netBenefitEur", "dueOn", "createdAt", "installationName" })
        {
            Assert.Equal(3, (await IdsAsync($"sortBy={key}")).Count);
        }
    }

    [Theory]
    [InlineData("state=Done")]
    [InlineData("action=Replace")]
    [InlineData("sortBy=calculation")]
    [InlineData("pageSize=101")]
    public async Task List_InvalidQuery_Returns400(string query)
    {
        using var client = Operator();

        using var response = await client.GetAsync($"{Url}?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---------------------------------------------------------------- helpers

    private Task<MaintenanceRecommendation> SingleAsync(Guid installationId) =>
        Factory.ExecuteDbAsync(db =>
            db.Set<MaintenanceRecommendation>().AsNoTracking().SingleAsync(r => r.InstallationId == installationId));

    private Task<int> CountAsync() => Factory.ExecuteDbAsync(db => db.Set<MaintenanceRecommendation>().CountAsync());

    /// <summary>Sets only the state; the decisions themselves are tested in <see cref="RecommendationDecisionTests"/>.</summary>
    private Task SetStateAsync(Guid id, RecommendationState state) =>
        Factory.ExecuteDbAsync(db =>
            db.Database.ExecuteSqlAsync($"UPDATE maintenance_recommendations SET state = {state.ToString()} WHERE id = {id}"));

    private Task<Guid> SeedAsync(Guid installationId, double dailyEnergyKwh = 16, FaultCause cause = FaultCause.StringOutage) =>
        Factory.ExecuteDbAsync(async db =>
        {
            var options = Factory.Services.GetRequiredService<IOptions<PrescriptionOptions>>().Value;
            var probabilities = new FaultProbabilities(
                0.2, 0, cause == FaultCause.Shading ? 0.8 : 0, cause == FaultCause.StringOutage ? 0.8 : 0, 0, 0);
            var assessment = MaintenanceRiskAssessment.Create(
                installationId, Day, new RiskEvaluation("seeded", probabilities, 0.8, 0.45, cause), Now);
            var input = new PrescriptionInput(0.8, 0.45, cause, probabilities, dailyEnergyKwh, false, null, Today);
            var recommendation = MaintenanceRecommendation.Create(
                assessment, input, PrescriptionRules.Decide(input, options)!, options, Now);
            db.Add(recommendation);
            await db.SaveChangesAsync();
            return recommendation.Id;
        });

    private Task SeedRainAsync(Guid installationId, int[] labels, double[] millimetres) =>
        SeedRainAsync(installationId, labels, millimetres.Select(mm => (double?)mm).ToArray());

    private Task SeedRainAsync(Guid installationId, int[] labels, double?[] millimetres) =>
        Factory.ExecuteDbAsync(async db =>
        {
            db.AddRange(labels.Zip(millimetres, (label, mm) => WeatherForecast.Create(
                installationId,
                new WeatherForecastPoint(Midnight.AddHours(label).UtcDateTime, 0, 0, 0, 90, 15, 2, mm),
                48.15,
                17.11,
                Now.UtcDateTime)));
            await db.SaveChangesAsync();
        });

    private Task<Guid> SeedVisitAsync(Guid installationId, int daysAhead) =>
        Factory.ExecuteDbAsync(async db =>
        {
            var customerId = await db.Set<Installation>().Where(i => i.Id == installationId).Select(i => i.CustomerId).SingleAsync();
            var user = Guid.CreateVersion7();
            var ticket = ServiceTicket.Create(
                installationId, customerId, "Servis", "Plánovaný servis", ServiceTicketPriority.Low, ServiceTicketOrigin.Manual, [], user, Now);
            // 23:00 local time: the local day counts, not the UTC one.
            var visit = ServiceVisit.Plan(ticket.Id, user, Midnight.AddDays(daysAhead).AddHours(23), 60, user, Now);
            db.AddRange(ticket, visit);
            await db.SaveChangesAsync();
            return visit.Id;
        });
}
