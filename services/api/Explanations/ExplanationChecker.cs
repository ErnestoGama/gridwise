using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GridWise.Api.Explanations;

public sealed record ExplanationPoint(string Text, IReadOnlyList<string> Evidence);

public sealed record ExplanationContent(string Summary, IReadOnlyList<ExplanationPoint> Points);

/// <summary>A reason the model output was refused; <see cref="Path"/> points into the output.</summary>
public sealed record ExplanationIssue(string Code, string Path);

public sealed record CheckResult(ExplanationContent? Content, IReadOnlyList<ExplanationIssue> Issues)
{
    public bool Accepted => Content is not null;
}

/// <summary>
/// Checks raw model output before it is stored or shown. The output must be
/// exactly <c>{"summary": string, "points": [{"text": string, "evidence":
/// [string]}]}</c>; every point cites 1–5 evidence IDs that exist; every
/// number in a point appears in the evidence that point cites, and every
/// number in the summary in evidence cited by some point. Text has no control
/// characters or links. Any issue refuses the whole output.
/// </summary>
public static partial class ExplanationChecker
{
    public static class Codes
    {
        public const string TooLong = "output_too_long";
        public const string InvalidJson = "invalid_json";
        public const string NotAnObject = "not_an_object";
        public const string UnexpectedField = "unexpected_field";
        public const string DuplicateField = "duplicate_field";
        public const string Missing = "missing";
        public const string WrongType = "wrong_type";
        public const string TextTooLong = "text_too_long";
        public const string TooManyPoints = "too_many_points";
        public const string MissingCitation = "missing_citation";
        public const string TooManyCitations = "too_many_citations";
        public const string DuplicateCitation = "duplicate_citation";
        public const string UnknownEvidence = "unknown_evidence";
        public const string UncitedNumber = "uncited_number";
        public const string InvalidText = "invalid_text";
        public const string LinkNotAllowed = "link_not_allowed";
    }

