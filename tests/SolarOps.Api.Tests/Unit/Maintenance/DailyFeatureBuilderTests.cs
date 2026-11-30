using System.Runtime.CompilerServices;
using System.Text.Json;
using SolarOps.Api.Features.Maintenance;
using SolarOps.Api.Features.MlIntegration;
using SolarOps.Api.Infrastructure.Errors;

namespace SolarOps.Api.Tests.Unit.Maintenance;

public sealed class DailyFeatureBuilderTests
{
    private static readonly TimeZoneInfo Bratislava = TimeZoneInfo.FindSystemTimeZoneById("Europe/Bratislava");
    private static readonly DateOnly Day = new(2026, 6, 21);
    private static readonly Dictionary<DateOnly, double> NoRain = [];

    /// <summary>
    /// The model was trained on <c>daily_features</c> in Python; <c>ml/tests/test_feature_parity.py</c> writes the fixture and
    /// checks the same file. The comparison goes through the JSON of the client, so it covers the names on the wire as well.
    /// </summary>
    [Fact]
    public void Build_MatchesTheFeaturesTheModelWasTrainedOn()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(FixturePath()));
        var root = fixture.RootElement;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(root.GetProperty("timeZone").GetString()!);
        var hours = root.GetProperty("hours").EnumerateArray()
            .Select(h => new FeatureHour(
                h.GetProperty("hourStart").GetDateTimeOffset(),
                h.GetProperty("actualPowerW") is { ValueKind: JsonValueKind.Number } actual ? actual.GetDouble() : null,
                h.GetProperty("expectedPowerW").GetDouble(),
                h.GetProperty("ghiWm2").GetDouble(),
                h.GetProperty("temperatureC").GetDouble()))
            .ToList();
        var rain = root.GetProperty("rain").EnumerateObject().ToDictionary(p => DateOnly.Parse(p.Name), p => p.Value.GetDouble());
        var cases = root.GetProperty("cases").EnumerateArray().ToList();

        Assert.NotEmpty(cases);
        foreach (var expected in cases)
        {
            var day = DateOnly.Parse(expected.GetProperty("localDate").GetString()!);

            var features = DailyFeatureBuilder.Build(
                day, hours, rain, root.GetProperty("ratedPowerW").GetDouble(), root.GetProperty("installedYear").GetInt32(), zone);

            var actual = JsonSerializer.SerializeToElement(features, MlServiceClient.Json);
            var expectedFeatures = expected.GetProperty("features").EnumerateObject().ToList();
            Assert.Equal(
                expectedFeatures.Select(p => p.Name).Order(StringComparer.Ordinal),
                actual.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            foreach (var property in expectedFeatures)
            {
                var value = actual.GetProperty(property.Name);
                if (property.Value.ValueKind == JsonValueKind.Null)
                {
                    Assert.True(value.ValueKind == JsonValueKind.Null, $"{day} {property.Name}: expected null, got {value}");
                    continue;
                }

                var difference = Math.Abs(property.Value.GetDouble() - value.GetDouble());
                Assert.True(difference < 1e-9, $"{day} {property.Name}: expected {property.Value}, got {value}");
            }
        }
    }

    [Theory]
    [InlineData(2026, 3, 29, 23)] // summer time starts
    [InlineData(2026, 10, 25, 25)] // summer time ends
    [InlineData(2026, 6, 21, 24)]
    public void DayBounds_FollowTheLocalCalendar(int year, int month, int day, int expectedHours)
    {
        var (start, end) = DailyFeatureBuilder.DayBounds(new DateOnly(year, month, day), Bratislava);

        Assert.Equal(TimeSpan.Zero, start.Offset);
        Assert.Equal(expectedHours, (end - start).TotalHours);
        Assert.Equal(0, TimeZoneInfo.ConvertTime(start, Bratislava).Hour);
    }

    [Fact]
    public void Build_UsesOnlyHoursOfTheLocalDay_NotLaterOnes()
    {
        var hours = SunnyDay(Day).Concat(SunnyDay(Day.AddDays(1), ratio: 0.1)).ToList();

        var features = Build(hours);

        Assert.Equal(1, features.RDay, 9);
        Assert.Equal(8, features.ValidHours);
        Assert.Equal(8, features.RHourMinLocalH); // the first hour wins a tie: 08:00 local
    }

    [Fact]
    public void Build_MissingHourBreaksTheWindowOfThreeConsecutiveHours()
    {
        // Valid hours 08-09, 11-12 and 14-15: never three in a row, so there is no window and the ratio stays 1.
        var hours = SunnyDay(Day, ratio: 0.9).Where((_, i) => i is not (2 or 5)).ToList();

        Assert.Equal(1, Build(hours).WorstWindowRatio);
    }

    [Fact]
    public void Build_RainCountsOnlyFromFiveMillimetres_AndIsUnknownAfterAYear()
    {
        var rain = new Dictionary<DateOnly, double>
        {
            [Day.AddDays(-400)] = 20,
            [Day.AddDays(-7)] = 3,
            [Day.AddDays(-6)] = 2,
            [Day.AddDays(1)] = 30, // later than the day: must not leak in
        };

        var dry = Build(SunnyDay(Day), rain);
        rain[Day.AddDays(-3)] = 5;
        var wet = Build(SunnyDay(Day), rain);

        Assert.Equal(365, dry.DaysSinceRain);
        Assert.Equal(2, dry.Rain7DMm);
        Assert.Equal(3, wet.DaysSinceRain);
        Assert.Equal(7, wet.Rain7DMm);
    }

    [Fact]
    public void Build_CommissionedLaterThanTheDay_HasAgeZero()
    {
        Assert.Equal(0, DailyFeatureBuilder.Build(Day, SunnyDay(Day), NoRain, 5000, 2027, Bratislava).AgeYears);
    }

    [Fact]
    public void Build_TooFewValidHours_IsRejected()
    {
        var hours = SunnyDay(Day).Select((h, i) => i < 3 ? h : h with { ActualPowerW = null }).ToList();

        Assert.Throws<DomainException>(() => Build(hours));
    }

    [Fact]
    public void Build_WithoutStoredTemperature_IsRejected()
    {
        // Predictions stored before #471 have no temperature.
        var hours = SunnyDay(Day).Select(h => h with { TemperatureC = null }).ToList();

        Assert.Throws<DomainException>(() => Build(hours));
    }

    private static MlDailyFeatures Build(IReadOnlyList<FeatureHour> hours, Dictionary<DateOnly, double>? rain = null) =>
        DailyFeatureBuilder.Build(Day, hours, rain ?? NoRain, 5000, 2020, Bratislava);

    /// <summary>Eight valid hours, 08:00 to 15:00 local summer time.</summary>
    private static List<FeatureHour> SunnyDay(DateOnly day, double ratio = 1) =>
        Enumerable.Range(0, 8)
            .Select(i => new FeatureHour(
                new DateTimeOffset(day.ToDateTime(new TimeOnly(6 + i, 0)), TimeSpan.Zero), 2000 * ratio, 2000, 500, 20))
            .ToList();

    private static string FixturePath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "daily-features.json");
}
