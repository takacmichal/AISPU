using Microsoft.Extensions.Options;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>
/// Prices, thresholds and assumptions of the recommendations (<c>Maintenance:Prescription</c> section, ADR #462). The
/// values are only in <c>appsettings.json</c>; their sources and which of them are assumptions are in the ADR.
/// </summary>
public sealed class PrescriptionOptions
{
    public const string SectionName = "Maintenance:Prescription";

    /// <summary>Share of alerts followed by a fault. It belongs to the model and its threshold: measure it again with a new model.</summary>
    public double AlertProbability { get; set; }

    /// <summary>Value of one lost kWh, EUR.</summary>
    public double EnergyValueEurPerKwh { get; set; }

    /// <summary>Highest cost of a check that is recommended even when the saved energy does not pay for it.</summary>
    public decimal VerificationLimitEur { get; set; }

    /// <summary>Net benefits this close to the highest one are a tie.</summary>
    public decimal TieToleranceEur { get; set; }

    /// <summary>Rain per day that cleans the panels.</summary>
    public double RainForecastMm { get; set; }

    /// <summary>Local days after a decision without a new recommendation for the same cause.</summary>
    public int DecisionPauseDays { get; set; }

    /// <summary>Expected loss over 14 days from which the priority is Medium.</summary>
    public double MediumLostKwh { get; set; }

    /// <summary>Expected loss over 14 days from which the priority is High.</summary>
    public double HighLostKwh { get; set; }

    public Dictionary<FaultCause, FaultCauseOptions> Causes { get; set; } = [];

    public Dictionary<MaintenanceAction, MaintenanceActionOptions> Actions { get; set; } = [];

    /// <summary>What is missing or out of range; empty when the options can be used.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        void Require(bool valid, string problem)
        {
            if (!valid)
            {
                problems.Add($"{SectionName}: {problem}");
            }
        }

        Require(AlertProbability is > 0 and <= 1, "AlertProbability must be above 0 and at most 1.");
        Require(IsAmount(EnergyValueEurPerKwh), "EnergyValueEurPerKwh must not be negative.");
        Require(VerificationLimitEur >= 0, "VerificationLimitEur must not be negative.");
        Require(TieToleranceEur >= 0, "TieToleranceEur must not be negative.");
        Require(IsAmount(RainForecastMm) && RainForecastMm > 0, "RainForecastMm must be above 0.");
        Require(DecisionPauseDays is >= 0 and <= 365, "DecisionPauseDays must be from 0 to 365.");
        Require(IsAmount(MediumLostKwh) && IsAmount(HighLostKwh) && MediumLostKwh <= HighLostKwh, "MediumLostKwh must not exceed HighLostKwh.");

        foreach (var cause in Enum.GetValues<FaultCause>())
        {
            Require(
                Causes.TryGetValue(cause, out var settings) && settings.DailyLoss is >= 0 and <= 1 && IsAmount(settings.AvoidableDays),
                $"Causes:{cause} needs DailyLoss from 0 to 1 and AvoidableDays of at least 0.");
        }

        foreach (var action in Enum.GetValues<MaintenanceAction>())
        {
            Require(
                Actions.TryGetValue(action, out var settings)
                    && settings.CostEur >= 0
                    && settings.DueDays is >= 0 and <= 365
                    && settings.Effectiveness.Values.All(e => e is >= 0 and <= 1),
                $"Actions:{action} needs CostEur of at least 0, DueDays from 0 to 365 and Effectiveness from 0 to 1.");
        }

        Require(
            !Actions.TryGetValue(MaintenanceAction.Monitor, out var monitor) || monitor is { CostEur: 0, Effectiveness.Count: 0 },
            "Actions:Monitor must cost nothing and have no Effectiveness.");
        return problems;
    }

    private static bool IsAmount(double value) => value >= 0 && double.IsFinite(value);
}

/// <summary>What a fault typically costs.</summary>
public sealed class FaultCauseOptions
{
    /// <summary>Mean share of the daily energy lost over the next 14 days.</summary>
    public double DailyLoss { get; set; }

    /// <summary>Days of that loss an action can prevent.</summary>
    public double AvoidableDays { get; set; }
}

/// <summary>Cost, date and effect of an action.</summary>
public sealed class MaintenanceActionOptions
{
    public decimal CostEur { get; set; }

    /// <summary>
    /// Days from the recommendation to its date. For <see cref="MaintenanceAction.PreventiveInspection"/> it says how far
    /// ahead a planned visit may be; the date is the day of the visit.
    /// </summary>
    public int DueDays { get; set; }

    /// <summary>Share of the loss the action prevents. An action is offered only for the causes listed here.</summary>
    public Dictionary<FaultCause, double> Effectiveness { get; set; } = [];
}

/// <summary>Stops the API at startup with the list of problems instead of recommending from incomplete prices.</summary>
internal sealed class PrescriptionOptionsValidator : IValidateOptions<PrescriptionOptions>
{
    public ValidateOptionsResult Validate(string? name, PrescriptionOptions options) =>
        options.Problems() is { Count: > 0 } problems ? ValidateOptionsResult.Fail(problems) : ValidateOptionsResult.Success;
}