    public static CheckResult Check(string raw, IReadOnlyList<EvidenceItem> evidence)
    {
        var issues = new List<ExplanationIssue>();
        if (raw.Length > ExplanationRules.MaxOutputLength)
        {
            return Refused(new(Codes.TooLong, "$"));
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            return Refused(new(Codes.InvalidJson, "$"));
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Refused(new(Codes.NotAnObject, "$"));
            }
            CheckFields(root, "$", ["summary", "points"], issues);

            var summary = ReadText(root, "summary", "$.summary", ExplanationRules.SummaryMaxLength, issues);
            var points = ReadPoints(root, evidence, issues);

            if (summary is not null && points is not null && issues.Count == 0)
            {
                var cited = points.SelectMany(p => p.Evidence).Distinct();
                if (!NumbersAreCited(summary, cited, evidence))
                {
                    issues.Add(new(Codes.UncitedNumber, "$.summary"));
                }
            }

            return issues.Count == 0 && summary is not null && points is not null
                ? new CheckResult(new ExplanationContent(summary, points), [])
                : new CheckResult(null, issues
                    .Distinct()
                    .OrderBy(i => i.Path, StringComparer.Ordinal)
                    .ThenBy(i => i.Code, StringComparer.Ordinal)
                    .ToList());
        }
    }

    private static CheckResult Refused(ExplanationIssue issue) => new(null, [issue]);

    private static List<ExplanationPoint>? ReadPoints(
        JsonElement root, IReadOnlyList<EvidenceItem> evidence, List<ExplanationIssue> issues)
    {
        if (!root.TryGetProperty("points", out var array))
        {
            issues.Add(new(Codes.Missing, "$.points"));
            return null;
        }
        if (array.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new(Codes.WrongType, "$.points"));
            return null;
        }
        var count = array.GetArrayLength();
        if (count == 0)
        {
            issues.Add(new(Codes.Missing, "$.points"));
            return null;
        }
        if (count > ExplanationRules.MaxPoints)
        {
            issues.Add(new(Codes.TooManyPoints, "$.points"));
            return null;
        }

        var known = evidence.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var points = new List<ExplanationPoint>();
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            var path = $"$.points[{index++}]";
            if (item.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new(Codes.WrongType, path));
                continue;
            }
            CheckFields(item, path, ["text", "evidence"], issues);
            var text = ReadText(item, "text", $"{path}.text", ExplanationRules.PointMaxLength, issues);
            var ids = ReadCitations(item, $"{path}.evidence", known, issues);
            if (text is null || ids is null)
            {
                continue;
            }
            if (!NumbersAreCited(text, ids, evidence))
            {
                issues.Add(new(Codes.UncitedNumber, $"{path}.text"));
            }
            points.Add(new ExplanationPoint(text, ids));
        }
        return points;
    }

    private static List<string>? ReadCitations(
        JsonElement point, string path, HashSet<string> known, List<ExplanationIssue> issues)
    {
        if (!point.TryGetProperty("evidence", out var array) || array.ValueKind == JsonValueKind.Null)
        {
            issues.Add(new(Codes.MissingCitation, path));
            return null;
        }
        if (array.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new(Codes.WrongType, path));
            return null;
        }
        var count = array.GetArrayLength();
        if (count == 0)
        {
            issues.Add(new(Codes.MissingCitation, path));
            return null;
        }
        if (count > ExplanationRules.MaxCitationsPerPoint)
        {
            issues.Add(new(Codes.TooManyCitations, path));
            return null;
        }
        var ids = new List<string>();
        var ok = true;
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            var itemPath = $"{path}[{index++}]";
            if (item.ValueKind != JsonValueKind.String)
            {
                issues.Add(new(Codes.WrongType, itemPath));
                ok = false;
                continue;
            }
            var id = item.GetString()!;
            if (!known.Contains(id))
            {
                issues.Add(new(Codes.UnknownEvidence, itemPath));
                ok = false;
            }
            else if (ids.Contains(id))
            {
                issues.Add(new(Codes.DuplicateCitation, itemPath));
                ok = false;
            }
            else
            {
                ids.Add(id);
            }
        }
        return ok ? ids : null;
    }

    private static string? ReadText(JsonElement obj, string name, string path, int maxLength, List<ExplanationIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var value))
        {
            issues.Add(new(Codes.Missing, path));
            return null;
        }
        if (value.ValueKind != JsonValueKind.String)
        {
            issues.Add(new(Codes.WrongType, path));
            return null;
        }
        var text = value.GetString()!.Trim();
        if (text.Length == 0)
        {
            issues.Add(new(Codes.Missing, path));
            return null;
        }
        if (text.Length > maxLength)
        {
            issues.Add(new(Codes.TextTooLong, path));
            return null;
        }
        // Control and invisible format characters, and digits outside 0–9 that would slip past the number check.
        if (text.Any(c => char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format
            || (char.IsDigit(c) && !char.IsAsciiDigit(c))))
        {
            issues.Add(new(Codes.InvalidText, path));
            return null;
        }
        if (LinkPattern().IsMatch(text))
        {
            issues.Add(new(Codes.LinkNotAllowed, path));
            return null;
        }
        return text;
    }

    private static void CheckFields(JsonElement obj, string path, string[] allowed, List<ExplanationIssue> issues)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                issues.Add(new(Codes.UnexpectedField, $"{path}.{SafeName(property.Name)}"));
            }
            else if (!seen.Add(property.Name))
            {
                // JsonDocument keeps both; a reader taking the last one would see something else.
                issues.Add(new(Codes.DuplicateField, $"{path}.{property.Name}"));
            }
        }
    }

    /// <summary>
    /// True when every number in <paramref name="text"/> equals a number in
    /// one of the <paramref name="cited"/> evidence values (by value, so
    /// <c>01</c> matches <c>1</c> and <c>8.50</c> matches <c>8.5</c>), and
    /// stricter where the text says what the number is: an amount followed by
    /// <c>kWh</c> must equal a cited energy value (<c>*_kwh</c>, never an
    /// <c>unknown</c> slot), a clock time <c>HH:MM</c> must equal a cited
    /// time, and no number may be written as negative (no evidence is).
    /// Without this, the <c>00</c> of a cited <c>03:00</c> would let a point
    /// call an unknown usual level "0 kWh".
    /// </summary>
    public static bool NumbersAreCited(string text, IEnumerable<string> cited, IReadOnlyList<EvidenceItem> evidence)
    {
        var allowed = new HashSet<decimal>();
        var energy = new HashSet<decimal>();
        var times = new HashSet<string>(StringComparer.Ordinal);
        var byId = evidence.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var id in cited)
        {
            foreach (var (key, value) in byId[id].Values)
            {
                allowed.UnionWith(Numbers(value));
                if (key.EndsWith("_kwh", StringComparison.Ordinal))
                {
                    energy.UnionWith(Numbers(value));
                }
                if (ClockPattern().Match(value) is { Success: true } clock && clock.Length == value.Length)
                {
                    times.Add(Clock(clock));
                }
            }
        }
        return !NegativePattern().IsMatch(text)
            && Numbers(text).All(allowed.Contains)
            && EnergyPattern().Matches(text).All(m => energy.Contains(ParseNumber(m.Groups[1].Value)))
            && ClockPattern().Matches(text).All(m => times.Contains(Clock(m)));
    }

    public static IEnumerable<decimal> Numbers(string text) =>
        NumberPattern().Matches(text).Select(m => ParseNumber(m.Value));

    private static decimal ParseNumber(string value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)
            ? d
            : decimal.MinusOne;

    // "1:00" and "01:00" are the same time.
    private static string Clock(Match m) => $"{int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture):00}:{m.Groups[2].Value}";

    // Unexpected field names come from the model: keep them short and printable in the issue path.
    private static string SafeName(string name)
    {
        var clean = new string(name.Where(char.IsAsciiLetterOrDigit).Take(40).ToArray());
        return clean.Length == 0 ? "?" : clean;
    }

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)?")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"(?i)([0-9]+(?:\.[0-9]+)?)\s*kwh\b")]
    private static partial Regex EnergyPattern();

    [GeneratedRegex(@"(?<![0-9.:])([0-9]{1,2}):([0-9]{2})(?![0-9])")]
    private static partial Regex ClockPattern();

    // A minus sign (hyphen or U+2212) before a number that is not part of a range like 01:00-05:00.
    [GeneratedRegex(@"(?<![0-9A-Za-z])[-\u2212][0-9]")]
    private static partial Regex NegativePattern();

    [GeneratedRegex(@"(?i)\b(?:https?://|www\.|mailto:|javascript:)")]
    private static partial Regex LinkPattern();
}
