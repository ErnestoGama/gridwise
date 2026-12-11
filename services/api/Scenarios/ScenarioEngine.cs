using GridWise.Api.Costs;
using GridWise.Api.Tariffs;

namespace GridWise.Api.Scenarios;

/// <summary>What one change did to the measured readings.</summary>
/// <param name="Readings">Readings whose start fell inside the change's window.</param>
/// <param name="MatchedKwh">Their measured energy.</param>
/// <param name="MovedKwh">Energy moved to another time (<c>shift_load</c>).</param>
/// <param name="RemovedKwh">Energy taken away (<c>reduce_load</c>).</param>
public sealed record ChangeEffect(int Position, int Readings, decimal MatchedKwh, decimal MovedKwh, decimal RemovedKwh);

public sealed record ScenarioReadings(IReadOnlyList<CostReading> Readings, IReadOnlyList<ChangeEffect> Effects);

/// <summary>
/// Turns measured readings into the readings a changed schedule would have
/// produced, so <see cref="CostCalculator"/> can price both the same way.
/// <list type="bullet">
/// <item>A reading matches a change when its start, on the building's wall
/// clock, falls on one of the change's days inside <c>[start, end)</c>.
/// Changes never overlap, so at most one change matches.</item>
/// <item><c>reduce_load</c> keeps <c>100 − percent</c> % of the energy.</item>
/// <item><c>shift_load</c> keeps the rest at the reading's time and adds the
/// moved part as a reading that starts the same number of wall-clock minutes
/// later or earlier on the same local date. A moved time inside a skipped DST
/// hour starts at the first quarter hour that exists; a repeated hour uses its
/// first occurrence.</item>
/// <item>Missing readings stay missing: a scenario never invents energy for
/// intervals that were not measured.</item>
/// </list>
/// Energy is split exactly (whole percent of a decimal), so a shift keeps the
/// total energy unchanged to the last digit.
/// </summary>
public static class ScenarioEngine
{
    public static ScenarioReadings Apply(IEnumerable<CostReading> readings, IReadOnlyList<ChangeSpec> changes, TimeZoneInfo zone)
    {
        var counts = new int[changes.Count];
        var matched = new decimal[changes.Count];
        var moved = new decimal[changes.Count];
        var removed = new decimal[changes.Count];
        var result = new List<CostReading>();

        foreach (var reading in readings)
        {
            var local = TimeZoneInfo.ConvertTime(reading.ReadingStart, zone).DateTime;
            var index = Match(changes, local);
            if (index < 0)
            {
                result.Add(reading);
                continue;
            }

            var change = changes[index];
            var part = reading.EnergyKwh * change.Percent / 100m;
            counts[index]++;
            matched[index] += reading.EnergyKwh;
            result.Add(reading with { EnergyKwh = reading.EnergyKwh - part });
            if (change.Kind == ScenarioRules.ShiftLoad)
            {
                moved[index] += part;
                var target = local.AddMinutes(change.ShiftMinutes!.Value);
                result.Add(reading with { ReadingStart = ToInstant(target, zone), EnergyKwh = part });
            }
            else
            {
                removed[index] += part;
            }
        }

        var effects = Enumerable.Range(0, changes.Count)
            .Select(i => new ChangeEffect(i, counts[i], matched[i], moved[i], removed[i]))
            .ToList();
        return new ScenarioReadings(result, effects);
    }

    private static int Match(IReadOnlyList<ChangeSpec> changes, DateTime local)
    {
        var minute = local.Hour * 60 + local.Minute;
        for (var i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            if (TariffDays.Includes(c.DaysMask, local.DayOfWeek) && minute >= c.StartMinute && minute < c.EndMinute)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>The instant of a wall-clock time, resolved like <see cref="LocalDays.StartOf"/>.</summary>
    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        var date = local.Date;
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local) && local.AddMinutes(TariffRules.SlotMinutes).Date == date)
        {
            local = local.AddMinutes(TariffRules.SlotMinutes);
        }
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}

/// <summary>One tariff period priced with the measured and with the scenario readings.</summary>
public sealed record PeriodComparison(
    Guid TariffId, string TariffName, string Period, decimal RatePerKwh,
    decimal BaselineEnergyKwh, decimal ScenarioEnergyKwh, decimal BaselineExactCost, decimal ScenarioExactCost);

/// <summary>Lines up the periods of two breakdowns: the baseline's order first, then periods only the scenario uses.</summary>
public static class ScenarioComparison
{
    public static IReadOnlyList<PeriodComparison> Periods(CostBreakdown baseline, CostBreakdown scenario)
    {
        var rows = new List<PeriodComparison>();
        var scenarioByKey = scenario.Periods.ToDictionary(p => (p.TariffId, p.Period, p.RatePerKwh));
        foreach (var p in baseline.Periods)
        {
            var other = scenarioByKey.GetValueOrDefault((p.TariffId, p.Period, p.RatePerKwh));
            rows.Add(new PeriodComparison(p.TariffId, p.TariffName, p.Period, p.RatePerKwh,
                p.EnergyKwh, other?.EnergyKwh ?? 0m, p.ExactCost, other?.ExactCost ?? 0m));
        }
        var seen = baseline.Periods.Select(p => (p.TariffId, p.Period, p.RatePerKwh)).ToHashSet();
        foreach (var p in scenario.Periods.Where(p => !seen.Contains((p.TariffId, p.Period, p.RatePerKwh))))
        {
            rows.Add(new PeriodComparison(p.TariffId, p.TariffName, p.Period, p.RatePerKwh,
                0m, p.EnergyKwh, 0m, p.ExactCost));
        }
        return rows;
    }
}
