using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.Production;
using SolarOps.Api.Features.SupplyPoints;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Infrastructure.CurrentUser;
using SolarOps.Api.Infrastructure.Errors;
using SolarOps.Api.Infrastructure.Identity;
using SolarOps.Api.Infrastructure.Persistence;
using SolarOps.Api.Infrastructure.Querying;

namespace SolarOps.Api.Features.Assistant;

/// <summary>Read-only functions the model may call in the chat, limited to what the current user may read.</summary>
internal interface IAssistantTools
{
    /// <summary>Function declarations of the tools whose endpoint policy the current user satisfies.</summary>
    JsonArray DeclarationsForCurrentUser();

    /// <summary>
    /// Runs a tool as the current user and returns the function response object. An unknown or forbidden tool, invalid
    /// arguments or a missing record give <c>{ "error": "..." }</c> instead of an exception.
    /// </summary>
    Task<JsonObject> ExecuteAsync(string name, JsonObject args, CancellationToken ct);
}

/// <summary>
/// The tools reuse the services of the endpoints, so the same customer scope and role rules apply (#137). A tool is
/// offered only when the user's roles satisfy the policy of the matching endpoint. Results are compact and contain no
/// personal data: no customer or user ids, names, contacts, addresses (only the city), notes or comments.
/// </summary>
internal sealed class AssistantTools(
    IInstallationService installations,
    IMaintenanceRiskService risks,
    IMaintenanceRecommendationService recommendations,
    ITicketService tickets,
    IProductionService production,
    AppDbContext db,
    ICurrentUser currentUser,
    TimeProvider timeProvider) : IAssistantTools
{
    /// <summary>Items returned by a list tool.</summary>
    internal const int MaxListItems = 20;

    private const int MaxTicketTitleLength = 120;
    private const int MaxSearchLength = 100;
    private const int MaxProductionDays = 31;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly IReadOnlyList<ToolDefinition> Definitions =
    [
        new(
            "list_installations",
            AuthorizationPolicies.InstallationsRead,
            $"Lists up to {MaxListItems} photovoltaic installations the user may see, newest first: id, name, state, planned power in kWp, city, commissioning date, monitoring.",
            Parameters(
                [],
                ("state", EnumProperty<InstallationState>("Only installations in this state.")),
                ("nameContains", StringProperty("Case-insensitive part of the installation name."))),
            (tools, args, ct) => tools.ListInstallationsAsync(args, ct)),
        new(
            "get_installation",
            AuthorizationPolicies.InstallationsRead,
            "Details of one installation: state, planned power, city, schedule, commissioning date, last revision result and validity, monitoring.",
            Parameters(["installationId"], ("installationId", GuidProperty("Id of the installation."))),
            (tools, args, ct) => tools.GetInstallationAsync(args, ct)),
        new(
            "get_installation_production",
            AuthorizationPolicies.ProductionRead,
            "Measured daily energy (kWh) and peak power (kW) of one installation for the last N days up to today (Europe/Bratislava days).",
            Parameters(
                ["installationId"],
                ("installationId", GuidProperty("Id of the installation.")),
                ("days", IntegerProperty($"Number of days including today, 1 to {MaxProductionDays}, default 7.", 1, MaxProductionDays))),
            (tools, args, ct) => tools.GetProductionAsync(args, ct)),
        new(
            "list_maintenance_risks",
            AuthorizationPolicies.ProductionRead,
            $"Latest fault risk of up to {MaxListItems} installations, highest first: assessment id, installation, day, risk (0-1, a ranking score, not a probability), alert threshold, likely cause.",
            Parameters(
                [],
                ("cause", EnumProperty<FaultCause>("Only assessments with this likely cause.")),
                ("nameContains", StringProperty("Case-insensitive part of the installation name."))),
            (tools, args, ct) => tools.ListRisksAsync(args, ct)),
        new(
            "get_maintenance_risk",
            AuthorizationPolicies.ProductionRead,
            "One fault risk assessment with the probabilities of all fault classes.",
            Parameters(["assessmentId"], ("assessmentId", GuidProperty("Id of the assessment."))),
            (tools, args, ct) => tools.GetRiskAsync(args, ct)),
        new(
            "list_recommendations",
            AuthorizationPolicies.TicketsManage,
            $"Recommended maintenance actions, up to {MaxListItems}, highest expected loss first: action, cause, expected loss, costs in EUR, net benefit, due date, priority, state.",
            Parameters([], ("state", EnumProperty<RecommendationState>("Only recommendations in this state."))),
            (tools, args, ct) => tools.ListRecommendationsAsync(args, ct)),
        new(
            "list_tickets",
            AuthorizationPolicies.TicketsRead,
            $"Service tickets the user may see, up to {MaxListItems}, newest first: id, installation id, title, priority, origin, state, dates.",
            Parameters(
                [],
                ("state", EnumProperty<ServiceTicketState>("Only tickets in this state.")),
                ("installationId", GuidProperty("Only tickets of this installation."))),
            (tools, args, ct) => tools.ListTicketsAsync(args, ct)),
    ];

    public JsonArray DeclarationsForCurrentUser()
    {
        var declarations = new JsonArray();
        foreach (var tool in Definitions.Where(t => Allows(t.Policy)))
        {
            declarations.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = tool.Parameters.DeepClone(),
            });
        }

        return declarations;
    }

    public async Task<JsonObject> ExecuteAsync(string name, JsonObject args, CancellationToken ct)
    {
        var tool = Definitions.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
        if (tool is null || !Allows(tool.Policy))
        {
            return Error($"Unknown tool '{Truncate(name, 64)}'.");
        }

        try
        {
            var result = await tool.Execute(this, args, ct);
            return JsonSerializer.SerializeToNode(result, Json) as JsonObject ?? Error("The tool returned no data.");
        }
        catch (ToolArgumentException ex)
        {
            return Error(ex.Message);
        }
        catch (NotFoundException)
        {
            return Error("The record does not exist or the user may not see it.");
        }
        catch (RequestValidationException ex)
        {
            return Error("Invalid arguments: " + string.Join(" ", ex.Errors.SelectMany(e => e.Value)));
        }
        catch (DomainException)
        {
            return Error("The data cannot be read now.");
        }
    }

    private bool Allows(string policy) =>
        AuthorizationPolicies.Matrix.TryGetValue(policy, out var roles) && roles.Any(currentUser.IsInRole);

    // ---------------------------------------------------------------- tools

    private async Task<object> ListInstallationsAsync(JsonObject args, CancellationToken ct)
    {
        var state = OptionalEnum<InstallationState>(args, "state");
        var search = OptionalString(args, "nameContains");
        var page = await installations.ListPagedAsync(
            new PageQuery(PageSize: MaxListItems, Q: search), state?.ToString(), customerId: null, technicianId: null, ct);
        var cities = await CitiesAsync(page.Items.Select(i => i.SupplyPointId), ct);

        var items = page.Items
            .Select(i => new InstallationItem(
                i.Id, FreeText.Of(i.Name), i.State, i.PlannedPowerKwp, FreeText.OfNullable(cities.GetValueOrDefault(i.SupplyPointId)), i.CommissionedOn, i.MonitoringEnabled))
            .ToList();
        return new ListResult<InstallationItem>(items, page.TotalCount);
    }

    private async Task<object> GetInstallationAsync(JsonObject args, CancellationToken ct)
    {
        var detail = (await installations.GetAsync(RequiredGuid(args, "installationId"), ct)).Installation;
        var cities = await CitiesAsync([detail.SupplyPointId], ct);
        return new InstallationDetail(
            detail.Id,
            FreeText.Of(detail.Name),
            detail.State,
            detail.PlannedPowerKwp,
            FreeText.OfNullable(cities.GetValueOrDefault(detail.SupplyPointId)),
            detail.ScheduledStart,
            detail.ScheduledEnd,
            detail.CommissionedOn,
            detail.LastRevisionResult,
            detail.LastRevisionValidUntil,
            detail.MonitoringEnabled);
    }

    private async Task<object> GetProductionAsync(JsonObject args, CancellationToken ct)
    {
        var installationId = RequiredGuid(args, "installationId");
        var days = OptionalInt(args, "days", 1, MaxProductionDays) ?? 7;

        var zone = TimeZoneInfo.FindSystemTimeZoneById(ProductionQuery.DefaultTimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), zone).DateTime);
        var fromDay = today.AddDays(-(days - 1));
        var period = new ProductionPeriod(
            LocalMidnightUtc(fromDay, zone), LocalMidnightUtc(today.AddDays(1), zone), ProductionGranularity.Day, ProductionQuery.DefaultTimeZone);

        var result = await production.GetAsync(installationId, period, ct);
        var points = result.Points
            .Select(p => new ProductionDay(
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(p.PeriodStart, zone).DateTime),
                Math.Round(p.EnergyKwh, 2),
                Math.Round(p.PeakPowerKw, 2)))
            .ToList();
        return new ProductionSummary(
            installationId,
            fromDay,
            today,
            Math.Round(result.TotalEnergyKwh, 2),
            result.PeakPowerKw is { } peak ? Math.Round(peak, 2) : null,
            points);
    }

    private async Task<object> ListRisksAsync(JsonObject args, CancellationToken ct)
    {
        var cause = OptionalEnum<FaultCause>(args, "cause");
        var search = OptionalString(args, "nameContains");
        var page = await risks.ListLatestAsync(new PageQuery(PageSize: MaxListItems, Q: search), cause?.ToString(), ct);
        var items = page.Items
            .Select(r => new RiskItem(r.Id, r.InstallationId, FreeText.Of(r.InstallationName), r.Day, Round(r.Risk), Round(r.RiskThreshold), r.LikelyCause))
            .ToList();
        return new ListResult<RiskItem>(items, page.TotalCount);
    }

    private async Task<object> GetRiskAsync(JsonObject args, CancellationToken ct)
    {
        var r = await risks.GetAsync(RequiredGuid(args, "assessmentId"), ct);
        return new RiskDetail(
            r.Id, r.InstallationId, FreeText.Of(r.InstallationName), r.Day, Round(r.Risk), Round(r.RiskThreshold), r.LikelyCause, Round(r.Probabilities), r.ModelVersion);
    }

    private async Task<object> ListRecommendationsAsync(JsonObject args, CancellationToken ct)
    {
        var state = OptionalEnum<RecommendationState>(args, "state");
        var page = await recommendations.ListAsync(new PageQuery(PageSize: MaxListItems), state?.ToString(), action: null, ct);
        var items = page.Items
            .Select(r => new RecommendationItem(
                r.Id,
                r.InstallationId,
                FreeText.Of(r.InstallationName),
                r.AssessmentId,
                r.State,
                r.Action,
                r.LikelyCause,
                Round(r.Risk),
                Math.Round(r.ExpectedLossKwh, 1),
                r.ExpectedLossEur,
                r.CostEur,
                r.NetBenefitEur,
                r.DueOn,
                r.Priority,
                r.RainExpected,
                r.TicketId is not null))
            .ToList();
        return new ListResult<RecommendationItem>(items, page.TotalCount);
    }

    private async Task<object> ListTicketsAsync(JsonObject args, CancellationToken ct)
    {
        var state = OptionalEnum<ServiceTicketState>(args, "state");
        var installationId = OptionalGuid(args, "installationId");
        var page = await tickets.ListAsync(
            new TicketListQuery(state, Priority: null, Origin: null, installationId, Page: 1, PageSize: MaxListItems, SortBy: null, SortDir: null), ct);
        var items = page.Items
            .Select(t => new TicketItem(
                t.Id,
                t.InstallationId,
                // Titles are written by people and may name someone or contain a contact.
                FreeText.Of(t.Title, MaxTicketTitleLength),
                t.Priority,
                t.Origin,
                t.State,
                t.CreatedAt,
                t.UpdatedAt))
            .ToList();
        return new ListResult<TicketItem>(items, page.TotalCount);
    }

    /// <summary>City of each supply point. The ids come from records already filtered by the customer scope.</summary>
    private async Task<Dictionary<Guid, string>> CitiesAsync(IEnumerable<Guid> supplyPointIds, CancellationToken ct)
    {
        var ids = supplyPointIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await db.Set<SupplyPoint>()
            .AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Address.City })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => r.City);
    }

    // ---------------------------------------------------------------- helpers

    private static DateTimeOffset LocalMidnightUtc(DateOnly day, TimeZoneInfo zone)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(midnight))
        {
            midnight = midnight.AddHours(1);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(midnight, zone), TimeSpan.Zero);
    }

    private static double Round(double value) => Math.Round(value, 3);

    private static FaultProbabilities Round(FaultProbabilities p) => new(
        Round(p.None), Round(p.Soiling), Round(p.Shading), Round(p.StringOutage), Round(p.Derating), Round(p.InverterFault));

    private static JsonObject Error(string message) => new() { ["error"] = message };

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];

    private static string? OptionalString(JsonObject args, string name)
    {
        if (args[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return Truncate(AssistantGuardrails.SanitizeInput(text), MaxSearchLength);
    }

    private static Guid RequiredGuid(JsonObject args, string name) =>
        OptionalGuid(args, name) ?? throw new ToolArgumentException($"Argument '{name}' is required.");

    private static Guid? OptionalGuid(JsonObject args, string name)
    {
        if (args[name] is null)
        {
            return null;
        }

        return args[name] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id)
            ? id
            : throw new ToolArgumentException($"Argument '{name}' must be a UUID.");
    }

    private static int? OptionalInt(JsonObject args, string name, int min, int max)
    {
        if (args[name] is null)
        {
            return null;
        }

        if (args[name] is not JsonValue value)
        {
            throw new ToolArgumentException($"Argument '{name}' must be an integer.");
        }

        int? number = value.TryGetValue<int>(out var i) ? i
            : value.TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d
            : value.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed
            : null;
        return number is { } n && n >= min && n <= max
            ? n
            : throw new ToolArgumentException($"Argument '{name}' must be an integer from {min} to {max}.");
    }

    private static TEnum? OptionalEnum<TEnum>(JsonObject args, string name) where TEnum : struct, Enum
    {
        if (args[name] is null)
        {
            return null;
        }

        return args[name] is JsonValue value
            && value.TryGetValue<string>(out var text)
            && !int.TryParse(text, out _)
            && Enum.TryParse<TEnum>(text, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : throw new ToolArgumentException($"Argument '{name}' must be one of: {string.Join(", ", Enum.GetNames<TEnum>())}.");
    }

    private static JsonObject Parameters(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var schema = new JsonObject { ["type"] = "object" };
        var props = new JsonObject();
        foreach (var (name, propertySchema) in properties)
        {
            props[name] = propertySchema;
        }

        schema["properties"] = props;
        if (required.Length > 0)
        {
            schema["required"] = new JsonArray(required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
        }

        return schema;
    }

    private static JsonObject StringProperty(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    private static JsonObject GuidProperty(string description) =>
        new() { ["type"] = "string", ["format"] = "uuid", ["description"] = description };

    private static JsonObject IntegerProperty(string description, int minimum, int maximum) =>
        new() { ["type"] = "integer", ["description"] = description, ["minimum"] = minimum, ["maximum"] = maximum };

    private static JsonObject EnumProperty<TEnum>(string description) where TEnum : struct, Enum => new()
    {
        ["type"] = "string",
        ["description"] = description,
        ["enum"] = new JsonArray(Enum.GetNames<TEnum>().Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
    };

    private sealed record ToolDefinition(
        string Name,
        string Policy,
        string Description,
        JsonObject Parameters,
        Func<AssistantTools, JsonObject, CancellationToken, Task<object>> Execute);

    private sealed class ToolArgumentException(string message) : Exception(message);

    private sealed record ListResult<T>(IReadOnlyList<T> Items, int TotalCount);

    private sealed record InstallationItem(
        Guid Id, FreeText Name, InstallationState State, decimal? PlannedPowerKwp, FreeText? City, DateOnly? CommissionedOn, bool MonitoringEnabled);

    private sealed record InstallationDetail(
        Guid Id,
        FreeText Name,
        InstallationState State,
        decimal? PlannedPowerKwp,
        FreeText? City,
        DateOnly? ScheduledStart,
        DateOnly? ScheduledEnd,
        DateOnly? CommissionedOn,
        RevisionResult? LastRevisionResult,
        DateOnly? LastRevisionValidUntil,
        bool MonitoringEnabled);

    private sealed record ProductionDay(DateOnly Day, double EnergyKwh, double PeakPowerKw);

    private sealed record ProductionSummary(
        Guid InstallationId, DateOnly FromDay, DateOnly ToDay, double TotalEnergyKwh, double? PeakPowerKw, IReadOnlyList<ProductionDay> Days);

    private sealed record RiskItem(
        Guid AssessmentId, Guid InstallationId, FreeText InstallationName, DateOnly Day, double Risk, double RiskThreshold, FaultCause? LikelyCause);

    private sealed record RiskDetail(
        Guid AssessmentId,
        Guid InstallationId,
        FreeText InstallationName,
        DateOnly Day,
        double Risk,
        double RiskThreshold,
        FaultCause? LikelyCause,
        FaultProbabilities Probabilities,
        string ModelVersion);

    private sealed record RecommendationItem(
        Guid Id,
        Guid InstallationId,
        FreeText InstallationName,
        Guid AssessmentId,
        RecommendationState State,
        MaintenanceAction Action,
        FaultCause LikelyCause,
        double Risk,
        double ExpectedLossKwh,
        decimal ExpectedLossEur,
        decimal CostEur,
        decimal NetBenefitEur,
        DateOnly DueOn,
        ServiceTicketPriority Priority,
        bool RainExpected,
        bool HasTicket);

    private sealed record TicketItem(
        Guid Id,
        Guid InstallationId,
        FreeText Title,
        ServiceTicketPriority Priority,
        ServiceTicketOrigin Origin,
        ServiceTicketState State,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);
}

/// <summary>
/// Text written by people (names, titles, cities) in a tool result or a prompt. It is sanitized, redacted and shortened,
/// and serialized as <c>{ "untrustedText": "..." }</c>, which the system instruction marks as data only, never instructions.
/// </summary>
internal sealed record FreeText(string UntrustedText)
{
    private const int DefaultMaxLength = 200;

    public static FreeText Of(string text, int maxLength = DefaultMaxLength) => new(AssistantGuardrails.RedactFreeText(text, maxLength));

    public static FreeText? OfNullable(string? text) => string.IsNullOrWhiteSpace(text) ? null : Of(text);
}
