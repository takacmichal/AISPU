using System.Text.Json;
using System.Text.Json.Serialization;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Infrastructure.Errors;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>Proposed until a person decides (#473); Accepted and Rejected are final.</summary>
public enum RecommendationState
{
    Proposed,
    Accepted,
    Rejected,
}

/// <summary>
/// Recommended action for an alert of the fault risk (#472, ADR #462). An installation has at most one proposed
/// recommendation, which the daily evaluation updates. Everything the decision used is stored with it, so later changes of
/// the prices or of the assessment do not change its rationale. The installation is referenced by id only (module boundary).
/// </summary>
public sealed class MaintenanceRecommendation
{
    public const int RationaleMaxLength = 2000;
    public const int ReasonMaxLength = 1000;

    private static readonly JsonSerializerOptions CalculationJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private MaintenanceRecommendation()
    {
        ModelVersion = Rationale = string.Empty;
        CalculationJson = "{}";
    }

    public Guid Id { get; private set; }

    public Guid InstallationId { get; private set; }

    /// <summary>The assessment the recommendation comes from.</summary>
    public Guid AssessmentId { get; private set; }

    /// <summary>Evaluated local day of that assessment.</summary>
    public DateOnly Day { get; private set; }

    public RecommendationState State { get; private set; }

    public MaintenanceAction Action { get; private set; }

    /// <summary>The rule of the decision table that chose the action.</summary>
    public PrescriptionRule Rule { get; private set; }

    public FaultCause LikelyCause { get; private set; }

    /// <summary>Risk reported by the model, not a probability.</summary>
    public double Risk { get; private set; }

    public double RiskThreshold { get; private set; }

    public string ModelVersion { get; private set; }

    /// <summary>Share of alerts followed by a fault that the calculation used.</summary>
    public double AlertProbability { get; private set; }

    /// <summary>Mean expected energy per day that the calculation used.</summary>
    public double DailyEnergyKwh { get; private set; }

    public bool RainExpected { get; private set; }

    /// <summary>Planned visit within the window of the preventive inspection.</summary>
    public DateOnly? PlannedVisitOn { get; private set; }

    /// <summary>Expected loss over the next 14 days without any action.</summary>
    public double ExpectedLossKwh { get; private set; }

    public decimal ExpectedLossEur { get; private set; }

    public decimal CostEur { get; private set; }

    public decimal BenefitEur { get; private set; }

    /// <summary>Benefit minus cost; negative for a check that the saved energy does not pay for.</summary>
    public decimal NetBenefitEur { get; private set; }

    public DateOnly DueOn { get; private set; }

    public ServiceTicketPriority Priority { get; private set; }

    /// <summary>Slovak explanation for people.</summary>
    public string Rationale { get; private set; }

    /// <summary>JSON of the inputs, options and compared actions of the decision.</summary>
    public string CalculationJson { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>
    /// Time of the last daily evaluation that changed it. It identifies the version a person saw when deciding.
    /// </summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public Guid? DecidedBy { get; private set; }

    public string? RejectionReason { get; private set; }

    /// <summary>The service ticket created or supplemented when the recommendation was accepted.</summary>
    public Guid? TicketId { get; private set; }

    /// <summary>Throws a <see cref="DomainException"/> (409) unless <see cref="Accept"/> is possible.</summary>
    public void EnsureCanBeAccepted()
    {
        EnsureProposed();
        if (Action == MaintenanceAction.Monitor)
        {
            throw new DomainException("Monitoring needs no approval: there is nothing to do and the next evaluation decides again.");
        }
    }

    /// <summary>Proposed to Accepted, with the ticket that handles it.</summary>
    public void Accept(Guid ticketId, Guid by, DateTimeOffset now)
    {
        EnsureCanBeAccepted();
        State = RecommendationState.Accepted;
        TicketId = ticketId;
        DecidedBy = by;
        DecidedAt = now;
    }

    /// <summary>Proposed to Rejected, with the reason.</summary>
    public void Reject(string reason, Guid by, DateTimeOffset now)
    {
        EnsureProposed();
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > ReasonMaxLength)
        {
            throw new RequestValidationException("Reason", $"Reason is required and has at most {ReasonMaxLength} characters.");
        }

        State = RecommendationState.Rejected;
        RejectionReason = reason.Trim();
        DecidedBy = by;
        DecidedAt = now;
    }

    private void EnsureProposed()
    {
        if (State != RecommendationState.Proposed)
        {
            throw new DomainException($"The recommendation is already {State}, the decision cannot be changed.");
        }
    }

    internal static MaintenanceRecommendation Create(
        MaintenanceRiskAssessment assessment, PrescriptionInput input, Prescription result, PrescriptionOptions options, DateTimeOffset now)
    {
        var recommendation = new MaintenanceRecommendation
        {
            Id = Guid.CreateVersion7(),
            InstallationId = assessment.InstallationId,
            State = RecommendationState.Proposed,
            CreatedAt = now,
        };
        recommendation.Apply(assessment, input, result, options, now);
        return recommendation;
    }

    /// <summary>A new daily decision. The date stays while the action does (see <see cref="Prescription.KeepDueDate"/>).</summary>
    internal void Update(
        MaintenanceRiskAssessment assessment, PrescriptionInput input, Prescription result, PrescriptionOptions options, DateTimeOffset now) =>
        Apply(assessment, input, result.KeepDueDate(Action, DueOn), options, now);

    private void Apply(
        MaintenanceRiskAssessment assessment, PrescriptionInput input, Prescription result, PrescriptionOptions options, DateTimeOffset now)
    {
        AssessmentId = assessment.Id;
        Day = assessment.Day;
        ModelVersion = assessment.ModelVersion;
        LikelyCause = input.LikelyCause!.Value;
        Risk = input.Risk;
        RiskThreshold = input.RiskThreshold;
        DailyEnergyKwh = input.DailyEnergyKwh;
        RainExpected = input.RainExpected;
        PlannedVisitOn = input.PlannedVisitOn;
        AlertProbability = options.AlertProbability;
        Action = result.Action;
        Rule = result.Rule;
        ExpectedLossKwh = result.ExpectedLossKwh;
        ExpectedLossEur = result.ExpectedLossEur;
        CostEur = result.CostEur;
        BenefitEur = result.BenefitEur;
        NetBenefitEur = result.NetBenefitEur;
        DueOn = result.DueOn;
        Priority = result.Priority;
        Rationale = PrescriptionText.Rationale(input, result, options);
        CalculationJson = JsonSerializer.Serialize(new { input, options, result.Candidates }, CalculationJsonOptions);
        UpdatedAt = now;
    }
}
