using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.MlIntegration;

namespace SolarOps.Api.Tests.Unit.Maintenance;

public sealed class RiskEvaluationTests
{
    private static Dictionary<string, double> Probabilities() => new()
    {
        ["none"] = 0.2,
        ["soiling"] = 0.1,
        ["shading"] = 0.05,
        ["string_outage"] = 0.5,
        ["derating"] = 0.1,
        ["inverter_fault"] = 0.05,
    };

    private static MlRiskResponse Response(
        Dictionary<string, double>? probabilities = null, string? cause = "string_outage", double risk = 0.8, string version = "v1") =>
        new(version, probabilities ?? Probabilities(), risk, 0.45, cause);

    [Fact]
    public void From_MapsClassesAndCause()
    {
        var result = RiskEvaluation.From(Response());

        Assert.Equal(new FaultProbabilities(0.2, 0.1, 0.05, 0.5, 0.1, 0.05), result.Probabilities);
        Assert.Equal(FaultCause.StringOutage, result.LikelyCause);
        Assert.Equal(0.8, result.Risk);
        Assert.Equal(0.45, result.RiskThreshold);
        Assert.Equal("v1", result.ModelVersion);
    }

    [Theory]
    [InlineData("soiling", FaultCause.Soiling)]
    [InlineData("shading", FaultCause.Shading)]
    [InlineData("string_outage", FaultCause.StringOutage)]
    [InlineData("derating", FaultCause.Derating)]
    [InlineData("inverter_fault", FaultCause.InverterFault)]
    [InlineData(null, null)]
    public void From_KnowsEveryCauseOfTheService(string? wire, FaultCause? expected) =>
        Assert.Equal(expected, RiskEvaluation.From(Response(cause: wire)).LikelyCause);

    [Fact]
    public void From_UnusableAnswer_IsNotAnUnavailableService()
    {
        var missing = Probabilities();
        missing.Remove("derating");
        var outOfRange = Probabilities();
        outOfRange["soiling"] = 1.5;

        MlRiskResponse[] unusable =
        [
            Response(missing),
            Response(outOfRange),
            Response(cause: "hail"),
            Response(risk: double.NaN),
            Response(version: ""),
            Response(version: new string('v', MaintenanceRiskAssessment.ModelVersionMaxLength + 1)),
        ];

        Assert.All(unusable, response => Assert.False(Assert.Throws<MlServiceException>(() => RiskEvaluation.From(response)).IsUnavailable));
    }
}
