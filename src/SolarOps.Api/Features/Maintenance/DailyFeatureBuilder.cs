using SolarOps.Api.Features.MlIntegration;
using SolarOps.Api.Infrastructure.Errors;

namespace SolarOps.Api.Features.Maintenance;

/// <summary>One predicted hour with what was measured in it; <see cref="ActualPowerW"/> is null without (enough) telemetry.</summary>
internal sealed record FeatureHour(
    DateTimeOffset HourStart,
    double? ActualPowerW,
    double ExpectedPowerW,
    double? GhiWm2,
    double? TemperatureC);

/// <summary>
/// Features of one local day for the fault risk model. They must equal <c>daily_features</c> in
/// <c>ml/src/solarops_ml/maintenance/dataset.py</c>, which the model was trained on; a shared fixture tests both.
/// <c>r</c> is the actual / expected power. Only data up to the end of the day are used.
/// </summary>
internal static class DailyFeatureBuilder
{
    /// <summary>Days of hours the features look at, the day itself included.</summary>
    public const int HistoryDays = 30;

    /// <summary>Days since rain are capped here; the same value means that the last rain is not known.</summary>
    public const int MaxDaysSinceRain = 365;

    /// <summary>Days with fewer valid hours are not in the training data.</summary>
    public const int MinValidHours = 4;

    private const double MinGhiWm2 = 50;
    private const double MinExpectedFraction = 0.05;
    private const double ZeroPowerFraction = 0.01;
    private const double HotCellC = 65;
    private const double RainResetMm = 5;

    /// <summary>NOCT model: rise of the cell temperature per W/m². The plane irradiance is not stored, GHI stands for it.</summary>
    private const double NoctRise = 25.0 / 800;

    /// <summary>UTC start (inclusive) and end (exclusive) of a local day.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) DayBounds(DateOnly day, TimeZoneInfo zone) =>
        (Midnight(day, zone), Midnight(day.AddDays(1), zone));

    public static DateOnly LocalDay(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>Throws a <see cref="DomainException"/> when the day cannot be evaluated.</summary>
    /// <param name="day">The evaluated local day.</param>
    /// <param name="hours">Predicted hours of the last <see cref="HistoryDays"/> days; others are ignored.</param>
    /// <param name="rainMm">Precipitation per local day; a missing day is dry or not known.</param>
    /// <param name="ratedPowerW">DC power of the plant.</param>
    /// <param name="installedYear">Year of commissioning.</param>
    /// <param name="zone">Time zone of the local day.</param>
    public static MlDailyFeatures Build(
        DateOnly day,
        IEnumerable<FeatureHour> hours,
        IReadOnlyDictionary<DateOnly, double> rainMm,
        double ratedPowerW,
        int installedYear,
        TimeZoneInfo zone)
    {
        var byDay = hours.ToLookup(h => LocalDay(h.HourStart, zone));
        var today = byDay[day].OrderBy(h => h.HourStart).ToList();
        var valid = today.Where(h => IsValid(h, ratedPowerW)).ToList();
        if (valid.Count < MinValidHours)
        {
            throw new DomainException($"The day {day:yyyy-MM-dd} has only {valid.Count} valid hours, at least {MinValidHours} are needed.");
        }

        var cellTemperatures = today.Select(CellTemperature).OfType<double>().ToList();
        if (cellTemperatures.Count == 0)
        {
            throw new DomainException($"The day {day:yyyy-MM-dd} has no stored temperature.");
        }

        // Oldest first, the evaluated day last; null = a day without valid hours.
        var ratios = Enumerable.Range(0, HistoryDays)
            .Select(i => DailyRatio(byDay[day.AddDays(i - HistoryDays + 1)].Where(h => IsValid(h, ratedPowerW)).ToList()))
            .ToList();
        var ratio = ratios[^1]!.Value;
        var lowest = valid.MinBy(Ratio)!; // the first one on ties

        return new MlDailyFeatures(
            RDay: ratio,
            RMed7: Median(ratios.TakeLast(7), minimum: 3),
            RMin7: Known(ratios.TakeLast(7), minimum: 3)?.Min(),
            RMed30: Median(ratios, minimum: 7),
            RSlope14: Slope(ratios.TakeLast(14)),
            RSlope30: Slope(ratios),
            Under95Share: (double)valid.Count(h => Ratio(h) < 0.95) / valid.Count,
            Under85Share: (double)valid.Count(h => Ratio(h) < 0.85) / valid.Count,
            RHourMin: Ratio(lowest),
            RHourMinLocalH: TimeZoneInfo.ConvertTime(lowest.HourStart, zone).Hour,
            WorstWindowRatio: WorstWindow(valid) is { } worst && ratio > 0 ? worst / ratio : 1,
            ZeroHours: today.Count(h => h.GhiWm2 > MinGhiWm2 && h.ActualPowerW < ZeroPowerFraction * ratedPowerW),
            HotRatio: HotRatio(valid),
            HotHours: valid.Count(IsHot),
            CellTempMaxC: cellTemperatures.Max(),
            DaysSinceRain: DaysSinceRain(day, rainMm),
            Rain7DMm: Enumerable.Range(0, 7).Sum(i => rainMm.GetValueOrDefault(day.AddDays(-i))),
            GhiKwhM2: today.Sum(h => Math.Max(h.GhiWm2 ?? 0, 0)) / 1000,
            ValidHours: valid.Count,
            Kwp: ratedPowerW / 1000,
            AgeYears: Math.Max(0, day.Year - installedYear));
    }

    private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);

