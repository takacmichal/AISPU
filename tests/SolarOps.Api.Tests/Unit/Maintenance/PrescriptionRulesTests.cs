using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.Tickets;

namespace SolarOps.Api.Tests.Unit.Maintenance;

/// <summary>Decision table of ADR #462. The defaults come from appsettings.json, so the worked example also checks them.</summary>
public sealed class PrescriptionRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 1);

    /// <summary>The worked example of the ADR: 9.9 kWp, 45 kWh per day, soiling.</summary>
    internal static readonly PrescriptionInput Example = new(
        Risk: 0.8069,
        RiskThreshold: 0.45,
        LikelyCause: FaultCause.Soiling,
        Probabilities: new FaultProbabilities(0.1931, 0.7442, 0.0475, 0, 0.0152, 0),
        DailyEnergyKwh: 45,
        RainExpected: false,
        PlannedVisitOn: null,
        Today: Today);

    // ---------------------------------------------------------------- worked example

    [Fact]
    public void Example_RecommendsTheCustomerCheck_WithTheNumbersOfTheAdr()
    {
        var result = Decide(Example);

        Assert.Equal(MaintenanceAction.CustomerCheck, result.Action);
        Assert.Equal(PrescriptionRule.LowCostCheck, result.Rule);
        Assert.Equal((4.20m, 0.51m, -3.69m), (result.CostEur, result.BenefitEur, result.NetBenefitEur));
        Assert.Equal(5.0, result.ExpectedLossKwh, 1);
        Assert.Equal(0.65m, result.ExpectedLossEur);
        Assert.Equal(ServiceTicketPriority.Low, result.Priority);
        Assert.Equal(new DateOnly(2026, 12, 6), result.DueOn);
        var cleaning = Assert.Single(result.Candidates, c => c.Action == MaintenanceAction.PanelCleaning);
        Assert.Equal((540m, 2.18m, -537.82m), (cleaning.CostEur, cleaning.BenefitEur, cleaning.NetBenefitEur));
    }

    [Fact]
    public void Example_RationaleIsTheTextOfTheAdr()
    {
        Assert.Equal(
            "Model vyhodnotil riziko 0,81 (prah 0,45), najpravdepodobnejšia príčina je znečistenie panelov. "
            + "Pri takom upozornení porucha do 14 dní nastane približne v 14 % prípadov. "
            + "Očakávaná strata za 14 dní je 5,0 kWh (0,65 €). "
            + "Odporúčame: kontrola panelov zákazníkom zo zeme, termín 6. 12. 2026. "
            + "Náklad je 4,20 €, očakávaný prínos 0,51 €, čistý prínos −3,69 €. Priorita: nízka. "
            + "Samostatný zásah sa neoplatí. Odporúčame lacné overenie, aj keď jeho prínos z ušetrenej energie nepokryje náklad.",
            PrescriptionText.Rationale(Example, Decide(Example), Defaults()));
    }

    [Fact]
    public void Example_WithAPlannedVisit_RecommendsThePreventiveInspection()
    {
        var visit = Today.AddDays(9);

        var result = Decide(Example with { PlannedVisitOn = visit });

        Assert.Equal(MaintenanceAction.PreventiveInspection, result.Action);
        Assert.Equal(PrescriptionRule.PlannedVisit, result.Rule);
        Assert.Equal((1.25m, -11.25m), (result.BenefitEur, result.NetBenefitEur));
        Assert.Equal(visit, result.DueOn);
    }

    [Fact]
    public void Example_WithRainExpected_IsOnlyMonitored_EvenWithAVisitAndAProfitableCleaning()
    {
        var options = Only(MaintenanceAction.PanelCleaning);

        var result = Decide(Example with { RainExpected = true, PlannedVisitOn = Today.AddDays(2) }, options);

        Assert.Equal(MaintenanceAction.Monitor, result.Action);
        Assert.Equal(PrescriptionRule.ExpectedRain, result.Rule);
        Assert.Equal((0m, 0m, 0m), (result.CostEur, result.BenefitEur, result.NetBenefitEur));
        Assert.Equal(Today.AddDays(1), result.DueOn);
    }

    // ---------------------------------------------------------------- rules

    [Theory]
    [InlineData(0.4499, FaultCause.Soiling)]
    [InlineData(0.45, null)] // the service rounds the risk; without a cause it was below the threshold
    public void BelowTheThreshold_ThereIsNoRecommendation(double risk, FaultCause? cause) =>
        Assert.Null(PrescriptionRules.Decide(Example with { Risk = risk, LikelyCause = cause }, Defaults()));

    [Fact]
    public void AtTheThreshold_ThereIsARecommendation() =>
        Assert.NotNull(PrescriptionRules.Decide(Example with { Risk = 0.45 }, Defaults()));

    [Fact]
    public void WithoutAnyFaultProbability_ThereIsNoRecommendation() =>
        Assert.Null(PrescriptionRules.Decide(Example with { Probabilities = new FaultProbabilities(1, 0, 0, 0, 0, 0) }, Defaults()));

    [Fact]
    public void Rain_MattersOnlyForSoiling()
    {
        var result = Decide(Cause(FaultCause.Shading) with { RainExpected = true });

        Assert.Equal(MaintenanceAction.CustomerCheck, result.Action);
    }

    [Theory]
    [InlineData(FaultCause.Soiling, MaintenanceAction.CustomerCheck)]
    [InlineData(FaultCause.Shading, MaintenanceAction.CustomerCheck)]
    [InlineData(FaultCause.StringOutage, MaintenanceAction.RemoteDiagnostics)]
    [InlineData(FaultCause.Derating, MaintenanceAction.RemoteDiagnostics)]
    [InlineData(FaultCause.InverterFault, MaintenanceAction.RemoteDiagnostics)]
    public void HomePlant_GetsTheCheapCheckOfTheCause(FaultCause cause, MaintenanceAction expected)
    {
        var result = Decide(Cause(cause));

        Assert.Equal(expected, result.Action);
        Assert.Equal(PrescriptionRule.LowCostCheck, result.Rule);
        Assert.True(result.NetBenefitEur < 0);
    }

    [Theory]
    [InlineData(MaintenanceAction.RemoteDiagnostics, FaultCause.StringOutage)]
    [InlineData(MaintenanceAction.RemoteDiagnostics, FaultCause.Derating)]
    [InlineData(MaintenanceAction.RemoteDiagnostics, FaultCause.InverterFault)]
    [InlineData(MaintenanceAction.CustomerCheck, FaultCause.Soiling)]
    [InlineData(MaintenanceAction.CustomerCheck, FaultCause.Shading)]
    [InlineData(MaintenanceAction.PreventiveInspection, FaultCause.InverterFault)]
    [InlineData(MaintenanceAction.PanelCleaning, FaultCause.Soiling)]
    [InlineData(MaintenanceAction.TechnicianVisit, FaultCause.StringOutage)]
    [InlineData(MaintenanceAction.TechnicianVisit, FaultCause.Derating)]
    [InlineData(MaintenanceAction.TechnicianVisit, FaultCause.InverterFault)]
    [InlineData(MaintenanceAction.VegetationTrimming, FaultCause.Shading)]
    public void EveryAction_IsRecommended_WhenItsNetBenefitIsPositive(MaintenanceAction action, FaultCause cause)
    {
        var input = Cause(cause) with { DailyEnergyKwh = 1000, PlannedVisitOn = Today.AddDays(3) };

        var result = Decide(input, Only(action));

        Assert.Equal(action, result.Action);
        Assert.Equal(PrescriptionRule.BestNetBenefit, result.Rule);
        Assert.True(result.NetBenefitEur > 0);
    }

    [Fact]
    public void Actions_AreOfferedOnlyForTheirCauses_AndTheInspectionOnlyWithAVisit()
    {
        MaintenanceAction[] Offered(PrescriptionInput input) => Decide(input).Candidates.Select(c => c.Action).Order().ToArray();

        Assert.Equal([MaintenanceAction.CustomerCheck, MaintenanceAction.PanelCleaning], Offered(Cause(FaultCause.Soiling)));
        Assert.Equal([MaintenanceAction.CustomerCheck, MaintenanceAction.VegetationTrimming], Offered(Cause(FaultCause.Shading)));
        Assert.Equal(
            [MaintenanceAction.RemoteDiagnostics, MaintenanceAction.PreventiveInspection, MaintenanceAction.TechnicianVisit],
            Offered(Cause(FaultCause.StringOutage) with { PlannedVisitOn = Today }));
    }

    [Fact]
    public void NetBenefitOfExactlyZero_IsNotWorthTheAction()
    {
        // 14 % x 0.13 EUR x 1000 kWh x 5.82 % x 55 days x 0.9 = 52.43 EUR
        var input = Cause(FaultCause.Soiling) with { DailyEnergyKwh = 1000 };
        var options = Only(MaintenanceAction.PanelCleaning);

        options.Actions[MaintenanceAction.PanelCleaning].CostEur = 52.43m;
        Assert.Equal(MaintenanceAction.Monitor, Decide(input, options).Action);

        options.Actions[MaintenanceAction.PanelCleaning].CostEur = 52.42m;
        Assert.Equal((MaintenanceAction.PanelCleaning, 0.01m), (Decide(input, options).Action, Decide(input, options).NetBenefitEur));
    }

    [Theory]
    [InlineData(15.00, MaintenanceAction.RemoteDiagnostics, PrescriptionRule.LowCostCheck)]
    [InlineData(15.01, MaintenanceAction.Monitor, PrescriptionRule.NoSuitableAction)]
    public void Check_MustNotCostMoreThanTheLimit(decimal cost, MaintenanceAction action, PrescriptionRule rule)
    {
        var options = Defaults();
        options.Actions[MaintenanceAction.RemoteDiagnostics].CostEur = cost;

        var result = Decide(Cause(FaultCause.Derating), options);

        Assert.Equal((action, rule), (result.Action, result.Rule));
    }

    [Fact]
    public void InspectionOverTheLimit_FallsBackToTheCheapCheck()
    {
        var options = Defaults();
        options.Actions[MaintenanceAction.PreventiveInspection].CostEur = 15.01m;

        Assert.Equal(MaintenanceAction.CustomerCheck, Decide(Example with { PlannedVisitOn = Today }, options).Action);
    }

    // ---------------------------------------------------------------- ties

    [Theory]
    [InlineData(2.70, MaintenanceAction.CustomerCheck)] // net 26.43, exactly 1 EUR below 27.43: the cheaper one wins
    [InlineData(2.71, MaintenanceAction.PanelCleaning)] // net 26.42: the higher net benefit wins
    public void Tie_WithinOneEuro_IsWonByTheLowerCost(decimal checkCost, MaintenanceAction expected)
    {
        var options = Defaults();
        options.Actions[MaintenanceAction.PanelCleaning].CostEur = 25m; // benefit 52.43
        options.Actions[MaintenanceAction.CustomerCheck].CostEur = checkCost;
        options.Actions[MaintenanceAction.CustomerCheck].Effectiveness[FaultCause.Soiling] = 0.5; // benefit 29.13

        Assert.Equal(expected, Decide(Cause(FaultCause.Soiling) with { DailyEnergyKwh = 1000 }, options).Action);
    }

    [Theory]
    [InlineData(5, 14, MaintenanceAction.CustomerCheck)] // sooner
    [InlineData(14, 5, MaintenanceAction.PanelCleaning)]
    [InlineData(7, 7, MaintenanceAction.CustomerCheck)] // order of the catalog
    public void Tie_WithTheSameCost_IsWonByTheSoonerDate_ThenByTheCatalog(int checkDays, int cleaningDays, MaintenanceAction expected)
    {
        var options = Defaults();
        foreach (var (action, days) in new[] { (MaintenanceAction.CustomerCheck, checkDays), (MaintenanceAction.PanelCleaning, cleaningDays) })
        {
            options.Actions[action].CostEur = 10m;
            options.Actions[action].DueDays = days;
            options.Actions[action].Effectiveness[FaultCause.Soiling] = 0.5;
        }

        Assert.Equal(expected, Decide(Cause(FaultCause.Soiling) with { DailyEnergyKwh = 1000 }, options).Action);
    }

    [Fact]
    public void Tie_NeverPicksAnActionWithoutAPositiveNetBenefit()
    {
        var options = Defaults();
        options.Actions[MaintenanceAction.PanelCleaning].CostEur = 52.00m; // net 0.43
        options.Actions[MaintenanceAction.CustomerCheck].CostEur = 11.70m; // benefit 11.65, net -0.05, within 1 EUR

        Assert.Equal(MaintenanceAction.PanelCleaning, Decide(Cause(FaultCause.Soiling) with { DailyEnergyKwh = 1000 }, options).Action);
    }

    // ---------------------------------------------------------------- priority and date

    [Theory]
    [InlineData(9.99, ServiceTicketPriority.Low)]
    [InlineData(10, ServiceTicketPriority.Medium)]
    [InlineData(49.99, ServiceTicketPriority.Medium)]
    [InlineData(50, ServiceTicketPriority.High)]
    public void Priority_FollowsTheExpectedLoss(double lossKwh, ServiceTicketPriority expected)
    {
        var options = Defaults();
        options.AlertProbability = 1;
        options.Causes[FaultCause.Soiling].DailyLoss = 0.5; // the loss over 14 days is 7 x the daily energy

        Assert.Equal(expected, Decide(Cause(FaultCause.Soiling) with { DailyEnergyKwh = lossKwh / 7 }, options).Priority);
    }

    [Fact]
    public void KeepDueDate_HoldsTheDateOfAnUnchangedAction_ButNotOfAVisitOrMonitoring()
    {
        var earlier = Today.AddDays(-3);
        var check = Decide(Example);
        var inspection = Decide(Example with { PlannedVisitOn = Today.AddDays(9) });
        var monitor = Decide(Example with { RainExpected = true });

        Assert.Equal(earlier, check.KeepDueDate(MaintenanceAction.CustomerCheck, earlier).DueOn);
        Assert.Equal(check.DueOn, check.KeepDueDate(MaintenanceAction.RemoteDiagnostics, earlier).DueOn);
        Assert.Equal(Today.AddDays(9), inspection.KeepDueDate(MaintenanceAction.PreventiveInspection, earlier).DueOn);
        Assert.Equal(Today.AddDays(1), monitor.KeepDueDate(MaintenanceAction.Monitor, earlier).DueOn);
    }

    // ---------------------------------------------------------------- rationale

    [Fact]
    public void Rationale_SaysWhyForEveryRule()
    {
        var expensive = Defaults();
        expensive.Actions[MaintenanceAction.CustomerCheck].CostEur = 20m;
        var profitable = Only(MaintenanceAction.PanelCleaning);
        var large = Example with { DailyEnergyKwh = 1000 };
        var visit = Example with { PlannedVisitOn = Today.AddDays(2) };
        var rain = Example with { RainExpected = true };

        string Text(PrescriptionInput input, PrescriptionOptions options) =>
            PrescriptionText.Rationale(input, Decide(input, options), options);

        Assert.EndsWith("V najbližších 48 hodinách má napršať aspoň 5 mm za deň, dážď môže panely očistiť.", Text(rain, Defaults()), StringComparison.Ordinal);
        Assert.EndsWith("Toto opatrenie má spomedzi dostupných opatrení najvyšší čistý prínos po zohľadnení pravidla pri rovnosti.", Text(large, profitable), StringComparison.Ordinal);
        Assert.EndsWith("Samostatný zásah sa neoplatí, kontrola sa však dá spojiť s naplánovaným výjazdom.", Text(visit, Defaults()), StringComparison.Ordinal);
        Assert.EndsWith("Žiadne opatrenie sa neoplatí a overenie je nad povoleným limitom.", Text(Example, expensive), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FaultCause.StringOutage, true)]
    [InlineData(FaultCause.InverterFault, true)]
    [InlineData(FaultCause.Derating, false)]
    [InlineData(FaultCause.Soiling, false)]
    public void Rationale_WarnsAboutCausesTheModelNeverGotRight(FaultCause cause, bool warns)
    {
        var input = Cause(cause);

        var text = PrescriptionText.Rationale(input, Decide(input), Defaults());

        Assert.Equal(warns, text.EndsWith("Túto príčinu model pri testovaní neurčil správne ani raz, najprv ju treba overiť.", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- options

    [Fact]
    public void Defaults_AreComplete() => Assert.Empty(Defaults().Problems());

    [Fact]
    public void Options_ReportWhatIsMissingOrOutOfRange()
    {
        void Invalid(Action<PrescriptionOptions> change)
        {
            var options = Defaults();
            change(options);
            Assert.NotEmpty(options.Problems());
        }

        Invalid(o => o.Causes.Remove(FaultCause.Derating));
        Invalid(o => o.Actions.Remove(MaintenanceAction.Monitor));
        Invalid(o => o.Actions[MaintenanceAction.Monitor].CostEur = 1);
        Invalid(o => o.Actions[MaintenanceAction.PanelCleaning].CostEur = -1);
        Invalid(o => o.Actions[MaintenanceAction.PanelCleaning].DueDays = -1);
        Invalid(o => o.Actions[MaintenanceAction.PanelCleaning].Effectiveness[FaultCause.Soiling] = 1.1);
        Invalid(o => o.Causes[FaultCause.Soiling].DailyLoss = 1.1);
        Invalid(o => o.Causes[FaultCause.Soiling].AvoidableDays = -1);
        Invalid(o => o.AlertProbability = 0);
        Invalid(o => o.AlertProbability = double.NaN);
        Invalid(o => o.EnergyValueEurPerKwh = -0.1);
        Invalid(o => o.VerificationLimitEur = -1);
        Invalid(o => o.TieToleranceEur = -1);
        Invalid(o => o.RainForecastMm = 0);
        Invalid(o => o.DecisionPauseDays = -1);
        Invalid(o => (o.MediumLostKwh, o.HighLostKwh) = (50, 10));
        Assert.NotEmpty(new PrescriptionOptions().Problems());
        Assert.True(new PrescriptionOptionsValidator().Validate(null, new PrescriptionOptions()).Failed);
        Assert.True(new PrescriptionOptionsValidator().Validate(null, Defaults()).Succeeded);
    }

    // ---------------------------------------------------------------- helpers

    private static Prescription Decide(PrescriptionInput input, PrescriptionOptions? options = null) =>
        PrescriptionRules.Decide(input, options ?? Defaults())
            ?? throw new InvalidOperationException("No recommendation.");

    /// <summary>The example with a single possible cause.</summary>
    private static PrescriptionInput Cause(FaultCause cause) => Example with
    {
        LikelyCause = cause,
        Probabilities = new FaultProbabilities(
            0.2,
            cause == FaultCause.Soiling ? 0.8 : 0,
            cause == FaultCause.Shading ? 0.8 : 0,
            cause == FaultCause.StringOutage ? 0.8 : 0,
            cause == FaultCause.Derating ? 0.8 : 0,
            cause == FaultCause.InverterFault ? 0.8 : 0),
    };

    /// <summary>Options in which only <paramref name="action"/> is affordable.</summary>
    private static PrescriptionOptions Only(MaintenanceAction action)
    {
        var options = Defaults();
        foreach (var (name, settings) in options.Actions)
        {
            settings.CostEur = name == action ? 0.01m : name == MaintenanceAction.Monitor ? 0 : 10_000;
        }

        return options;
    }

    internal static PrescriptionOptions Defaults([CallerFilePath] string source = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", ".."));
        return new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(root, "src", "SolarOps.Api", "appsettings.json"))
            .Build()
            .GetSection(PrescriptionOptions.SectionName)
            .Get<PrescriptionOptions>()!;
    }
}
