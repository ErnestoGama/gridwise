using GridWise.Api.Tariffs;

namespace GridWise.Api.Costs;

/// <summary>One stored reading as the calculator needs it.</summary>
public sealed record CostReading(Guid MeterId, DateTimeOffset ReadingStart, decimal EnergyKwh);

/// <summary>Energy and exact cost of one tariff period (periods with the same tariff, name and price are merged).</summary>
public sealed record PeriodCost(
    Guid TariffId, string TariffName, string Period, decimal RatePerKwh, decimal EnergyKwh, decimal ExactCost, int Readings);

/// <summary>Energy and exact cost of one building-local day; unpriced energy had no tariff in force.</summary>
public sealed record DayCost(DateOnly Date, decimal EnergyKwh, decimal ExactCost, decimal UnpricedEnergyKwh, int Readings);

public sealed record MeterCost(Guid MeterId, decimal EnergyKwh, decimal ExactCost, decimal UnpricedEnergyKwh, int Readings);

/// <summary>
/// Result of <see cref="CostCalculator.Calculate"/>. Costs are exact (energy ×
/// price, nine decimals at most); round them with <see cref="CostRounding"/>
/// only for display.
/// </summary>
public sealed record CostBreakdown(
    string? Currency,
    decimal EnergyKwh,
    decimal UnpricedEnergyKwh,
    decimal ExactCost,
    int Readings,
    int UnpricedReadings,
    IReadOnlyList<PeriodCost> Periods,
    IReadOnlyList<DayCost> Days,
    IReadOnlyList<MeterCost> Meters);

/// <summary>
/// Prices readings with a building's dated tariff assignments. Each reading is
/// priced by the period at its start on the building's wall clock (ADR 0004):
/// the local date picks the assignment, the local day and time the period.
/// Readings before the first assignment are counted as unpriced, never as free.
/// </summary>
public static class CostCalculator
{
    /// <param name="assignments">The building's assignments with <c>Tariff.Periods</c> loaded; all in one currency.</param>
    /// <param name="from">First local date of the report.</param>
    /// <param name="to">Last local date of the report (inclusive). Readings on other local dates are ignored.</param>
    public static CostBreakdown Calculate(
        IEnumerable<CostReading> readings,
        IReadOnlyList<BuildingTariff> assignments,
        TimeZoneInfo zone,
        DateOnly from,
        DateOnly to)
    {
        if (to < from)
        {
            throw new ArgumentException("The last date must not be before the first.", nameof(to));
        }
        var currencies = assignments.Select(a => a.Tariff.Currency).Distinct(StringComparer.Ordinal).ToList();
        if (currencies.Count > 1)
        {
            throw new ArgumentException("A building's tariffs must share one currency.", nameof(assignments));
        }

        var ordered = assignments.OrderBy(a => a.EffectiveFrom).ToList();
        var days = new SortedDictionary<DateOnly, DayTotals>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            days[day] = new DayTotals();
        }
        var periods = new Dictionary<(Guid TariffId, string Name, decimal Rate), PeriodTotals>();
        var meters = new SortedDictionary<Guid, MeterTotals>();
        decimal energy = 0, unpricedEnergy = 0, cost = 0;
        int count = 0, unpricedCount = 0;

