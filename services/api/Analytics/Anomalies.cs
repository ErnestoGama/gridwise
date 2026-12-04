using GridWise.Api.Identity;
using GridWise.Api.Sites;

namespace GridWise.Api.Analytics;

/// <summary>
/// One run of the anomaly rules over one meter and one local day of its
/// building, written by the worker (<c>python -m gridwise_worker anomalies</c>).
/// The readings of the day are compared with the latest baseline that ended
/// before the day started. One row per meter, local date and rule version;
/// a rerun over the same inputs (same <see cref="SourceDigest"/>) writes
/// nothing.
/// </summary>
public sealed class AnomalyEvaluation : ITimestamped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid OrganizationId { get; set; }

    public Guid MeterId { get; set; }

    /// <summary>Date on the building's wall clock.</summary>
    public DateOnly LocalDate { get; set; }

    public int RuleVersion { get; set; }

    /// <summary>Baseline the readings were compared with; always one of the same meter.</summary>
    public Guid BaselineId { get; set; }

    /// <summary>Building time zone that defined the local day.</summary>
    public required string TimeZone { get; set; }

    /// <summary>Inclusive UTC start of the local day.</summary>
    public DateTimeOffset DayStart { get; set; }

    /// <summary>Exclusive UTC end of the local day (23, 24 or 25 hours later).</summary>
    public DateTimeOffset DayEnd { get; set; }

    /// <summary>Intervals the local day holds for this meter.</summary>
    public int ExpectedReadings { get; set; }

    /// <summary>Readings compared with a baseline slot that has statistics.</summary>
    public int ComparedReadings { get; set; }

    /// <summary>Readings whose baseline slot has too few samples: unknown, never normal.</summary>
    public int UnknownReadings { get; set; }

    /// <summary>Readings flagged as spikes, left out like in the baseline.</summary>
    public int ExcludedReadings { get; set; }

    /// <summary>Anomalies this evaluation found (the ones not superseded).</summary>
    public int AnomalyCount { get; set; }

    /// <summary>SHA-256 (hex) of the rules, meter settings, day, baseline digest and readings.</summary>
    public required string SourceDigest { get; set; }

    public DateTimeOffset EvaluatedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Meter Meter { get; set; } = null!;
    public MeterBaseline Baseline { get; set; } = null!;
    public List<MeterAnomaly> Anomalies { get; } = [];
}

/// <summary>
/// A run of consecutive readings well above the meter's baseline for that
/// local time of day. It says the meter drew more than usual; it does not
/// prove an equipment fault. When a later evaluation of the same day no
/// longer finds it unchanged it is kept with <see cref="SupersededAt"/> set.
/// </summary>
public sealed class MeterAnomaly : ITimestamped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid OrganizationId { get; set; }

    public Guid MeterId { get; set; }

    /// <summary>Evaluation that found it; the composite key keeps meter and organization in step.</summary>
    public Guid EvaluationId { get; set; }

    /// <summary>One of <see cref="AnomalyRules.Kinds"/>.</summary>
    public required string Kind { get; set; }

    /// <summary>One of <see cref="AnomalyRules.Severities"/>.</summary>
    public required string Severity { get; set; }

    public int RuleVersion { get; set; }

    public DateOnly LocalDate { get; set; }

    /// <summary>UTC start of the first reading.</summary>
    public DateTimeOffset StartsAt { get; set; }

    /// <summary>UTC end of the last reading.</summary>
    public DateTimeOffset EndsAt { get; set; }

    public int ReadingCount { get; set; }

    /// <summary>Energy the readings recorded.</summary>
    public decimal ObservedKwh { get; set; }

    /// <summary>Sum of the baseline medians for the same slots.</summary>
    public decimal ExpectedKwh { get; set; }

    /// <summary>Sum of the baseline p90 values for the same slots.</summary>
    public decimal UpperKwh { get; set; }

    public DateTimeOffset DetectedAt { get; set; }

    /// <summary>Set when a later evaluation of the day replaced this anomaly.</summary>
    public DateTimeOffset? SupersededAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public AnomalyEvaluation Evaluation { get; set; } = null!;
}

/// <summary>Constants shared with the worker; the database checks use the same values.</summary>
public static class AnomalyRules
{
    /// <summary>Same list as <c>ck_meter_anomalies_kind</c>.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["overnight_load", "high_consumption"];

    /// <summary>Same list as <c>ck_meter_anomalies_severity</c>.</summary>
    public static readonly IReadOnlyList<string> Severities = ["low", "medium", "high"];

    /// <summary>An anomaly needs at least this many consecutive readings.</summary>
    public const int MinReadings = 2;
}
