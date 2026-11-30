using SolarOps.Api.Features.Tickets;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>Actions of ADR #462 in the order of its catalog, which decides the last tie.</summary>
public enum MaintenanceAction
{
    /// <summary>Watch the plant without doing anything.</summary>
    Monitor,

    /// <summary>Remote diagnostics or a restart of the inverter.</summary>
    RemoteDiagnostics,

    /// <summary>The customer looks at the panels and shading from the ground, never from the roof.</summary>
    CustomerCheck,

    /// <summary>Preventive inspection during a visit that is already planned.</summary>
    PreventiveInspection,

    PanelCleaning,

    /// <summary>Visit of a technician: string and connectors.</summary>
    TechnicianVisit,

    /// <summary>Trimming of vegetation or another change of the shading.</summary>
    VegetationTrimming,
}

/// <summary>The rule of the decision table (ADR #462) that chose the action.</summary>
public enum PrescriptionRule
{
    /// <summary>Rain is expected to clean the soiled panels.</summary>
    ExpectedRain,

    /// <summary>The highest positive net benefit, after the tie rule.</summary>
    BestNetBenefit,

    /// <summary>Nothing pays off, but the check can be done during a planned visit.</summary>
    PlannedVisit,

    /// <summary>Nothing pays off; a cheap check of the alert.</summary>
    LowCostCheck,

    /// <summary>Nothing pays off and the check costs more than the limit.</summary>
    NoSuitableAction,
}

/// <summary>What the decision depends on besides the options.</summary>
/// <param name="Risk">Risk reported by the model; it ranks the plants but is not a probability.</param>
/// <param name="RiskThreshold">Alert threshold of the model.</param>
/// <param name="LikelyCause">Null when the risk is below the threshold.</param>
/// <param name="Probabilities">Classes of the model; only the ratio between the faults is used.</param>
/// <param name="DailyEnergyKwh">Mean expected energy per day.</param>
/// <param name="RainExpected">Enough rain is forecast to clean the panels.</param>
/// <param name="PlannedVisitOn">Local day of the nearest planned visit soon enough for an inspection; null without one.</param>
/// <param name="Today">Local day of the decision.</param>
internal sealed record PrescriptionInput(
    double Risk,
    double RiskThreshold,
    FaultCause? LikelyCause,
    FaultProbabilities Probabilities,
    double DailyEnergyKwh,
    bool RainExpected,
    DateOnly? PlannedVisitOn,
    DateOnly Today);

/// <summary>An action that could be taken, with its money rounded to cents.</summary>
internal sealed record PrescriptionCandidate(MaintenanceAction Action, decimal CostEur, decimal BenefitEur, DateOnly DueOn)
{
    public decimal NetBenefitEur => BenefitEur - CostEur;
}

/// <summary>The chosen action and what it was chosen from.</summary>
internal sealed record Prescription(
    MaintenanceAction Action,
    PrescriptionRule Rule,
    decimal CostEur,
    decimal BenefitEur,
    DateOnly DueOn,
    double ExpectedLossKwh,
    decimal ExpectedLossEur,
    ServiceTicketPriority Priority,
    IReadOnlyList<PrescriptionCandidate> Candidates)
{
    public decimal NetBenefitEur => BenefitEur - CostEur;

    /// <summary>
    /// The recommendation is decided again every day. The date counts from its creation, so it must not move while the action
    /// stays the same. An inspection follows its visit and monitoring always lasts until the next evaluation.
    /// </summary>
    public Prescription KeepDueDate(MaintenanceAction previousAction, DateOnly previousDueOn) =>
        Action == previousAction && Action is not (MaintenanceAction.PreventiveInspection or MaintenanceAction.Monitor)
            ? this with { DueOn = previousDueOn }
            : this;
}

/// <summary>
/// Decision logic of ADR #462. The risk of the model is not a probability, so the money is computed from the measured share of
/// alerts followed by a fault. A paid action needs a positive net benefit; otherwise an alert gets only a cheap check, whose
/// benefit may be lower than its cost. Amounts are compared rounded to cents, exactly as they are shown.
/// </summary>
internal static class PrescriptionRules
{
    /// <summary>Horizon of the model (ADR #461).</summary>
    public const int HorizonDays = 14;

    /// <summary>Null below the alert threshold.</summary>
    public static Prescription? Decide(PrescriptionInput input, PrescriptionOptions options)
    {
        var shares = CauseShares(input.Probabilities);
        // The service compares the unrounded risk, so a missing cause also means below the threshold.
        if (input.LikelyCause is not { } cause || input.Risk < input.RiskThreshold || shares is null)
        {
            return null;
        }

        var lossKwh = options.AlertProbability * input.DailyEnergyKwh * HorizonDays
            * shares.Sum(s => s.Value * options.Causes[s.Key].DailyLoss);
        var candidates = Candidates(input, cause, shares, options);
        var (rule, chosen) = Choose(input, cause, candidates, options);

        return new Prescription(
            chosen.Action,
            rule,
            chosen.CostEur,
            chosen.BenefitEur,
            chosen.DueOn,
            lossKwh,
            Cents(lossKwh * options.EnergyValueEurPerKwh),
            Priority(lossKwh, options),
            candidates);
    }

