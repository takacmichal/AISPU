using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using SolarOps.Api.Infrastructure.Identity;
using SolarOps.Api.Infrastructure.Jobs;
using SolarOps.Api.Infrastructure.Modules;
using SolarOps.Api.Infrastructure.Querying;
using SolarOps.Api.Infrastructure.Validation;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>
/// Predictive and prescriptive maintenance: the daily fault risk of the installations (#471, ADR #461) and the actions
/// recommended for it (#472, ADR #462).
/// </summary>
public sealed class MaintenanceModule : IModule
{
    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaintenanceOptions>()
            .Bind(configuration.GetSection(MaintenanceOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<PrescriptionOptions>()
            .Bind(configuration.GetSection(PrescriptionOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<PrescriptionOptions>, PrescriptionOptionsValidator>();

        services.AddScoped<IMaintenanceRecommendationService, MaintenanceRecommendationService>();
        services.AddScoped<IMaintenanceRiskService, MaintenanceRiskService>();
        services.AddSingleton<IMaintenanceRiskRun, MaintenanceRiskRun>();
        services.AddHostedService<MaintenanceRiskBackgroundService>();
        services.AddJob<MaintenanceRiskJob>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        // ADR #207, row "Alerty, telemetria": read for every role, a customer only its own.
        var risks = endpoints.MapGroup("/api/maintenance/risks")
            .WithTags("Maintenance")
            .RequireAuthorization(AuthorizationPolicies.ProductionRead);

        risks.MapGet("/", ListLatest)
            .WithName("ListMaintenanceRisks")
            .WithSummary("Latest fault risk of every installation")
            .WithDescription("Stored results of the daily evaluation, one per installation; the ML service is not called. "
                + "Filters: cause (Soiling, Shading, StringOutage, Derating, InverterFault), q (installation name, case-insensitive substring). "
                + "sortBy = risk | day | installationName | likelyCause, sortDir = asc | desc (default risk desc). "
                + "Defaults: page 1, pageSize 20 (max 100). A customer gets only its own installations.")
            .WithValidation<PageQuery>()
            .ProducesValidationProblem();

        risks.MapGet("/{id:guid}", Get)
            .WithName("GetMaintenanceRisk")
            .WithSummary("One fault risk assessment with the probabilities of all classes")
            .WithDescription("An assessment of another customer's installation is 404.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapGet("/api/installations/{installationId:guid}/maintenance-risks", GetHistory)
            .WithTags("Maintenance")
            .WithName("GetInstallationMaintenanceRiskHistory")
            .WithSummary("Fault risk of an installation over time")
            .WithDescription("Daily assessments of the last `days` days (1 to 366, default 90), oldest first. Days that could not be evaluated are missing: "
                + "too little data or an underproduction alarm. A customer sees only its own installations (another one is 404).")
            .WithValidation<MaintenanceRiskHistoryQuery>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireAuthorization(AuthorizationPolicies.ProductionRead);

        // The recommendations contain costs of the company and lead to service tickets, so only those who triage tickets read them.
        var recommendations = endpoints.MapGroup("/api/maintenance/recommendations")
            .WithTags("Maintenance")
            .RequireAuthorization(AuthorizationPolicies.TicketsManage);

        recommendations.MapGet("/", ListRecommendations)
            .WithName("ListMaintenanceRecommendations")
            .WithSummary("Recommended maintenance actions")
            .WithDescription("Created by the daily evaluation from the fault risk (ADR #462); an installation has at most one Proposed. "
                + "Filters: state (Proposed, Accepted, Rejected), action, q (installation name, case-insensitive substring). "
                + "sortBy = expectedLossKwh | netBenefitEur | dueOn | createdAt | installationName, sortDir = asc | desc "
                + "(default expectedLossKwh desc, which is also the order of the priority). Defaults: page 1, pageSize 20 (max 100).")
            .WithValidation<PageQuery>()
            .ProducesValidationProblem();

        recommendations.MapGet("/{id:guid}", GetRecommendation)
            .WithName("GetMaintenanceRecommendation")
            .WithSummary("One recommendation with its costs, benefit, date, priority and rationale")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    internal static async Task<Ok<PagedResponse<MaintenanceRiskResponse>>> ListLatest(
        [AsParameters] PageQuery page, string? cause, IMaintenanceRiskService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ListLatestAsync(page, cause, ct));

    internal static async Task<Ok<MaintenanceRiskResponse>> Get(Guid id, IMaintenanceRiskService service, CancellationToken ct) =>
        TypedResults.Ok(await service.GetAsync(id, ct));

    internal static async Task<Ok<PagedResponse<MaintenanceRecommendationResponse>>> ListRecommendations(
        [AsParameters] PageQuery page, string? state, string? action, IMaintenanceRecommendationService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ListAsync(page, state, action, ct));

    internal static async Task<Ok<MaintenanceRecommendationResponse>> GetRecommendation(
        Guid id, IMaintenanceRecommendationService service, CancellationToken ct) =>
        TypedResults.Ok(await service.GetAsync(id, ct));

    internal static async Task<Ok<MaintenanceRiskHistoryResponse>> GetHistory(
        Guid installationId, [AsParameters] MaintenanceRiskHistoryQuery query, IMaintenanceRiskService service, CancellationToken ct) =>
        TypedResults.Ok(await service.GetHistoryAsync(installationId, query.Days, ct));
}
