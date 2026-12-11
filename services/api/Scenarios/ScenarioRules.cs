using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GridWise.Api.Tariffs;

namespace GridWise.Api.Scenarios;

/// <summary>A validated schedule change, before it is stored.</summary>
public sealed record ChangeSpec(string Kind, int DaysMask, int StartMinute, int EndMinute, int Percent, int? ShiftMinutes)
{
    public static ChangeSpec From(ScenarioChange change) =>
        new(change.Kind, change.DaysMask, change.StartMinute, change.EndMinute, change.Percent, change.ShiftMinutes);
}

/// <summary>Rules shared by the API and the database checks.</summary>
public static class ScenarioRules
{
    public const string ShiftLoad = "shift_load";
    public const string ReduceLoad = "reduce_load";

    public const int NameMaxLength = 120;
    public const int NoteMaxLength = 500;
    public const int MaxChanges = 10;

    /// <summary>Same limit as a cost report: a quarter of readings is still priced in memory.</summary>
    public const int MaxDays = 92;

    /// <summary>Tag of the digest format, part of the hashed text.</summary>
    public const string DigestFormat = "gridwise-scenario-v1";

    /// <summary>Same list as <c>ck_scenario_changes_kind</c>.</summary>
    public static readonly IReadOnlyList<string> Kinds = [ShiftLoad, ReduceLoad];

    /// <summary>
    /// Shape of a change: windows on quarter hours inside one day, a shift
    /// only for <c>shift_load</c>, a non-zero quarter-hour shift that keeps
    /// the whole window inside the same day. Same rules as
    /// <see cref="ChangeProblems"/>.
    /// </summary>
    public const string ChangeShapeCheck =
        "(kind = 'shift_load' AND shift_minutes IS NOT NULL AND shift_minutes <> 0 AND shift_minutes % 15 = 0 "
        + "AND start_minute + shift_minutes >= 0 AND end_minute + shift_minutes <= 1440) OR "
        + "(kind = 'reduce_load' AND shift_minutes IS NULL)";

    /// <summary>
    /// Problems with one change, keyed by request field (<c>kind</c>,
    /// <c>days</c>, <c>start</c>, <c>end</c>, <c>percent</c>,
    /// <c>shiftMinutes</c>); empty when it can be stored.
    /// </summary>
    public static Dictionary<string, string> ChangeProblems(ChangeSpec change)
    {
        var problems = new Dictionary<string, string>();
        if (!Kinds.Contains(change.Kind))
        {
            problems["kind"] = $"Kind must be one of: {string.Join(", ", Kinds)}.";
        }
        if (change.DaysMask is < 1 or > TariffDays.AllDays)
        {
            problems["days"] = "Days must list at least one of mon, tue, wed, thu, fri, sat, sun, each once.";
        }
        if (change.EndMinute <= change.StartMinute)
        {
            problems["end"] = "End must be after start.";
        }
        if (change.Percent is < 1 or > 100)
        {
            problems["percent"] = "Percent must be a whole number from 1 to 100.";
        }
        if (change.Kind == ShiftLoad)
        {
            if (change.ShiftMinutes is not { } shift || shift == 0 || shift % TariffRules.SlotMinutes != 0)
            {
                problems["shiftMinutes"] = "Shift minutes must be a non-zero multiple of 15 (negative moves load earlier).";
            }
            else if (change.StartMinute + shift < 0 || change.EndMinute + shift > TariffRules.MinutesPerDay)
            {
                problems["shiftMinutes"] = "The shifted window must stay within the same day (00:00–24:00).";
            }
        }
        else if (change.Kind == ReduceLoad && change.ShiftMinutes is not null)
        {
            problems["shiftMinutes"] = "Shift minutes only apply to shift_load.";
        }
        return problems;
    }

    /// <summary>
    /// Index pairs of changes whose windows share a day and a quarter hour.
    /// Overlaps are refused so each reading is touched by one change at most
    /// and the order of the changes never matters.
    /// </summary>
    public static IEnumerable<(int First, int Second)> Overlaps(IReadOnlyList<ChangeSpec> changes)
    {
        for (var i = 0; i < changes.Count; i++)
        {
            for (var j = i + 1; j < changes.Count; j++)
            {
                var (a, b) = (changes[i], changes[j]);
                if ((a.DaysMask & b.DaysMask) != 0 && a.StartMinute < b.EndMinute && b.StartMinute < a.EndMinute)
                {
                    yield return (i, j);
                }
            }
        }
    }

    /// <summary>
    /// SHA-256 over a canonical text of the period and the changes in order.
    /// Names and notes are not part of it: two versions with the same digest
    /// re-price readings in exactly the same way.
    /// </summary>
    public static string Digest(DateOnly from, DateOnly to, IReadOnlyList<ChangeSpec> changes)
    {
        var text = new StringBuilder()
            .Append(DigestFormat).Append('\n')
            .Append("from=").Append(from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n')
            .Append("to=").Append(to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
        foreach (var c in changes)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{c.Kind}|{c.DaysMask}|{c.StartMinute}|{c.EndMinute}|{c.Percent}|{c.ShiftMinutes?.ToString(CultureInfo.InvariantCulture) ?? "-"}\n");
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