    private static (PrescriptionRule Rule, PrescriptionCandidate Chosen) Choose(
        PrescriptionInput input, FaultCause cause, List<PrescriptionCandidate> candidates, PrescriptionOptions options)
    {
        var monitor = new PrescriptionCandidate(
            MaintenanceAction.Monitor, 0, 0, input.Today.AddDays(options.Actions[MaintenanceAction.Monitor].DueDays));
        if (cause == FaultCause.Soiling && input.RainExpected)
        {
            return (PrescriptionRule.ExpectedRain, monitor);
        }

        var profitable = candidates.Where(c => c.NetBenefitEur > 0).ToList();
        if (profitable.Count > 0)
        {
            var tie = profitable.Max(c => c.NetBenefitEur) - options.TieToleranceEur;
            return (PrescriptionRule.BestNetBenefit, profitable
                .Where(c => c.NetBenefitEur >= tie)
                .OrderBy(c => c.CostEur)
                .ThenBy(c => c.DueOn)
                .ThenBy(c => c.Action)
                .First());
        }

        PrescriptionCandidate? Check(MaintenanceAction action) =>
            candidates.FirstOrDefault(c => c.Action == action && c.CostEur <= options.VerificationLimitEur);

        if (Check(MaintenanceAction.PreventiveInspection) is { } inspection)
        {
            return (PrescriptionRule.PlannedVisit, inspection);
        }

        var check = cause is FaultCause.Soiling or FaultCause.Shading
            ? MaintenanceAction.CustomerCheck
            : MaintenanceAction.RemoteDiagnostics;
        return Check(check) is { } cheap ? (PrescriptionRule.LowCostCheck, cheap) : (PrescriptionRule.NoSuitableAction, monitor);
    }

    /// <summary>Actions offered for the likely cause. Their benefit counts every cause the action helps with.</summary>
    private static List<PrescriptionCandidate> Candidates(
        PrescriptionInput input, FaultCause cause, IReadOnlyDictionary<FaultCause, double> shares, PrescriptionOptions options)
    {
        var candidates = new List<PrescriptionCandidate>();
        foreach (var (action, settings) in options.Actions.OrderBy(a => a.Key))
        {
            if (action == MaintenanceAction.Monitor || !settings.Effectiveness.ContainsKey(cause))
            {
                continue;
            }

            var dueOn = action == MaintenanceAction.PreventiveInspection ? input.PlannedVisitOn : input.Today.AddDays(settings.DueDays);
            if (dueOn is not { } date)
            {
                continue;
            }

            var benefit = options.AlertProbability * input.DailyEnergyKwh * options.EnergyValueEurPerKwh
                * settings.Effectiveness.Sum(e =>
                    shares[e.Key] * options.Causes[e.Key].DailyLoss * options.Causes[e.Key].AvoidableDays * e.Value);
            candidates.Add(new PrescriptionCandidate(action, settings.CostEur, Cents(benefit), date));
        }

        return candidates;
    }

    /// <summary>Share of each fault among the faults; null when the model gives no fault any probability.</summary>
    private static Dictionary<FaultCause, double>? CauseShares(FaultProbabilities probabilities)
    {
        var faults = new Dictionary<FaultCause, double>
        {
            [FaultCause.Soiling] = probabilities.Soiling,
            [FaultCause.Shading] = probabilities.Shading,
            [FaultCause.StringOutage] = probabilities.StringOutage,
            [FaultCause.Derating] = probabilities.Derating,
            [FaultCause.InverterFault] = probabilities.InverterFault,
        };
        var total = faults.Values.Sum();
        return total > 0 ? faults.ToDictionary(f => f.Key, f => f.Value / total) : null;
    }

    /// <summary>Compares the loss rounded like a stored value, so a tiny floating point error cannot change the priority.</summary>
    private static ServiceTicketPriority Priority(double lossKwh, PrescriptionOptions options)
    {
        var loss = Math.Round(lossKwh, 6);
        return loss >= options.HighLostKwh ? ServiceTicketPriority.High
            : loss >= options.MediumLostKwh ? ServiceTicketPriority.Medium
            : ServiceTicketPriority.Low;
    }

    private static decimal Cents(double amount) => Math.Round((decimal)amount, 2, MidpointRounding.AwayFromZero);
}