        foreach (var reading in readings)
        {
            var local = TimeZoneInfo.ConvertTime(reading.ReadingStart, zone).DateTime;
            var date = DateOnly.FromDateTime(local);
            if (!days.TryGetValue(date, out var dayTotals))
            {
                continue;
            }
            if (!meters.TryGetValue(reading.MeterId, out var meterTotals))
            {
                meters[reading.MeterId] = meterTotals = new MeterTotals();
            }

            var kwh = reading.EnergyKwh;
            count++;
            energy += kwh;
            dayTotals.Energy += kwh;
            dayTotals.Readings++;
            meterTotals.Energy += kwh;
            meterTotals.Readings++;

            var assignment = InForce(ordered, date);
            if (assignment is null)
            {
                unpricedCount++;
                unpricedEnergy += kwh;
                dayTotals.Unpriced += kwh;
                meterTotals.Unpriced += kwh;
                continue;
            }

            var period = TariffSchedule.PeriodAt(assignment.Tariff.Periods, local);
            var amount = kwh * period.RatePerKwh;
            cost += amount;
            dayTotals.Cost += amount;
            meterTotals.Cost += amount;

            var key = (assignment.TariffId, period.Name, period.RatePerKwh);
            if (!periods.TryGetValue(key, out var periodTotals))
            {
                periods[key] = periodTotals = new PeriodTotals(assignment.Tariff.Name, assignment.EffectiveFrom, FirstPosition(assignment, period));
            }
            periodTotals.Energy += kwh;
            periodTotals.Cost += amount;
            periodTotals.Readings++;
        }

        return new CostBreakdown(
            currencies.SingleOrDefault(),
            energy,
            unpricedEnergy,
            cost,
            count,
            unpricedCount,
            periods
                .OrderBy(p => p.Value.EffectiveFrom).ThenBy(p => p.Value.FirstPosition)
                .Select(p => new PeriodCost(p.Key.TariffId, p.Value.TariffName, p.Key.Name, p.Key.Rate, p.Value.Energy, p.Value.Cost, p.Value.Readings))
                .ToList(),
            days.Select(d => new DayCost(d.Key, d.Value.Energy, d.Value.Cost, d.Value.Unpriced, d.Value.Readings)).ToList(),
            meters.Select(m => new MeterCost(m.Key, m.Value.Energy, m.Value.Cost, m.Value.Unpriced, m.Value.Readings)).ToList());
    }

    /// <summary>Latest assignment starting on or before <paramref name="date"/>; <paramref name="ordered"/> is sorted by date.</summary>
    private static BuildingTariff? InForce(List<BuildingTariff> ordered, DateOnly date)
    {
        BuildingTariff? found = null;
        foreach (var assignment in ordered)
        {
            if (assignment.EffectiveFrom > date)
            {
                break;
            }
            found = assignment;
        }
        return found;
    }

    /// <summary>Lists merged periods in the order the tariff first defines them (e.g. valley, shoulder, peak).</summary>
    private static int FirstPosition(BuildingTariff assignment, TariffPeriod period) =>
        assignment.Tariff.Periods
            .Where(p => p.Name == period.Name && p.RatePerKwh == period.RatePerKwh)
            .Min(p => p.Position);

    private sealed class DayTotals
    {
        public decimal Energy;
        public decimal Cost;
        public decimal Unpriced;
        public int Readings;
    }

    private sealed class MeterTotals
    {
        public decimal Energy;
        public decimal Cost;
        public decimal Unpriced;
        public int Readings;
    }

    private sealed class PeriodTotals(string tariffName, DateOnly effectiveFrom, int firstPosition)
    {
        public string TariffName { get; } = tariffName;
        public DateOnly EffectiveFrom { get; } = effectiveFrom;
        public int FirstPosition { get; } = firstPosition;
        public decimal Energy;
        public decimal Cost;
        public int Readings;
    }
}

/// <summary>Rounds exact costs to the currency's minor unit for display.</summary>
public static class CostRounding
{
    /// <summary>
    /// Half away from zero, the usual commercial rounding (0.125 EUR → 0.13).
    /// Totals are rounded from the exact sum, not summed from rounded lines.
    /// </summary>
    public static decimal ToMinorUnits(decimal exact, string currency) =>
        decimal.Round(exact, TariffRules.Currencies[currency], MidpointRounding.AwayFromZero);
}

/// <summary>Converts building-local dates to the UTC instants that bound them.</summary>
public static class LocalDays
{
    /// <summary>
    /// The first instant of a local date. When midnight is skipped by a DST
    /// change (e.g. America/Santiago in September) the day starts at the first
    /// local time that exists; when midnight happens twice, at the first one.
    /// </summary>
    public static DateTimeOffset StartOf(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(TariffRules.SlotMinutes);
        }
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
