using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>Fault risk of an installation for the 14 days after <paramref name="Day"/> (ADR #461).</summary>
/// <param name="Id">Id of the assessment.</param>
/// <param name="InstallationId">Installation of the assessment.</param>
/// <param name="InstallationName">Name of the installation.</param>
/// <param name="Day">Evaluated local day (Europe/Bratislava).</param>
/// <param name="Risk">Probability that any fault comes, 0 to 1. Overestimated; compare it with the threshold and other installations.</param>
/// <param name="RiskThreshold">Alert threshold of the model version.</param>
/// <param name="LikelyCause">Most probable fault; null when the risk is below the threshold.</param>
/// <param name="Probabilities">Probability of each class.</param>
/// <param name="ModelVersion">Version of the model that evaluated the day.</param>
/// <param name="AssessedAt">Time of the last run that evaluated the day, UTC.</param>
public sealed record MaintenanceRiskResponse(
    Guid Id,
    Guid InstallationId,
    string InstallationName,
    DateOnly Day,
    double Risk,
    double RiskThreshold,
    FaultCause? LikelyCause,
    FaultProbabilities Probabilities,
    string ModelVersion,
    DateTimeOffset AssessedAt)
{
    public static MaintenanceRiskResponse From(MaintenanceRiskAssessment a, string installationName) => new(
        a.Id,
        a.InstallationId,
        installationName,
        a.Day,
        a.Risk,
        a.RiskThreshold,
        a.LikelyCause,
        a.Probabilities,
        a.ModelVersion,
        a.AssessedAt);
}

/// <summary>Assessments of one installation, oldest first; days that could not be evaluated are missing.</summary>
public sealed record MaintenanceRiskHistoryResponse(Guid InstallationId, IReadOnlyList<MaintenanceRiskResponse> Items);

/// <summary>Query of the history.</summary>
/// <param name="Days">Number of days back from today, 1 to 366, default 90.</param>
public sealed record MaintenanceRiskHistoryQuery([FromQuery(Name = "days")] int Days = MaintenanceRiskHistoryQuery.DefaultDays)
    : IValidatableObject
{
    public const int DefaultDays = 90;
    public const int MaxDays = 366;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Days is < 1 or > MaxDays)
        {
            yield return new ValidationResult($"Days must be between 1 and {MaxDays}.", ["days"]);
        }
    }
}
