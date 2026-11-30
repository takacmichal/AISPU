using System.ComponentModel.DataAnnotations;
using SolarOps.Api.Features.Tickets;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>Recommended action for an alert of the fault risk (ADR #462). Amounts are in EUR incl. VAT.</summary>
/// <param name="Id">Id of the recommendation.</param>
/// <param name="InstallationId">Installation of the recommendation.</param>
/// <param name="InstallationName">Name of the installation.</param>
/// <param name="AssessmentId">Fault risk assessment it comes from.</param>
/// <param name="Day">Evaluated local day of the assessment.</param>
/// <param name="State">Proposed until a person decides.</param>
/// <param name="Action">Recommended action.</param>
/// <param name="Rule">Rule of the decision table that chose the action.</param>
/// <param name="LikelyCause">Most probable fault.</param>
/// <param name="Risk">Risk reported by the model, not a probability.</param>
/// <param name="RiskThreshold">Alert threshold of the model.</param>
/// <param name="ModelVersion">Version of the model.</param>
/// <param name="AlertProbability">Share of alerts followed by a fault, used in the calculation.</param>
/// <param name="DailyEnergyKwh">Mean expected energy per day, used in the calculation.</param>
/// <param name="RainExpected">Enough rain is forecast in the next 48 hours to clean the panels.</param>
/// <param name="PlannedVisitOn">Nearest planned visit soon enough for a preventive inspection; null without one.</param>
/// <param name="ExpectedLossKwh">Expected loss over the next 14 days.</param>
/// <param name="ExpectedLossEur">Value of the expected loss.</param>
/// <param name="CostEur">Cost of the action.</param>
/// <param name="BenefitEur">Expected benefit of the action.</param>
/// <param name="NetBenefitEur">Benefit minus cost; negative for a cheap check that the saved energy does not pay for.</param>
/// <param name="DueOn">Day until which the action should be done.</param>
/// <param name="Priority">Priority by the expected loss.</param>
/// <param name="Rationale">Slovak explanation.</param>
/// <param name="CreatedAt">When it was proposed, UTC.</param>
/// <param name="UpdatedAt">Last daily evaluation that changed it, UTC; send it back unchanged with a decision.</param>
/// <param name="DecidedAt">When a person decided, UTC; null while Proposed.</param>
/// <param name="DecidedBy">User who decided.</param>
/// <param name="RejectionReason">Why it was rejected.</param>
/// <param name="TicketId">Service ticket created or supplemented by accepting it.</param>
public sealed record MaintenanceRecommendationResponse(
    Guid Id,
    Guid InstallationId,
    string InstallationName,
    Guid AssessmentId,
    DateOnly Day,
    RecommendationState State,
    MaintenanceAction Action,
    PrescriptionRule Rule,
    FaultCause LikelyCause,
    double Risk,
    double RiskThreshold,
    string ModelVersion,
    double AlertProbability,
    double DailyEnergyKwh,
    bool RainExpected,
    DateOnly? PlannedVisitOn,
    double ExpectedLossKwh,
    decimal ExpectedLossEur,
    decimal CostEur,
    decimal BenefitEur,
    decimal NetBenefitEur,
    DateOnly DueOn,
    ServiceTicketPriority Priority,
    string Rationale,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DecidedAt,
    Guid? DecidedBy,
    string? RejectionReason,
    Guid? TicketId)
{
    public static MaintenanceRecommendationResponse From(MaintenanceRecommendation r, string installationName) => new(
        r.Id,
        r.InstallationId,
        installationName,
        r.AssessmentId,
        r.Day,
        r.State,
        r.Action,
        r.Rule,
        r.LikelyCause,
        r.Risk,
        r.RiskThreshold,
        r.ModelVersion,
        r.AlertProbability,
        r.DailyEnergyKwh,
        r.RainExpected,
        r.PlannedVisitOn,
        r.ExpectedLossKwh,
        r.ExpectedLossEur,
        r.CostEur,
        r.BenefitEur,
        r.NetBenefitEur,
        r.DueOn,
        r.Priority,
        r.Rationale,
        r.CreatedAt,
        r.UpdatedAt,
        r.DecidedAt,
        r.DecidedBy,
        r.RejectionReason,
        r.TicketId);
}

/// <summary>Accepting a recommendation.</summary>
public sealed record AcceptRecommendationRequest
{
    /// <summary><c>updatedAt</c> of the recommendation the user saw; 409 when the daily evaluation has changed it since.</summary>
    [Required]
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>Rejecting a recommendation.</summary>
public sealed record RejectRecommendationRequest
{
    /// <summary><c>updatedAt</c> of the recommendation the user saw; 409 when the daily evaluation has changed it since.</summary>
    [Required]
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Why the action will not be done.</summary>
    [Required]
    [StringLength(MaintenanceRecommendation.ReasonMaxLength)]
    public string? Reason { get; init; }
}
