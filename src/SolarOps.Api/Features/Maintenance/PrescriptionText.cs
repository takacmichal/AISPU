using System.Globalization;
using SolarOps.Api.Features.Tickets;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>
/// Slovak rationale of a recommendation (template of ADR #462): plain text from the stored numbers, so the same inputs always
/// give the same text.
/// </summary>
internal static class PrescriptionText
{
    /// <summary>Fixed Slovak format: the ICU data of the server must not change the stored text.</summary>
    private static readonly CultureInfo Slovak = CreateCulture();

    public static string Rationale(PrescriptionInput input, Prescription result, PrescriptionOptions options)
    {
        var cause = input.LikelyCause!.Value;
        var text = string.Create(
            Slovak,
            $"Model vyhodnotil riziko {input.Risk:0.00} (prah {input.RiskThreshold:0.00}), najpravdepodobnejšia príčina je {Name(cause)}. "
            + $"Pri takom upozornení porucha do {PrescriptionRules.HorizonDays} dní nastane približne v {options.AlertProbability * 100:0.#} % prípadov. "
            + $"Očakávaná strata za {PrescriptionRules.HorizonDays} dní je {result.ExpectedLossKwh:#,0.0} kWh ({result.ExpectedLossEur:#,0.00} €). "
            + $"Odporúčame: {Name(result.Action)}, termín {result.DueOn:d. M. yyyy}. "
            + $"Náklad je {result.CostEur:#,0.00} €, očakávaný prínos {result.BenefitEur:#,0.00} €, čistý prínos {result.NetBenefitEur:#,0.00} €. "
            + $"Priorita: {Name(result.Priority)}. {Reason(result.Rule, options)}");

        // The model got neither of these causes right in the tests (ADR #462).
        return cause is FaultCause.StringOutage or FaultCause.InverterFault
            ? text + " Túto príčinu model pri testovaní neurčil správne ani raz, najprv ju treba overiť."
            : text;
    }

    public static string TicketTitle(string installationName)
    {
        var title = $"Údržba: {installationName}";
        return title.Length <= ServiceTicket.TitleMaxLength ? title : title[..ServiceTicket.TitleMaxLength];
    }

    /// <summary>
    /// Description of the ticket. The customer sees it, so it has no costs: the rationale goes to an internal comment.
    /// </summary>
    public static string TicketDescription(MaintenanceRecommendation recommendation)
    {
        var text = string.Create(
            Slovak,
            $"Odporúčané opatrenie: {Name(recommendation.Action)}\n"
            + $"Možná príčina: {Name(recommendation.LikelyCause)}\n"
            + $"Termín: {recommendation.DueOn:d. M. yyyy}\n"
            + $"Ide o preventívne odporúčanie z predikcie, porucha nemusí nastať.");
        return recommendation.Action == MaintenanceAction.CustomerCheck
            ? text + "\nPanely kontrolujte iba zo zeme, na strechu nevystupujte."
            : text;
    }

    private static string Reason(PrescriptionRule rule, PrescriptionOptions options) => rule switch
    {
        PrescriptionRule.ExpectedRain => string.Create(
            Slovak, $"V najbližších 48 hodinách má napršať aspoň {options.RainForecastMm:0.#} mm za deň, dážď môže panely očistiť."),
        PrescriptionRule.BestNetBenefit =>
            "Toto opatrenie má spomedzi dostupných opatrení najvyšší čistý prínos po zohľadnení pravidla pri rovnosti.",
        PrescriptionRule.PlannedVisit => "Samostatný zásah sa neoplatí, kontrola sa však dá spojiť s naplánovaným výjazdom.",
        PrescriptionRule.LowCostCheck =>
            "Samostatný zásah sa neoplatí. Odporúčame lacné overenie, aj keď jeho prínos z ušetrenej energie nepokryje náklad.",
        PrescriptionRule.NoSuitableAction => "Žiadne opatrenie sa neoplatí a overenie je nad povoleným limitom.",
        _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, null),
    };

    private static string Name(FaultCause cause) => cause switch
    {
        FaultCause.Soiling => "znečistenie panelov",
        FaultCause.Shading => "tienenie",
        FaultCause.StringOutage => "výpadok stringu",
        FaultCause.Derating => "obmedzenie výkonu pri prehriatí",
        FaultCause.InverterFault => "porucha striedača",
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null),
    };

    private static string Name(MaintenanceAction action) => action switch
    {
        MaintenanceAction.Monitor => "sledovať bez zásahu",
        MaintenanceAction.RemoteDiagnostics => "vzdialená diagnostika alebo reštart striedača",
        MaintenanceAction.CustomerCheck => "kontrola panelov zákazníkom zo zeme",
        MaintenanceAction.PreventiveInspection => "preventívna prehliadka pri naplánovanom výjazde",
        MaintenanceAction.PanelCleaning => "čistenie panelov s kontrolou",
        MaintenanceAction.TechnicianVisit => "výjazd technika (string, konektory)",
        MaintenanceAction.VegetationTrimming => "orez vegetácie alebo úprava tienenia",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static string Name(ServiceTicketPriority priority) => priority switch
    {
        ServiceTicketPriority.High => "vysoká",
        ServiceTicketPriority.Medium => "stredná",
        ServiceTicketPriority.Low => "nízka",
        _ => throw new ArgumentOutOfRangeException(nameof(priority), priority, null),
    };

    private static CultureInfo CreateCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = ",";
        culture.NumberFormat.NumberGroupSeparator = " ";
        culture.NumberFormat.NegativeSign = "−";
        return CultureInfo.ReadOnly(culture);
    }
}
