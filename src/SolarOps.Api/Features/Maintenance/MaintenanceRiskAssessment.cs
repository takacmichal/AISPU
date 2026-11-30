using SolarOps.Api.Features.MlIntegration;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>Faults the risk model distinguishes (ADR #461).</summary>
public enum FaultCause
{
    Soiling,
    Shading,
    StringOutage,
    Derating,
    InverterFault,
}

/// <summary>
/// Probability of each class: the fault behind the first daily energy loss of at least 5 % in the next 14 days, or none.
/// They are overestimated, because faults are oversampled in the training data (ADR #461).
/// </summary>
public sealed record FaultProbabilities(
    double None,
    double Soiling,
    double Shading,
    double StringOutage,
    double Derating,
    double InverterFault);

/// <summary>Checked answer of the ML service; an answer that cannot be stored is an <see cref="MlServiceException"/> (unusable).</summary>
internal sealed record RiskEvaluation(
    string ModelVersion,
    FaultProbabilities Probabilities,
    double Risk,
    double RiskThreshold,
    FaultCause? LikelyCause)
{
    private static readonly IReadOnlyDictionary<string, FaultCause> Causes = new Dictionary<string, FaultCause>(StringComparer.Ordinal)
    {
        ["soiling"] = FaultCause.Soiling,
        ["shading"] = FaultCause.Shading,
        ["string_outage"] = FaultCause.StringOutage,
        ["derating"] = FaultCause.Derating,
        ["inverter_fault"] = FaultCause.InverterFault,
    };

    public static RiskEvaluation From(MlRiskResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.ModelVersion) || response.ModelVersion.Length > MaintenanceRiskAssessment.ModelVersionMaxLength)
        {
            throw Unusable("model version");
        }

        FaultCause? cause = null;
        if (response.LikelyCause is { } name)
        {
            cause = Causes.TryGetValue(name, out var known) ? known : throw Unusable("cause");
        }

        double Probability(string key) =>
            response.Probabilities.TryGetValue(key, out var value) ? Share(value, key) : throw Unusable(key);

        return new RiskEvaluation(
            response.ModelVersion,
            new FaultProbabilities(
                Probability("none"),
                Probability("soiling"),
                Probability("shading"),
                Probability("string_outage"),
                Probability("derating"),
                Probability("inverter_fault")),
            Share(response.Risk, "risk"),
            Share(response.RiskThreshold, "risk threshold"),
            cause);
    }

    private static double Share(double value, string field) => value is >= 0 and <= 1 ? value : throw Unusable(field);

    private static MlServiceException Unusable(string field) =>
        new($"The ML service returned an invalid risk assessment ({field}).", isUnavailable: false);
}

/// <summary>
/// Fault risk of an installation for the 14 days after <see cref="Day"/> (#471). One row per installation and day: a
/// repeated run updates it. The installation is referenced by id only (module boundary).
/// </summary>
public sealed class MaintenanceRiskAssessment
{
    public const int ModelVersionMaxLength = 100;

    private MaintenanceRiskAssessment()
    {
        ModelVersion = string.Empty;
    }

    public Guid Id { get; private set; }

    public Guid InstallationId { get; private set; }

    /// <summary>Evaluated local day (Europe/Bratislava); the features use data up to its end.</summary>
    public DateOnly Day { get; private set; }

    public double NoneProbability { get; private set; }

    public double SoilingProbability { get; private set; }

    public double ShadingProbability { get; private set; }

    public double StringOutageProbability { get; private set; }

    public double DeratingProbability { get; private set; }

    public double InverterFaultProbability { get; private set; }

    /// <summary>Probability that any fault comes: 1 - P(none).</summary>
    public double Risk { get; private set; }

    /// <summary>Alert threshold of the model version.</summary>
    public double RiskThreshold { get; private set; }

    /// <summary>Most probable fault; null when the risk is below the threshold.</summary>
    public FaultCause? LikelyCause { get; private set; }

    public string ModelVersion { get; private set; }

    /// <summary>Time of the last run that evaluated the day.</summary>
    public DateTimeOffset AssessedAt { get; private set; }

    public FaultProbabilities Probabilities => new(
        NoneProbability, SoilingProbability, ShadingProbability, StringOutageProbability, DeratingProbability, InverterFaultProbability);

    internal static MaintenanceRiskAssessment Create(Guid installationId, DateOnly day, RiskEvaluation evaluation, DateTimeOffset now)
    {
        var assessment = new MaintenanceRiskAssessment { Id = Guid.CreateVersion7(), InstallationId = installationId, Day = day };
        assessment.Apply(evaluation, now);
        return assessment;
    }

    internal void Apply(RiskEvaluation evaluation, DateTimeOffset now)
    {
        NoneProbability = evaluation.Probabilities.None;
        SoilingProbability = evaluation.Probabilities.Soiling;
        ShadingProbability = evaluation.Probabilities.Shading;
        StringOutageProbability = evaluation.Probabilities.StringOutage;
        DeratingProbability = evaluation.Probabilities.Derating;
        InverterFaultProbability = evaluation.Probabilities.InverterFault;
        Risk = evaluation.Risk;
        RiskThreshold = evaluation.RiskThreshold;
        LikelyCause = evaluation.LikelyCause;
        ModelVersion = evaluation.ModelVersion;
        AssessedAt = now;
    }
}
