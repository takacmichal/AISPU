using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SolarOps.Api.Features.FveDesigns;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.MlIntegration;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Infrastructure.Identity;
using SolarOps.Api.Infrastructure.Jobs;
using SolarOps.Api.Infrastructure.Persistence;
using SolarOps.Api.Infrastructure.Querying;
using SolarOps.Api.Tests.Infrastructure;
using SolarOps.Api.Tests.Integration.Customers;
using InstallationsTestData = SolarOps.Api.Tests.Integration.Installations.InstallationsTestData;

namespace SolarOps.Api.Tests.Integration.Maintenance;

/// <summary>
/// The daily fault risk (#471) against a fake ML server behind the real typed client. The clock is fixed to
/// 2026-06-20 22:30 UTC, which is already June 21 in Bratislava, so the evaluated day is June 20.
/// </summary>
public sealed class MaintenanceRiskTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string RisksUrl = "/api/maintenance/risks";
    private const int SeededDays = 10;

    private static readonly DateTimeOffset Now = new(2026, 6, 20, 22, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 6, 20);

    /// <summary>00:00 of the evaluated day in Bratislava.</summary>
    private static readonly DateTimeOffset DayStart = new(2026, 6, 19, 22, 0, 0, TimeSpan.Zero);

    private readonly FakeMlServer _ml = new();
    private readonly MaintenanceApiFactory _factory;

    public MaintenanceRiskTests(PostgresFixture postgres)
    {
        _factory = new MaintenanceApiFactory(postgres, _ml);
    }

    public void Dispose()
    {
        _factory.Dispose();
        Npgsql.NpgsqlConnection.ClearAllPools();
    }

    private static string HistoryUrl(Guid installationId) => $"/api/installations/{installationId}/maintenance-risks";

    // ---------------------------------------------------------------- daily run

    [Fact]
    public async Task Run_EvaluatesThePreviousLocalDay_FromStoredProductionAndWeather()
    {
        var installationId = await SeedPlantAsync();

        var result = await RunAsync();

        Assert.Equal(new MaintenanceRiskRunResult(Day, 1, 1, 0, 0), result);
        using var request = JsonDocument.Parse(Assert.Single(_ml.Requests));
        Assert.Equal(installationId, request.RootElement.GetProperty("installationId").GetGuid());
        Assert.Equal("2026-06-20", request.RootElement.GetProperty("localDate").GetString());
        var features = request.RootElement.GetProperty("features");
        Assert.Equal(0.9, features.GetProperty("rDay").GetDouble(), 3);
        Assert.Equal(0.9, features.GetProperty("rMed7").GetDouble(), 3);
        Assert.Equal(0, features.GetProperty("rSlope14").GetDouble(), 3);
        Assert.Equal(8, features.GetProperty("validHours").GetInt32());
        Assert.Equal(5, features.GetProperty("kwp").GetDouble());
        Assert.Equal(20 + (500.0 / 32), features.GetProperty("cellTempMaxC").GetDouble(), 6);
        Assert.Equal(2, features.GetProperty("daysSinceRain").GetInt32());
        Assert.Equal(6, features.GetProperty("rain7DMm").GetDouble(), 6);

        var stored = await SingleAssessmentAsync(installationId);
        Assert.Equal(Day, stored.Day);
        Assert.Equal(0.7, stored.Risk);
        Assert.Equal(0.45, stored.RiskThreshold);
        Assert.Equal(FaultCause.StringOutage, stored.LikelyCause);
        Assert.Equal(new FaultProbabilities(0.3, 0.1, 0.05, 0.45, 0.06, 0.04), stored.Probabilities);
        Assert.Equal(FakeMlServer.DefaultVersion, stored.ModelVersion);
        Assert.Equal(Now, stored.AssessedAt);
    }

    [Fact]
    public async Task Run_RepeatedForTheSameDay_UpdatesTheRow()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();
        var first = await SingleAssessmentAsync(installationId);

        _ml.Risk = 0.2;
        _ml.Cause = null;
        _ml.Version = "test-risk-2";
        await RunAsync();

        var second = await SingleAssessmentAsync(installationId);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(0.2, second.Risk);
        Assert.Null(second.LikelyCause);
        Assert.Equal("test-risk-2", second.ModelVersion);
    }

    [Fact]
    public async Task Run_OnlyMissing_LeavesOutEvaluatedInstallations()
    {
        await SeedPlantAsync();
        await RunAsync();
        var added = await SeedPlantAsync();

        var result = await RunAsync(onlyMissing: true);

        Assert.Equal(new MaintenanceRiskRunResult(Day, 1, 1, 0, 0), result);
        Assert.Equal(2, _ml.Requests.Count);
        Assert.Equal(Day, (await SingleAssessmentAsync(added)).Day);
    }

    [Fact]
    public async Task Run_IgnoresInstallationsWithoutMonitoring_AndSkipsThoseWithoutData()
    {
        await SeedPlantAsync(monitoring: false);
        await SeedPlantAsync(data: false);

        var result = await RunAsync();

        Assert.Equal(new MaintenanceRiskRunResult(Day, 1, 0, 1, 0), result);
        Assert.Empty(_ml.Requests);
    }

    [Fact]
    public async Task Run_HourWithTooFewSamples_CountsAsMissing()
    {
        await SeedPlantAsync();
        // 10:00 to 11:00 UTC keeps 8 of its 12 samples.
        var from = DayStart.AddHours(12).UtcDateTime;
        var to = from.AddMinutes(20);
        await _factory.ExecuteDbAsync(db =>
            db.Database.ExecuteSqlAsync($"DELETE FROM telemetry_readings WHERE ts > {from} AND ts <= {to}"));

        await RunAsync();

        using var request = JsonDocument.Parse(Assert.Single(_ml.Requests));
        Assert.Equal(7, request.RootElement.GetProperty("features").GetProperty("validHours").GetInt32());
    }

    // Alarm times label an hour by its end: the day has the labels 23:00 (June 19) to 22:00 UTC (June 20).
    [Theory]
    [InlineData(-48, null, true)] // open since an earlier day
    [InlineData(-10, 1, true)] // ended in the first hour of the day
    [InlineData(-10, 0, false)] // ended in the last hour of the previous day
    [InlineData(24, 26, true)] // started in the last hour of the day
    [InlineData(25, 26, false)] // started in the first hour of the next day
    public async Task Run_DayWithAnUnderproductionAlarm_IsSkipped(int startHour, int? endHour, bool skipped)
    {
        var installationId = await SeedPlantAsync();
        await SeedAlarmAsync(installationId, DayStart.AddHours(startHour), endHour is { } end ? DayStart.AddHours(end) : null);

        var result = await RunAsync();

        Assert.Equal(skipped ? 1 : 0, result.Skipped);
        Assert.Equal(skipped ? 0 : 1, result.Succeeded);
        Assert.Equal(result.Succeeded, _ml.Requests.Count);
    }

    [Fact]
    public async Task Run_ServiceUnavailable_StopsAndKeepsTheStoredResult()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();
        await SeedPlantAsync();
        _ml.Requests.Clear();
        _ml.FailWith = HttpStatusCode.ServiceUnavailable; // also the answer without a stored model

        var result = await RunAsync();

        Assert.Equal(new MaintenanceRiskRunResult(Day, 2, 0, 0, 2), result);
        Assert.Equal(2, _ml.Requests.Count); // two attempts for the first installation, none for the second
        Assert.Equal(0.7, (await SingleAssessmentAsync(installationId)).Risk);
        Assert.Equal(JobRunner.Failed, await _factory.Services.RunJobAsync("maintenance-risk"));
    }

    [Fact]
    public async Task Run_UnusableAnswer_FailsOnlyThatInstallation()
    {
        await SeedPlantAsync();
        await SeedPlantAsync();
        _ml.InvalidAnswers = 1;

        var result = await RunAsync();

        Assert.Equal(new MaintenanceRiskRunResult(Day, 2, 1, 0, 1), result);
    }

    [Fact]
    public async Task Job_EvaluatesTheInstallations_EvenWhenTheScheduleIsOff()
    {
        var installationId = await SeedPlantAsync();

        Assert.Equal(JobRunner.Succeeded, await _factory.Services.RunJobAsync("maintenance-risk"));

        Assert.Equal(Day, (await SingleAssessmentAsync(installationId)).Day);
    }

    [Fact]
    public async Task Database_RejectsASecondAssessmentOfTheSameDay()
    {
        var installationId = await SeedPlantAsync(data: false);
        await SeedAssessmentAsync(installationId, Day);

        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => SeedAssessmentAsync(installationId, Day));

        Assert.True(duplicate.IsUniqueViolation("ix_maintenance_risk_assessments_installation_id_day"));
    }

    // ---------------------------------------------------------------- endpoints

    [Fact]
    public async Task Endpoints_Anonymous_Return401()
    {
        using var client = _factory.CreateApiClient();

        foreach (var url in AllUrls())
        {
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task Endpoints_AccountWithoutARole_Return403()
    {
        // Every role may read (ADR #207), so only an account without a role is refused.
        using var client = _factory.CreateApiClient(Guid.CreateVersion7());

        foreach (var url in AllUrls())
        {
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task List_ReturnsTheLatestAssessmentPerInstallation_HighestRiskFirst()
    {
        var low = await SeedPlantAsync(data: false);
        var high = await SeedPlantAsync(data: false);
        await SeedAssessmentAsync(low, Day.AddDays(-1), risk: 0.99);
        await SeedAssessmentAsync(low, Day, risk: 0.1, cause: null);
        await SeedAssessmentAsync(high, Day.AddDays(-3), risk: 0.6);
        using var client = Operator();

        var page = await client.GetJsonAsync<PagedResponse<MaintenanceRiskResponse>>(RisksUrl);

        Assert.Equal(2, page.TotalCount);
        Assert.Equal([high, low], page.Items.Select(i => i.InstallationId));
        Assert.Equal([0.6, 0.1], page.Items.Select(i => i.Risk));
        Assert.Equal([Day.AddDays(-3), Day], page.Items.Select(i => i.Day));
        Assert.All(page.Items, i => Assert.False(string.IsNullOrEmpty(i.InstallationName)));
    }

    [Fact]
    public async Task List_FiltersSortsAndPages()
    {
        var soiling = await SeedPlantAsync(data: false);
        var shading = await SeedPlantAsync(data: false);
        await SeedAssessmentAsync(soiling, Day, risk: 0.9, cause: FaultCause.Soiling);
        await SeedAssessmentAsync(shading, Day.AddDays(-1), risk: 0.5, cause: FaultCause.Shading);
        using var client = Operator();

        async Task<List<Guid>> IdsAsync(string query) =>
            (await client.GetJsonAsync<PagedResponse<MaintenanceRiskResponse>>($"{RisksUrl}?{query}"))
                .Items.Select(i => i.InstallationId).ToList();

        Assert.Equal([soiling], await IdsAsync("cause=soiling"));
        Assert.Empty(await IdsAsync("cause=Derating"));
        Assert.Equal([shading, soiling], await IdsAsync("sortBy=day&sortDir=asc"));
        Assert.Equal([shading, soiling], await IdsAsync("sortBy=risk&sortDir=asc"));
        Assert.Equal(2, (await IdsAsync("sortBy=installationName")).Count);
        Assert.Equal([shading, soiling], await IdsAsync("sortBy=likelyCause&sortDir=asc"));
        Assert.Equal([shading], await IdsAsync("page=2&pageSize=1"));
        Assert.Empty(await IdsAsync("q=nonexistent-installation"));
    }

    [Theory]
    [InlineData("cause=Hail")]
    [InlineData("sortBy=secret")]
    [InlineData("pageSize=101")]
    public async Task List_InvalidQuery_Returns400(string query)
    {
        using var client = Operator();

        using var response = await client.GetAsync($"{RisksUrl}?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Detail_ReturnsTheProbabilities_And404ForAMissingOne()
    {
        var installationId = await SeedPlantAsync();
        await RunAsync();
        var stored = await SingleAssessmentAsync(installationId);
        using var client = Operator();

        var detail = await client.GetJsonAsync<MaintenanceRiskResponse>($"{RisksUrl}/{stored.Id}");

        Assert.Equal(stored.Probabilities, detail.Probabilities);
        Assert.Equal(FaultCause.StringOutage, detail.LikelyCause);
        using var raw = await client.GetAsync($"{RisksUrl}/{stored.Id}");
        Assert.Contains("\"likelyCause\":\"StringOutage\"", await raw.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var missing = await client.GetAsync($"{RisksUrl}/{Guid.CreateVersion7()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task History_ReturnsTheRequestedDays_OldestFirst()
    {
        var installationId = await SeedPlantAsync(data: false);
        var other = await SeedPlantAsync(data: false);
        await SeedAssessmentAsync(other, Day);
        foreach (var daysAgo in new[] { 0, 5, 100 })
        {
            await SeedAssessmentAsync(installationId, Day.AddDays(-daysAgo));
        }

        using var client = Operator();

        var standard = await client.GetJsonAsync<MaintenanceRiskHistoryResponse>(HistoryUrl(installationId));
        var shorter = await client.GetJsonAsync<MaintenanceRiskHistoryResponse>(HistoryUrl(installationId) + "?days=1");
        var longer = await client.GetJsonAsync<MaintenanceRiskHistoryResponse>(HistoryUrl(installationId) + "?days=366");

        Assert.Equal([Day.AddDays(-5), Day], standard.Items.Select(i => i.Day));
        Assert.Equal([Day], shorter.Items.Select(i => i.Day));
        Assert.Equal(3, longer.Items.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(367)]
    public async Task History_InvalidDays_Returns400(int days)
    {
        var installationId = await SeedPlantAsync(data: false);
        using var client = Operator();

        using var response = await client.GetAsync($"{HistoryUrl(installationId)}?days={days}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task History_UnknownInstallation_Returns404()
    {
        using var client = Operator();

        using var response = await client.GetAsync(HistoryUrl(Guid.CreateVersion7()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Customer_SeesOnlyOwnInstallations_AndGets404ForForeignOnes()
    {
        var user = await NewUserAsync();
        using var sales = _factory.CreateApiClient(Guid.CreateVersion7(), Roles.Sales);
        var ownCustomer = await CustomerTestData.CreateAsync(sales, CustomerTestData.Person("risk-a@example.sk") with { UserId = user });
        var foreignCustomer = await CustomerTestData.CreateAsync(sales, CustomerTestData.Person("risk-b@example.sk", lastName: "Kováč"));
        var own = await SeedPlantAsync(data: false, customerId: ownCustomer.Id);
        var foreign = await SeedPlantAsync(data: false, customerId: foreignCustomer.Id);
        var ownAssessment = await SeedAssessmentAsync(own, Day);
        var foreignAssessment = await SeedAssessmentAsync(foreign, Day);
        using var customer = _factory.CreateApiClient(user, Roles.Customer);

        var list = await customer.GetJsonAsync<PagedResponse<MaintenanceRiskResponse>>(RisksUrl);
        Assert.Equal(own, Assert.Single(list.Items).InstallationId);
        Assert.Equal(1, list.TotalCount);
        Assert.Equal(own, (await customer.GetJsonAsync<MaintenanceRiskResponse>($"{RisksUrl}/{ownAssessment}")).InstallationId);
        Assert.Single((await customer.GetJsonAsync<MaintenanceRiskHistoryResponse>(HistoryUrl(own))).Items);

        using var foreignDetail = await customer.GetAsync($"{RisksUrl}/{foreignAssessment}");
        using var foreignHistory = await customer.GetAsync(HistoryUrl(foreign));
        Assert.Equal(HttpStatusCode.NotFound, foreignDetail.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignHistory.StatusCode);
    }

    // ---------------------------------------------------------------- helpers

    private static string[] AllUrls() =>
        [RisksUrl, $"{RisksUrl}/{Guid.CreateVersion7()}", HistoryUrl(Guid.CreateVersion7())];

    private HttpClient Operator() => _factory.CreateApiClient(Guid.CreateVersion7(), Roles.Operator);

    private Task<MaintenanceRiskRunResult> RunAsync(bool onlyMissing = false) =>
        _factory.Services.GetRequiredService<IMaintenanceRiskRun>().RunAsync(onlyMissing, CancellationToken.None);

    private Task<MaintenanceRiskAssessment> SingleAssessmentAsync(Guid installationId) =>
        _factory.ExecuteDbAsync(db =>
            db.Set<MaintenanceRiskAssessment>().AsNoTracking().SingleAsync(a => a.InstallationId == installationId));

    private Task<Guid> SeedAssessmentAsync(Guid installationId, DateOnly day, double risk = 0.7, FaultCause? cause = FaultCause.Soiling) =>
        _factory.ExecuteDbAsync(async db =>
        {
            var evaluation = new RiskEvaluation(
                "seeded", new FaultProbabilities(1 - risk, risk, 0, 0, 0, 0), risk, 0.45, cause);
            var assessment = MaintenanceRiskAssessment.Create(installationId, day, evaluation, Now);
            db.Add(assessment);
            await db.SaveChangesAsync();
            return assessment.Id;
        });

    private Task SeedAlarmAsync(Guid installationId, DateTimeOffset start, DateTimeOffset? end) =>
        _factory.ExecuteDbAsync(async db =>
        {
            var last = end ?? start.AddHours(2);
            var alarm = new MlAlarm(
                Guid.CreateVersion7(), start, end, start.AddHours(1), last, end is null, UnderproductionSeverity.Low,
                ServiceTicketPriority.Low, 0.6, 0.5, 3, 3, 3, 3, 1.8, 1.2, "sustained_underproduction", "Podvýroba", []);
            db.Add(UnderproductionAlarm.Create(installationId, alarm, ServiceTicketPriority.Low, Now));
            await db.SaveChangesAsync();
        });

    private Task<Guid> NewUserAsync() =>
        _factory.ExecuteDbAsync(async db =>
        {
            var user = new AppUser { UserName = $"u-{Guid.NewGuid():N}@example.sk", Email = $"u-{Guid.NewGuid():N}@example.sk" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return user.Id;
        });

    /// <summary>
    /// A 5 kWp plant in operation. With data: ten days of predictions (2 kW and GHI 500 from 06:00 to 14:00 UTC, 20 °C,
    /// 6 mm of rain two days before the evaluated day) and an inverter that always delivers 1.8 kW, so r is 0.9.
    /// </summary>
    private async Task<Guid> SeedPlantAsync(bool monitoring = true, bool data = true, Guid? customerId = null)
    {
        using var op = Operator();
        var request = InstallationsTestData.NewInstallationRequest(plannedPowerKwp: 5m);
        var installation = (await InstallationsTestData.CreateInstallationAsync(
            op, customerId is { } owner ? request with { CustomerId = owner } : request)).Installation;
        var id = installation.Id;
        if (monitoring)
        {
            // Monitoring is switched on by the commissioning workflow; the workflow itself has its own tests.
            await _factory.ExecuteDbAsync(db =>
                db.Database.ExecuteSqlAsync($"UPDATE installations SET monitoring_enabled = true WHERE id = {id}"));
        }

        if (!data)
        {
            return id;
        }

        using var response = await op.PostJsonAsync($"/api/installations/{id}/devices", new AddDeviceRequest
        {
            Type = DeviceType.Inverter,
            SerialNumber = $"INV-{Guid.NewGuid():N}"[..20],
            Manufacturer = "Test",
            Model = "Test",
            PowerW = 5000,
        });
        response.EnsureSuccessStatusCode();
        var deviceId = (await response.ReadJsonAsync<DeviceResponse>()).Id;

        var from = DayStart.AddDays(1 - SeededDays);
        await _factory.ExecuteDbAsync(async db =>
        {
            var stored = await db.Set<Installation>().AsNoTracking().SingleAsync(i => i.Id == id);
            var userId = Guid.CreateVersion7();
            var design = FveDesign.Request(stored.CustomerId, stored.SupplyPointId, null, userId, Now);
            design.RecordSiteSurvey("Strecha v poriadku", userId, Now);
            design.UpdateParameters(
                48.15,
                17.11,
                4500,
                ConsumptionProfile.Household,
                [new RoofPlane { Name = "Juh", AzimuthDeg = 0, TiltDeg = 35, UsableAreaM2 = 30, ShadingLossPercent = 0, RoofType = RoofType.PitchedTile }],
                Now);
            db.Add(design);

            for (var hour = from; hour < DayStart.AddDays(1); hour = hour.AddHours(1))
            {
                var sunny = hour.Hour is >= 6 and < 14;
                var rain = hour == DayStart.AddDays(-2).AddHours(3) ? 6 : 0;
                db.Add(StoredPrediction.Create(
                    id, hour, sunny ? 2000 : 0, sunny ? 2000 : 0, sunny ? 500 : 0, 20, 20, rain, "test-model", Now));
            }

            await db.SaveChangesAsync();

            var samples = SeededDays * 24 * 12;
            var start = from.UtcDateTime;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO telemetry_readings (device_id, ts, interval_sec, status, events, ac_power_w, total_wh, source, received_at)
                SELECT {deviceId}, {start} + k * INTERVAL '5 minutes', 300, 4, '[]'::jsonb, 1800, k * 150, 'simulator', {start}
                FROM generate_series(0, {samples}) AS k
                """);
        });
        return id;
    }

    private sealed class MaintenanceApiFactory(PostgresFixture postgres, FakeMlServer ml) : ApiFactory(postgres)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ml:BaseUrl", "http://ml.test");
            builder.UseSetting("Ml:RetryDelaySeconds", "0");
            builder.UseSetting("Ml:AnalysisEnabled", "false");
            builder.UseSetting("Maintenance:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new FixedTimeProvider(Now)));
                services.AddHttpClient<IMlServiceClient, MlServiceClient>().ConfigurePrimaryHttpMessageHandler(() => ml);
            });
        }
    }

    /// <summary>Answers <c>POST /v1/maintenance/risk</c> like the ML service.</summary>
    private sealed class FakeMlServer : HttpMessageHandler
    {
        public const string DefaultVersion = "test-risk-1";

        public List<string> Requests { get; } = [];

        public HttpStatusCode? FailWith { get; set; }

        /// <summary>How many of the next answers have a class missing.</summary>
        public int InvalidAnswers { get; set; }

        public double Risk { get; set; } = 0.7;

        public string? Cause { get; set; } = "string_outage";

        public string Version { get; set; } = DefaultVersion;

        // The stub outlives each request, so the base class must not dispose it with a test client.
        protected override void Dispose(bool disposing)
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/v1/maintenance/risk", request.RequestUri!.AbsolutePath);
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (FailWith is { } status)
            {
                return new HttpResponseMessage(status) { Content = new StringContent("model not available") };
            }

            var probabilities = new Dictionary<string, double>
            {
                ["none"] = 0.3,
                ["soiling"] = 0.1,
                ["shading"] = 0.05,
                ["string_outage"] = 0.45,
                ["derating"] = 0.06,
                ["inverter_fault"] = 0.04,
            };
            if (InvalidAnswers > 0)
            {
                InvalidAnswers--;
                probabilities.Remove("none");
            }

            using var body = JsonDocument.Parse(Requests[^1]);
            var json = JsonSerializer.Serialize(new
            {
                installationId = body.RootElement.GetProperty("installationId").GetGuid(),
                localDate = body.RootElement.GetProperty("localDate").GetString(),
                modelVersion = Version,
                probabilities,
                risk = Risk,
                riskThreshold = 0.45,
                likelyCause = Cause,
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
