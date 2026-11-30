using System.Text.Json.Serialization;
using SolarOps.Api.Features.Tickets;

namespace SolarOps.Api.Features.MlIntegration;

// Wire format of the ML service (ml/src/solarops_ml/prediction/service.py and detection/api.py). Internal: API clients
// never see these types. Nulls are omitted on the wire (see MlServiceClient) unless a field below says otherwise.

// InstallationId: Echoed by the service for tracing.
// Plant: Parameters of the installation.
// Weather: Hourly weather, strictly increasing, at most 168 hours.
internal sealed record MlPredictionRequest(Guid InstallationId, MlPlant Plant, IReadOnlyList<MlWeatherHour> Weather);

// AzimuthDeg: PVGIS convention as in RoofPlane: 0 = south, -90 = east, 90 = west.
// DcAcRatio: Null is omitted; the service then uses its default ratio.
internal sealed record MlPlant(double Latitude, double Longitude, double DcCapacityKw, double TiltDeg, double AzimuthDeg, double? DcAcRatio);

// Timestamp: Start of the hour, UTC; the row describes [t, t + 1 h).
// PrecipitationMm: Never sent (the service rejects unknown fields), only stored with the prediction for the fault risk (#471).
internal sealed record MlWeatherHour(
    DateTimeOffset Timestamp,
    double GhiWm2,
    double DniWm2,
    double DhiWm2,
    double? CloudCoverPct,
    double TemperatureC,
    double? WindSpeedMs,
    [property: JsonIgnore] double? PrecipitationMm = null);

internal sealed record MlPredictionResponse(string ModelVersion, DateTimeOffset GeneratedAt, IReadOnlyList<MlPredictedHour> Predictions);

// Timestamp: Start of the hour, UTC.
internal sealed record MlPredictedHour(DateTimeOffset Timestamp, double ExpectedPowerW, double ExpectedEnergyWh);

// RatedPowerW: Nominal power, base of the 5 % floor of the expected power.
// AcLimitW: Inverter AC limit; null is omitted and the expected power is then not clipped.
internal sealed record MlDetectionRequest(Guid InstallationId, double RatedPowerW, double? AcLimitW, IReadOnlyList<MlDetectionPoint> Points);

// Timestamp: END of the hour, UTC (unlike predictions and weather).
// ActualPowerW: Mean AC power in the hour. Required by the service even when null, which means no data (an outage, not underproduction).
// ExpectedPowerW: Predicted mean AC power in the hour; required like ActualPowerW.
// GhiWm2: Irradiance of the hour; hours below the minimum are excluded by the rule of ADR #194.
// CloudCoverPct: Heavy cloud lowers the sensitivity of the rule.
// SampleCoverage: Share of the telemetry samples received, 0 to 1.
internal sealed record MlDetectionPoint(
    DateTimeOffset Timestamp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? ActualPowerW,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? ExpectedPowerW,
    double? GhiWm2,
    double? CloudCoverPct,
    double SampleCoverage);

internal sealed record MlDetectionResponse(IReadOnlyList<MlAlarm> Alarms);

// AlarmId: UUIDv5 of the installation and the start: stable across repeated calls over overlapping windows.
// Start: End label of the first underproducing hour.
// End: Null while the alarm is ongoing.
internal sealed record MlAlarm(
    Guid AlarmId,
    DateTimeOffset Start,
    DateTimeOffset? End,
    DateTimeOffset DetectedAt,
    DateTimeOffset LastUnderproductionAt,
    bool Ongoing,
    UnderproductionSeverity Severity,
    ServiceTicketPriority TicketPriority,
    double MedianRatio,
    double MinRatio,
    int UnderproducingHours,
    int ValidHours,
    double DurationHours,
    double ExpectedKwh,
    double ActualKwh,
    double EstimatedLostKwh,
    string ReasonCode,
    string Reason,
    IReadOnlyList<MlEvidenceHour> Evidence);

// Timestamp: END of the hour, UTC.
internal sealed record MlEvidenceHour(DateTimeOffset Timestamp, double ActualPowerW, double ExpectedPowerW, double Ratio);

// LocalDate: Local day of the features. The service derives the season from it.
internal sealed record MlRiskRequest(Guid InstallationId, DateOnly LocalDate, MlDailyFeatures Features);

// Features of one local day, defined by daily_features in ml/src/solarops_ml/maintenance/dataset.py and described in the
// OpenAPI of the service. The rolling ones are required even when null (too short history).
internal sealed record MlDailyFeatures(
    double RDay,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RMed7,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RMin7,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RMed30,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RSlope14,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RSlope30,
    double Under95Share,
    double Under85Share,
    double RHourMin,
    int RHourMinLocalH,
    double WorstWindowRatio,
    int ZeroHours,
    double HotRatio,
    int HotHours,
    double CellTempMaxC,
    int DaysSinceRain,
    double Rain7DMm,
    double GhiKwhM2,
    int ValidHours,
    double Kwp,
    int AgeYears);

// Probabilities: By class name of the service: none, soiling, shading, string_outage, derating, inverter_fault.
// Risk: 1 - P(none).
// LikelyCause: Class name of the most probable fault; null when the risk is below the threshold.
internal sealed record MlRiskResponse(
    string ModelVersion,
    IReadOnlyDictionary<string, double> Probabilities,
    double Risk,
    double RiskThreshold,
    string? LikelyCause);
