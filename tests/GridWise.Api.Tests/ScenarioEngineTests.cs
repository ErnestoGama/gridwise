using GridWise.Api.Costs;
using GridWise.Api.Scenarios;
using GridWise.Api.Tariffs;

namespace GridWise.Api.Tests;

public sealed class ScenarioEngineTests
{
    private static readonly TimeZoneInfo Madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
    private static readonly Guid Meter = Guid.Parse("0193a7c0-0000-7000-8000-000000000001");
    private const int Monday = 0b000_0001;
    private const int Sunday = 0b100_0000;

    private static CostReading Reading(string utc, decimal kwh) =>
        new(Meter, DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture), kwh);

    private static ChangeSpec Shift(int days, int start, int end, int percent, int shift) =>
        new(ScenarioRules.ShiftLoad, days, start, end, percent, shift);

    private static ChangeSpec Reduce(int days, int start, int end, int percent) =>
        new(ScenarioRules.ReduceLoad, days, start, end, percent, null);

    [Fact]
    public void Shifting_moves_the_exact_share_to_the_later_wall_clock_time_and_keeps_total_energy()
    {
        // Monday 2026-07-06 10:00 CEST, 1.003 kWh; 33 % moves 12 hours later.
        var result = ScenarioEngine.Apply([Reading("2026-07-06T08:00:00Z", 1.003m)], [Shift(Monday, 600, 720, 33, 720)], Madrid);

        Assert.Equal(2, result.Readings.Count);
        Assert.Equal(0.67201m, result.Readings[0].EnergyKwh);
        Assert.Equal(DateTimeOffset.Parse("2026-07-06T08:00:00Z"), result.Readings[0].ReadingStart);
        Assert.Equal(0.33099m, result.Readings[1].EnergyKwh);
        Assert.Equal(DateTimeOffset.Parse("2026-07-06T20:00:00Z"), result.Readings[1].ReadingStart);
        Assert.Equal(1.003m, result.Readings.Sum(r => r.EnergyKwh));

        var effect = Assert.Single(result.Effects);
        Assert.Equal((1, 1.003m, 0.33099m, 0m), (effect.Readings, effect.MatchedKwh, effect.MovedKwh, effect.RemovedKwh));
    }

    [Fact]
    public void Reducing_removes_the_share_and_readings_outside_the_window_are_untouched()
    {
        var readings = new[]
        {
            Reading("2026-07-05T10:00:00Z", 2m), // Sunday 12:00: matches
            Reading("2026-07-05T21:45:00Z", 2m), // Sunday 23:45: matches (window ends at 24:00)
            Reading("2026-07-05T22:00:00Z", 2m), // Monday 00:00: other day
            Reading("2026-07-05T05:45:00Z", 2m), // Sunday 07:45: before the window
        };
        var result = ScenarioEngine.Apply(readings, [Reduce(Sunday, 480, 1440, 25)], Madrid);

        Assert.Equal([1.5m, 1.5m, 2m, 2m], result.Readings.Select(r => r.EnergyKwh));
        Assert.Equal(readings.Select(r => r.ReadingStart), result.Readings.Select(r => r.ReadingStart));
        var effect = Assert.Single(result.Effects);
        Assert.Equal((2, 4m, 0m, 1m), (effect.Readings, effect.MatchedKwh, effect.MovedKwh, effect.RemovedKwh));
    }

    [Fact]
    public void The_window_end_is_exclusive()
    {
        // Monday 12:00 CEST is the end of a 10:00–12:00 window.
        var result = ScenarioEngine.Apply([Reading("2026-07-06T10:00:00Z", 1m)], [Reduce(Monday, 600, 720, 100)], Madrid);

        Assert.Equal(1m, Assert.Single(result.Readings).EnergyKwh);
        Assert.Equal(0, result.Effects[0].Readings);
    }

    [Fact]
    public void A_shift_into_the_skipped_spring_hour_starts_at_the_first_time_that_exists()
    {
        // Sunday 2026-03-29 01:00 CET (00:00Z); 02:00–03:00 does not exist in Madrid that night.
        var result = ScenarioEngine.Apply([Reading("2026-03-29T00:00:00Z", 1m)], [Shift(Sunday, 60, 120, 100, 60)], Madrid);

        Assert.Equal(DateTimeOffset.Parse("2026-03-29T01:00:00Z"), result.Readings[1].ReadingStart); // 03:00 CEST
        Assert.Equal(1m, result.Readings[1].EnergyKwh);
    }

    [Fact]
    public void A_shift_into_the_repeated_autumn_hour_uses_its_first_occurrence()
    {
        // Sunday 2026-10-25 01:30 CEST (23:30Z the day before); 02:30 happens twice.
        var result = ScenarioEngine.Apply([Reading("2026-10-24T23:30:00Z", 1m)], [Shift(Sunday, 90, 120, 100, 60)], Madrid);

        Assert.Equal(DateTimeOffset.Parse("2026-10-25T00:30:00Z"), result.Readings[1].ReadingStart); // 02:30 CEST
    }

    [Fact]
    public void Shifted_energy_is_priced_at_its_new_time()
    {
        var tariff = new Tariff { Name = "ToU", Currency = "EUR" };
        tariff.Periods.Add(new TariffPeriod { Name = "day", DaysMask = TariffDays.AllDays, StartMinute = 0, EndMinute = 1200, RatePerKwh = 0.3m });
        tariff.Periods.Add(new TariffPeriod { Name = "night", Position = 1, DaysMask = TariffDays.AllDays, StartMinute = 1200, EndMinute = 1440, RatePerKwh = 0.1m });
        var assignments = new[] { new BuildingTariff { Tariff = tariff, TariffId = tariff.Id, EffectiveFrom = new DateOnly(2026, 1, 1) } };
        var readings = new[] { Reading("2026-07-06T10:00:00Z", 10m) }; // 12:00 CEST, day rate

        var applied = ScenarioEngine.Apply(readings, [Shift(Monday, 720, 780, 40, 540)], Madrid); // 40 % to 21:00
        var day = new DateOnly(2026, 7, 6);
        var baseline = CostCalculator.Calculate(readings, assignments, Madrid, day, day);
        var scenario = CostCalculator.Calculate(applied.Readings, assignments, Madrid, day, day);

        Assert.Equal(3.0m, baseline.ExactCost);
        Assert.Equal(6 * 0.3m + 4 * 0.1m, scenario.ExactCost);
        Assert.Equal(baseline.EnergyKwh, scenario.EnergyKwh);

        var periods = ScenarioComparison.Periods(baseline, scenario);
        Assert.Equal(["day", "night"], periods.Select(p => p.Period));
        Assert.Equal([(10m, 6m), (0m, 4m)], periods.Select(p => (p.BaselineEnergyKwh, p.ScenarioEnergyKwh)));
    }

    [Theory]
    [InlineData(ScenarioRules.ShiftLoad, 600, 720, 50, 0, "shiftMinutes")]
    [InlineData(ScenarioRules.ShiftLoad, 600, 720, 50, 10, "shiftMinutes")]
    [InlineData(ScenarioRules.ShiftLoad, 600, 720, 50, 735, "shiftMinutes")]
    [InlineData(ScenarioRules.ShiftLoad, 60, 120, 50, -75, "shiftMinutes")]
    [InlineData(ScenarioRules.ReduceLoad, 600, 720, 50, 60, "shiftMinutes")]
    [InlineData(ScenarioRules.ReduceLoad, 720, 600, 50, null, "end")]
    [InlineData(ScenarioRules.ReduceLoad, 600, 720, 0, null, "percent")]
    [InlineData(ScenarioRules.ReduceLoad, 600, 720, 101, null, "percent")]
    [InlineData("pause_load", 600, 720, 50, null, "kind")]
    public void Change_rules_name_the_failing_field(string kind, int start, int end, int percent, int? shift, string field)
    {
        var problems = ScenarioRules.ChangeProblems(new ChangeSpec(kind, Monday, start, end, percent, shift));

        Assert.Equal([field], problems.Keys);
    }

    [Fact]
    public void Shifts_may_reach_exactly_midnight_at_either_end_of_the_day()
    {
        Assert.Empty(ScenarioRules.ChangeProblems(Shift(Monday, 600, 720, 50, 720)));
        Assert.Empty(ScenarioRules.ChangeProblems(Shift(Monday, 60, 120, 50, -60)));
    }

    [Fact]
    public void Windows_overlap_only_when_they_share_a_day_and_a_quarter_hour()
    {
        ChangeSpec[] changes =
        [
            Reduce(Monday, 600, 720, 10),
            Reduce(Monday, 720, 780, 10),          // touches the first: no overlap
            Reduce(Sunday, 600, 720, 10),          // same times, other day
            Reduce(Monday | Sunday, 765, 795, 10), // overlaps the second on Monday only
        ];

        Assert.Equal([(1, 3)], ScenarioRules.Overlaps(changes));
    }

    [Fact]
    public void The_digest_covers_the_period_and_the_changes_in_order()
    {
        var from = new DateOnly(2026, 7, 6);
        var to = new DateOnly(2026, 7, 12);
        ChangeSpec[] changes = [Reduce(Monday, 600, 720, 10), Shift(Sunday, 600, 720, 50, 60)];

        var digest = ScenarioRules.Digest(from, to, changes);

        Assert.Matches("^[0-9a-f]{64}$", digest);
        Assert.Equal(digest, ScenarioRules.Digest(from, to, [.. changes]));
        Assert.NotEqual(digest, ScenarioRules.Digest(from, to, [changes[1], changes[0]]));
        Assert.NotEqual(digest, ScenarioRules.Digest(from, to.AddDays(1), changes));
        Assert.NotEqual(digest, ScenarioRules.Digest(from, to, [changes[0], changes[1] with { Percent = 51 }]));
    }
}
