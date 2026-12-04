using GridWise.Api.Identity;
using GridWise.Api.Sites;

namespace GridWise.Api.Analytics;

/// <summary>
/// Typical consumption of one meter, computed by the Python worker
/// (<c>services/worker</c>) from the readings stored in a trailing window.
/// One row per meter, window end and rule version; the slots hold the
/// statistics per local day type and time of day. A recomputation over the
/// same inputs leaves the row untouched (same <see cref="SourceDigest"/>).
/// </summary>
public sealed class MeterBaseline : ITimestamped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>Copied from the meter; the composite foreign key keeps both in the same organization.</summary>
    public Guid OrganizationId { get; set; }

    public Guid MeterId { get; set; }

    /// <summary>Building time zone used to place readings on local days and times of day.</summary>
    public required string TimeZone { get; set; }

    /// <summary>Meter interval when the baseline was computed; slots are this many minutes apart.</summary>
    public int IntervalMinutes { get; set; }

    /// <summary>Inclusive UTC start of the window.</summary>
    public DateTimeOffset WindowStart { get; set; }

    /// <summary>Exclusive UTC end of the window.</summary>
    public DateTimeOffset WindowEnd { get; set; }

    public int RuleVersion { get; set; }

    /// <summary>Intervals the window holds for this meter.</summary>
    public int ExpectedReadings { get; set; }

    /// <summary>Stored readings that went into the statistics.</summary>
    public int UsedReadings { get; set; }

    /// <summary>Stored readings left out because they are flagged as spikes.</summary>
    public int ExcludedReadings { get; set; }

    /// <summary>SHA-256 (hex) of the rule version, meter settings, window and readings used.</summary>
    public required string SourceDigest { get; set; }

    /// <summary>When the worker last wrote this baseline.</summary>
    public DateTimeOffset ComputedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Meter Meter { get; set; } = null!;
    public List<MeterBaselineSlot> Slots { get; } = [];
}

/// <summary>
/// Statistics for one local day type and slot start. Slots without enough
/// samples keep their count and have no statistics: unknown, never zero.
/// </summary>
public sealed class MeterBaselineSlot
{
    public Guid BaselineId { get; set; }

    /// <summary>One of <see cref="BaselineRules.DayTypes"/>.</summary>
    public required string DayType { get; set; }

    /// <summary>Local minute of the day the slot starts at (0–1439).</summary>
    public int SlotMinute { get; set; }

    public int SampleCount { get; set; }
    public decimal? MedianKwh { get; set; }
    public decimal? P10Kwh { get; set; }
    public decimal? P90Kwh { get; set; }

    public MeterBaseline Baseline { get; set; } = null!;
}

/// <summary>Constants shared with the worker; the database checks use the same values.</summary>
public static class BaselineRules
{
    /// <summary>Local day types; same list as <c>ck_meter_baseline_slots_day_type</c>.</summary>
    public static readonly IReadOnlyList<string> DayTypes = ["weekday", "weekend"];

    public const int MinutesPerDay = 1440;
}
