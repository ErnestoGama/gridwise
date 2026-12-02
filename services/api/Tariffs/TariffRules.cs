using System.Globalization;

namespace GridWise.Api.Tariffs;

/// <summary>Day-of-week bit mask used by <see cref="TariffPeriod.DaysMask"/>: bit 0 = Monday … bit 6 = Sunday.</summary>
public static class TariffDays
{
    public const int AllDays = 0b111_1111;

    /// <summary>API names in mask order (Monday first).</summary>
    public static readonly IReadOnlyList<string> Names = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    public static int Bit(DayOfWeek day) => 1 << (((int)day + 6) % 7);

    public static bool Includes(int mask, DayOfWeek day) => (mask & Bit(day)) != 0;

    /// <summary>Mask for API day names; null when a name is unknown, repeated or the list is empty.</summary>
    public static int? ToMask(IEnumerable<string?> names)
    {
        var mask = 0;
        foreach (var name in names)
        {
            var index = name is null ? -1 : IndexOf(name);
            if (index < 0 || (mask & (1 << index)) != 0)
            {
                return null;
            }
            mask |= 1 << index;
        }
        return mask == 0 ? null : mask;
    }

    public static IReadOnlyList<string> ToNames(int mask) =>
        Names.Where((_, i) => (mask & (1 << i)) != 0).ToArray();

    private static int IndexOf(string name)
    {
        for (var i = 0; i < Names.Count; i++)
        {
            if (Names[i] == name)
            {
                return i;
            }
        }
        return -1;
    }
}

/// <summary>A validated period from a request, before it is stored.</summary>
public sealed record PeriodSpec(string Name, int DaysMask, int StartMinute, int EndMinute, decimal RatePerKwh);

/// <summary>
/// Rules shared by the API, the seeder and the database checks. Prices are
/// exact decimals; times are building-local wall-clock times.
/// </summary>
public static class TariffRules
{
    /// <summary>Period boundaries fall on quarter hours, the coarsest common meter interval below an hour.</summary>
    public const int SlotMinutes = 15;

    public const int MinutesPerDay = 24 * 60;
    public const int RateScale = 6;
    public const decimal MaxRatePerKwh = 1000m;

    /// <summary>Supported ISO 4217 currencies and their minor-unit digits (used when costs are rounded).</summary>
    public static readonly IReadOnlyDictionary<string, int> Currencies = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["AUD"] = 2,
        ["BRL"] = 2,
        ["CAD"] = 2,
        ["CHF"] = 2,
        ["COP"] = 2,
        ["EUR"] = 2,
        ["GBP"] = 2,
        ["JPY"] = 0,
        ["MXN"] = 2,
        ["USD"] = 2,
    };

    /// <summary>Same rule as <c>ck_tariff_periods_rate</c>: 0 ≤ rate ≤ 1000 with at most six decimals.</summary>
    public static bool IsValidRate(decimal rate) =>
        rate >= 0 && rate <= MaxRatePerKwh && decimal.Round(rate, RateScale) == rate;

    /// <summary>Parses <c>HH:mm</c> on a quarter hour; <c>24:00</c> only when <paramref name="allowEndOfDay"/>.</summary>
    public static int? ParseTime(string? value, bool allowEndOfDay)
    {
        if (value is null || value.Length != 5 || value[2] != ':'
            || !int.TryParse(value.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(value.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            return null;
        }
        if (hours == 24 && minutes == 0)
        {
            return allowEndOfDay ? MinutesPerDay : null;
        }
        if (hours > 23 || minutes > 59 || minutes % SlotMinutes != 0)
        {
            return null;
        }
        return hours * 60 + minutes;
    }

    public static string FormatTime(int minute) =>
        string.Create(CultureInfo.InvariantCulture, $"{minute / 60:00}:{minute % 60:00}");

    /// <summary>
    /// Checks that the periods cover every quarter hour of the week exactly once,
    /// so every reading has one price. Returns readable problems (at most
    /// <paramref name="maxProblems"/>), empty when the schedule is complete.
    /// </summary>
    public static IReadOnlyList<string> CoverageProblems(IReadOnlyList<PeriodSpec> periods, int maxProblems = 10)
    {
        const int slotsPerDay = MinutesPerDay / SlotMinutes;
        var owner = new int[7, slotsPerDay];
        for (var d = 0; d < 7; d++)
        {
            for (var s = 0; s < slotsPerDay; s++)
            {
                owner[d, s] = -1;
            }
        }

        var problems = new List<string>();
        var overlaps = new HashSet<(int Day, int First, int Second)>();
        for (var p = 0; p < periods.Count; p++)
        {
            var period = periods[p];
            for (var d = 0; d < 7; d++)
            {
                if ((period.DaysMask & (1 << d)) == 0)
                {
                    continue;
                }
                for (var s = period.StartMinute / SlotMinutes; s < period.EndMinute / SlotMinutes; s++)
                {
                    if (owner[d, s] >= 0)
                    {
                        if (overlaps.Add((d, owner[d, s], p)))
                        {
                            problems.Add($"Periods {owner[d, s]} and {p} overlap on {DayName(d)} at {FormatTime(s * SlotMinutes)}.");
                        }
                    }
                    else
                    {
                        owner[d, s] = p;
                    }
                }
            }
        }

        for (var d = 0; d < 7; d++)
        {
            var s = 0;
            while (s < slotsPerDay)
            {
                if (owner[d, s] >= 0)
                {
                    s++;
                    continue;
                }
                var start = s;
                while (s < slotsPerDay && owner[d, s] < 0)
                {
                    s++;
                }
                problems.Add($"{DayName(d)} {FormatTime(start * SlotMinutes)}–{FormatTime(s * SlotMinutes)} has no period.");
            }
        }

        return problems.Count > maxProblems ? problems.Take(maxProblems).ToArray() : problems;
    }

    private static string DayName(int index) => CultureInfo.InvariantCulture.DateTimeFormat.GetDayName((DayOfWeek)((index + 1) % 7));
}

/// <summary>Looks up prices. Expects schedules that passed <see cref="TariffRules.CoverageProblems"/>.</summary>
public static class TariffSchedule
{
    /// <summary>The period that applies at a building-local wall-clock time.</summary>
    public static TariffPeriod PeriodAt(IEnumerable<TariffPeriod> periods, DateTime localTime)
    {
        var minute = localTime.Hour * 60 + localTime.Minute;
        return periods.FirstOrDefault(p =>
                TariffDays.Includes(p.DaysMask, localTime.DayOfWeek) && p.StartMinute <= minute && minute < p.EndMinute)
            ?? throw new InvalidOperationException("The tariff has no period for this time; schedules must cover the whole week.");
    }

    /// <summary>
    /// The period for an instant, read on the building's wall clock. During a
    /// DST change the local time is what the building's clocks showed, so the
    /// repeated autumn hour is priced twice and the skipped spring hour never.
    /// </summary>
    public static TariffPeriod PeriodAt(IEnumerable<TariffPeriod> periods, DateTimeOffset instant, TimeZoneInfo zone) =>
        PeriodAt(periods, TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>The assignment in force on a local date: the latest one starting on or before it.</summary>
    public static BuildingTariff? AssignmentOn(IEnumerable<BuildingTariff> assignments, DateOnly localDate) =>
        assignments.Where(a => a.EffectiveFrom <= localDate).MaxBy(a => a.EffectiveFrom);
}
