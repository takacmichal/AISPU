using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.Tickets;
using SolarOps.Api.Infrastructure.Errors;

namespace SolarOps.Api.Tests.Unit.Maintenance;

/// <summary>Decisions about a recommendation (#473) and what its ticket says.</summary>
public sealed class MaintenanceRecommendationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.CreateVersion7();
    private static readonly Guid Ticket = Guid.CreateVersion7();

    [Fact]
    public void Accept_RecordsWhoWhenAndTheTicket()
    {
        var recommendation = Create();

        recommendation.Accept(Ticket, User, Now);

        Assert.Equal(
            (RecommendationState.Accepted, (Guid?)Ticket, (Guid?)User, (DateTimeOffset?)Now, (string?)null),
            (recommendation.State, recommendation.TicketId, recommendation.DecidedBy, recommendation.DecidedAt, recommendation.RejectionReason));
    }

    [Fact]
    public void Reject_RecordsWhoWhenAndWhy()
    {
        var recommendation = Create();

        recommendation.Reject("  Panely boli včera vyčistené.  ", User, Now);

        Assert.Equal(
            (RecommendationState.Rejected, (Guid?)null, (Guid?)User, (DateTimeOffset?)Now, "Panely boli včera vyčistené."),
            (recommendation.State, recommendation.TicketId, recommendation.DecidedBy, recommendation.DecidedAt, recommendation.RejectionReason));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADecision_IsFinal(bool accepted)
    {
        var recommendation = Create();
        if (accepted)
        {
            recommendation.Accept(Ticket, User, Now);
        }
        else
        {
            recommendation.Reject("Dôvod", User, Now);
        }

        var state = recommendation.State;
        Assert.Throws<DomainException>(() => recommendation.Accept(Guid.CreateVersion7(), Guid.CreateVersion7(), Now.AddDays(1)));
        Assert.Throws<DomainException>(() => recommendation.Reject("Iný dôvod", Guid.CreateVersion7(), Now.AddDays(1)));
        Assert.Equal((state, (Guid?)User, (DateTimeOffset?)Now), (recommendation.State, recommendation.DecidedBy, recommendation.DecidedAt));
    }

    [Fact]
    public void Monitoring_CannotBeAccepted_ButCanBeRejected()
    {
        var recommendation = Create(PrescriptionRulesTests.Example with { RainExpected = true });
        Assert.Equal(MaintenanceAction.Monitor, recommendation.Action);

        Assert.Throws<DomainException>(() => recommendation.Accept(Ticket, User, Now));
        Assert.Equal(RecommendationState.Proposed, recommendation.State);

        recommendation.Reject("Nesledovať", User, Now);
        Assert.Equal(RecommendationState.Rejected, recommendation.State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Reject_NeedsAReason(string reason)
    {
        var recommendation = Create();

        Assert.Throws<RequestValidationException>(() => recommendation.Reject(reason, User, Now));
        Assert.Throws<RequestValidationException>(
            () => recommendation.Reject(new string('x', MaintenanceRecommendation.ReasonMaxLength + 1), User, Now));
        Assert.Equal(RecommendationState.Proposed, recommendation.State);
    }

    [Fact]
    public void TicketDescription_TellsTheCustomerWhatToDo_ButNoCosts()
    {
        var description = PrescriptionText.TicketDescription(Create());

        Assert.Equal(
            """
            Odporúčané opatrenie: kontrola panelov zákazníkom zo zeme
            Možná príčina: znečistenie panelov
            Termín: 6. 12. 2026
            Ide o preventívne odporúčanie z predikcie, porucha nemusí nastať.
            Panely kontrolujte iba zo zeme, na strechu nevystupujte.
            """.ReplaceLineEndings("\n"),
            description);
        Assert.DoesNotContain("€", description, StringComparison.Ordinal);
    }

    [Fact]
    public void TicketDescription_MentionsTheRoofOnlyForTheCustomerCheck()
    {
        var inspection = Create(PrescriptionRulesTests.Example with { PlannedVisitOn = new DateOnly(2026, 12, 4) });

        Assert.Equal(MaintenanceAction.PreventiveInspection, inspection.Action);
        Assert.DoesNotContain("strechu", PrescriptionText.TicketDescription(inspection), StringComparison.Ordinal);
    }

    [Fact]
    public void TicketTitle_FitsTheColumn()
    {
        Assert.Equal("Údržba: FVE Nitra", PrescriptionText.TicketTitle("FVE Nitra"));
        Assert.Equal(ServiceTicket.TitleMaxLength, PrescriptionText.TicketTitle(new string('x', 300)).Length);
    }

    private static MaintenanceRecommendation Create(PrescriptionInput? input = null)
    {
        var options = PrescriptionRulesTests.Defaults();
        input ??= PrescriptionRulesTests.Example;
        var assessment = MaintenanceRiskAssessment.Create(
            Guid.CreateVersion7(),
            new DateOnly(2026, 11, 30),
            new RiskEvaluation("test", input.Probabilities, input.Risk, input.RiskThreshold, input.LikelyCause),
            Now);
        return MaintenanceRecommendation.Create(assessment, input, PrescriptionRules.Decide(input, options)!, options, Now);
    }
}
