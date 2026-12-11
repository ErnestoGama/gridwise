using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GridWise.Api.Explanations;

/// <summary>
/// One fact the model may cite, with a stable ID (<c>E1</c>, <c>E2</c>, …).
/// Values are invariant strings so they serialize, hash and compare the same
/// everywhere. Only measured or computed numbers go in here: no names, notes
/// or other text a person typed.
/// </summary>
public sealed record EvidenceItem(string Id, string Kind, IReadOnlyDictionary<string, string> Values);

/// <summary>A stored reading of the anomaly with the baseline slot it was compared with.</summary>
public sealed record ReadingFact(DateTimeOffset LocalStart, decimal EnergyKwh, decimal? SlotMedianKwh, decimal? SlotP90Kwh);

/// <summary>The stored facts of one alert that the evidence is built from.</summary>
public sealed record AlertFacts(
    string Kind, string Severity, DateOnly LocalDate, string TimeZone, DateTimeOffset LocalStart,
    DateTimeOffset LocalEnd, int ReadingCount, decimal ObservedKwh, decimal ExpectedKwh, decimal UpperKwh,
    int ExpectedReadings, int ComparedReadings, int UnknownReadings, int ExcludedReadings,
    IReadOnlyList<ReadingFact> Readings);

public static class EvidenceKinds
{
    public const string Anomaly = "anomaly";
    public const string Coverage = "coverage";
    public const string Reading = "reading";
}

/// <summary>
/// Turns the stored facts of an alert into numbered evidence. Deterministic:
/// the same facts always give the same items, JSON and digest.
/// </summary>
public static class EvidenceBuilder
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static IReadOnlyList<EvidenceItem> Build(AlertFacts facts)
    {
        var anomaly = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["kind"] = facts.Kind,
            ["severity"] = facts.Severity,
            ["local_date"] = facts.LocalDate.ToString("yyyy-MM-dd", Inv),
            ["time_zone"] = facts.TimeZone,
            ["local_start"] = facts.LocalStart.ToString("HH:mm", Inv),
            ["local_end"] = LocalEnd(facts.LocalDate, facts.LocalEnd),
            ["reading_count"] = facts.ReadingCount.ToString(Inv),
            ["observed_kwh"] = Kwh(facts.ObservedKwh),
            ["expected_kwh"] = Kwh(facts.ExpectedKwh),
            ["upper_kwh"] = Kwh(facts.UpperKwh),
        };
        if (facts.ExpectedKwh > 0)
        {
            anomaly["ratio_to_expected"] = Math.Round(facts.ObservedKwh / facts.ExpectedKwh, 2,
                MidpointRounding.AwayFromZero).ToString("0.##", Inv);
        }

        var shown = facts.Readings.Take(ExplanationRules.MaxReadingEvidence).ToList();
        var coverage = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["expected_readings"] = facts.ExpectedReadings.ToString(Inv),
            ["compared_readings"] = facts.ComparedReadings.ToString(Inv),
            ["unknown_readings"] = facts.UnknownReadings.ToString(Inv),
            ["excluded_readings"] = facts.ExcludedReadings.ToString(Inv),
            ["readings_in_evidence"] = shown.Count.ToString(Inv),
            ["readings_left_out"] = (facts.Readings.Count - shown.Count).ToString(Inv),
        };

        List<EvidenceItem> items =
        [
            new("E1", EvidenceKinds.Anomaly, anomaly),
            new("E2", EvidenceKinds.Coverage, coverage),
        ];
        foreach (var reading in shown)
        {
            items.Add(new($"E{items.Count + 1}", EvidenceKinds.Reading, new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["local_start"] = reading.LocalStart.ToString("HH:mm", Inv),
                ["energy_kwh"] = Kwh(reading.EnergyKwh),
                // Unknown, never zero: a slot with too few samples has no statistics.
                ["slot_median_kwh"] = reading.SlotMedianKwh is { } m ? Kwh(m) : "unknown",
                ["slot_p90_kwh"] = reading.SlotP90Kwh is { } p ? Kwh(p) : "unknown",
            }));
        }
        return items;
    }

    /// <summary>Canonical JSON: items in ID order, values with sorted keys.</summary>
    public static string ToJson(IReadOnlyList<EvidenceItem> items) =>
        JsonSerializer.Serialize(items.Select(i => new
        {
            id = i.Id,
            kind = i.Kind,
            values = new SortedDictionary<string, string>(i.Values.ToDictionary(), StringComparer.Ordinal),
        }));

    public static string Digest(string evidenceJson) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(evidenceJson)));

    public static IReadOnlyList<EvidenceItem> FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(e => new EvidenceItem(
            e.GetProperty("id").GetString()!,
            e.GetProperty("kind").GetString()!,
            new SortedDictionary<string, string>(
                e.GetProperty("values").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!),
                StringComparer.Ordinal))).ToList();
    }

    private static string Kwh(decimal value) => value.ToString("0.0##", Inv);

    // A run cut at local midnight ends at 24:00 of its own day.
    private static string LocalEnd(DateOnly localDate, DateTimeOffset localEnd) =>
        DateOnly.FromDateTime(localEnd.DateTime) > localDate ? "24:00" : localEnd.ToString("HH:mm", Inv);
}
