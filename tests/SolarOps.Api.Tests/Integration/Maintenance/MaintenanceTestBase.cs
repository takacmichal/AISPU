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
using SolarOps.Api.Infrastructure.Identity;
using SolarOps.Api.Tests.Infrastructure;
using InstallationsTestData = SolarOps.Api.Tests.Integration.Installations.InstallationsTestData;

namespace SolarOps.Api.Tests.Integration.Maintenance;

/// <summary>
/// Seeded plants and a fake ML server behind the real typed client. The clock starts at 2026-06-20 22:30 UTC, which is
/// already June 21 in Bratislava, so the evaluated day is June 20.
/// </summary>
public abstract class MaintenanceTestBase : IClassFixture<PostgresFixture>, IDisposable
{
    private const int SeededDays = 10;

    protected static readonly DateTimeOffset Now = new(2026, 6, 20, 22, 30, 0, TimeSpan.Zero);
    protected static readonly DateOnly Day = new(2026, 6, 20);

    /// <summary>00:00 of the evaluated day in Bratislava.</summary>
    protected static readonly DateTimeOffset DayStart = new(2026, 6, 19, 22, 0, 0, TimeSpan.Zero);

    protected MaintenanceTestBase(PostgresFixture postgres)
    {
        Factory = new MaintenanceApiFactory(postgres, Ml, Clock);
    }

    protected FixedTimeProvider Clock { get; } = new(Now);

    protected FakeMlServer Ml { get; } = new();

    protected MaintenanceApiFactory Factory { get; }

    public void Dispose()
    {
        Factory.Dispose();
        Npgsql.NpgsqlConnection.ClearAllPools();
        GC.SuppressFinalize(this);
    }

    protected HttpClient Operator() => Factory.CreateApiClient(Guid.CreateVersion7(), Roles.Operator);

    protected Task<MaintenanceRiskRunResult> RunAsync(bool onlyMissing = false) =>
        Factory.Services.GetRequiredService<IMaintenanceRiskRun>().RunAsync(onlyMissing, CancellationToken.None);

    protected Task<Guid> NewUserAsync() =>
        Factory.ExecuteDbAsync(async db =>
        {
            var user = new AppUser { UserName = $"u-{Guid.NewGuid():N}@example.sk", Email = $"u-{Guid.NewGuid():N}@example.sk" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return user.Id;
        });

    /// <summary>
    /// A 5 kWp plant in operation. With data: predictions for the ten days up to the evaluated one and for the next day
    /// (2 kW and GHI 500 from 06:00 to 14:00 UTC, so 16 kWh per day; 20 °C, 6 mm of rain two days before the evaluated
    /// day) and an inverter that always delivers 1.8 kW, so r is 0.9.
    /// </summary>
    protected async Task<Guid> SeedPlantAsync(bool monitoring = true, bool data = true, Guid? customerId = null)
    {
        using var op = Operator();
        var request = InstallationsTestData.NewInstallationRequest(plannedPowerKwp: 5m);
        var installation = (await InstallationsTestData.CreateInstallationAsync(
            op, customerId is { } owner ? request with { CustomerId = owner } : request)).Installation;
        var id = installation.Id;
        if (monitoring)
        {
            // Monitoring is switched on by the commissioning workflow; the workflow itself has its own tests.
            await Factory.ExecuteDbAsync(db =>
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
        await Factory.ExecuteDbAsync(async db =>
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

            for (var hour = from; hour < DayStart.AddDays(2); hour = hour.AddHours(1))
            {
                var sunny = hour.Hour is >= 6 and < 14;
                var rain = hour == DayStart.AddDays(-2).AddHours(3) ? 6 : 0;
                db.Add(StoredPrediction.Create(
                    id, hour, sunny ? 2000 : 0, sunny ? 2000 : 0, sunny ? 500 : 0, 20, 20, rain, "test-model", Now));
            }

            await db.SaveChangesAsync();

            var samples = (SeededDays + 1) * 24 * 12;
            var start = from.UtcDateTime;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO telemetry_readings (device_id, ts, interval_sec, status, events, ac_power_w, total_wh, source, received_at)
                SELECT {deviceId}, {start} + k * INTERVAL '5 minutes', 300, 4, '[]'::jsonb, 1800, k * 150, 'simulator', {start}
                FROM generate_series(0, {samples}) AS k
                """);
        });
        return id;
    }

    protected sealed class MaintenanceApiFactory(PostgresFixture postgres, FakeMlServer ml, TimeProvider clock) : ApiFactory(postgres)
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
                services.Replace(ServiceDescriptor.Singleton(clock));
                services.AddHttpClient<IMlServiceClient, MlServiceClient>().ConfigurePrimaryHttpMessageHandler(() => ml);
            });
        }
    }

    /// <summary>Answers <c>POST /v1/maintenance/risk</c> like the ML service.</summary>
    protected sealed class FakeMlServer : HttpMessageHandler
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
