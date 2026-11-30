using System.ComponentModel.DataAnnotations;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>Daily evaluation of the fault risk (<c>Maintenance</c> section, #471). It also needs <c>Ml:BaseUrl</c>.</summary>
public sealed class MaintenanceOptions
{
    public const string SectionName = "Maintenance";

    /// <summary>Runs the evaluation inside the API. In Azure it is off and a Container Apps Job runs it (ADR #277).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How often the API looks for installations whose previous day has not been evaluated yet. Each day is evaluated once,
    /// but a restart or an outage of the ML service does not lose it.
    /// </summary>
    [Range(1, 1440)]
    public int CheckIntervalMinutes { get; set; } = 60;
}