    /// <summary>Rules 1 to 3 of ADR #194: enough light, enough expected power and known actual power.</summary>
    private static bool IsValid(FeatureHour hour, double ratedPowerW) =>
        hour.GhiWm2 > MinGhiWm2 && hour.ExpectedPowerW >= MinExpectedFraction * ratedPowerW && hour.ActualPowerW is not null;

    private static double Ratio(FeatureHour hour) => hour.ActualPowerW!.Value / hour.ExpectedPowerW;

    private static double? CellTemperature(FeatureHour hour) => hour.TemperatureC + (hour.GhiWm2 * NoctRise);

    private static bool IsHot(FeatureHour hour) => CellTemperature(hour) > HotCellC;

    private static double? DailyRatio(IReadOnlyCollection<FeatureHour> valid) =>
        valid.Count == 0 ? null : valid.Sum(h => h.ActualPowerW!.Value) / valid.Sum(h => h.ExpectedPowerW);

    /// <summary>Lowest ratio of three consecutive valid hours; a shadow hits such a window.</summary>
    private static double? WorstWindow(List<FeatureHour> valid)
    {
        double? worst = null;
        for (var i = 2; i < valid.Count; i++)
        {
            if (valid[i].HourStart - valid[i - 2].HourStart != TimeSpan.FromHours(2))
            {
                continue;
            }

            var window = DailyRatio(valid.GetRange(i - 2, 3));
            worst = worst is null || window < worst ? window : worst;
        }

        return worst;
    }

    /// <summary>Ratio of the hot hours against the others; 1 when there are no hot or no other hours.</summary>
    private static double HotRatio(List<FeatureHour> valid)
    {
        var hot = DailyRatio(valid.Where(IsHot).ToList());
        var others = DailyRatio(valid.Where(h => !IsHot(h)).ToList());
        return hot is not null && others > 0 ? hot.Value / others.Value : 1;
    }

    private static int DaysSinceRain(DateOnly day, IReadOnlyDictionary<DateOnly, double> rainMm)
    {
        for (var days = 0; days < MaxDaysSinceRain; days++)
        {
            if (rainMm.GetValueOrDefault(day.AddDays(-days)) >= RainResetMm)
            {
                return days;
            }
        }

        return MaxDaysSinceRain;
    }

    private static List<double>? Known(IEnumerable<double?> values, int minimum)
    {
        var known = values.OfType<double>().ToList();
        return known.Count >= minimum ? known : null;
    }

    private static double? Median(IEnumerable<double?> values, int minimum)
    {
        if (Known(values, minimum) is not { } known)
        {
            return null;
        }

        known.Sort();
        var middle = known.Count / 2;
        return known.Count % 2 == 1 ? known[middle] : (known[middle - 1] + known[middle]) / 2;
    }

    /// <summary>Least squares slope per day; days without a value are left out, at least five are needed.</summary>
    private static double? Slope(IEnumerable<double?> values)
    {
        var points = values.Select((y, x) => (X: (double)x, Y: y)).Where(p => p.Y is not null).ToList();
        if (points.Count < 5)
        {
            return null;
        }

        var meanX = points.Average(p => p.X);
        var meanY = points.Average(p => p.Y!.Value);
        return points.Sum(p => (p.X - meanX) * (p.Y!.Value - meanY)) / points.Sum(p => (p.X - meanX) * (p.X - meanX));
    }
}
