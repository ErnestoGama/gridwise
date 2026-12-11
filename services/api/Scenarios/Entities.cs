using GridWise.Api.Identity;
using GridWise.Api.Sites;

namespace GridWise.Api.Scenarios;

/// <summary>
/// A named what-if study of one building's operating schedule ("start HVAC an
/// hour later", "cut weekend lighting by half"). The content lives in
/// immutable <see cref="ScenarioVersion"/>s; the scenario row only names it
/// and points at the latest version. Scenarios never control equipment: they
/// re-price measured readings as if the schedule had been different.
/// </summary>
public sealed class Scenario : ITimestamped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>Same organization as the building; enforced by a composite foreign key.</summary>
    public Guid OrganizationId { get; set; }

    public Guid BuildingId { get; set; }

    /// <summary>Unique per building.</summary>
    public required string Name { get; set; }

    public Guid CreatedByUserId { get; set; }

    /// <summary>
    /// Number of the newest version (1, 2, …). A concurrency token: a new
    /// version is only saved if nobody else added one since the caller read it.
    /// </summary>
    public int LatestVersion { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Building Building { get; set; } = null!;
    public AppUser CreatedBy { get; set; } = null!;
}

/// <summary>
/// One saved state of a scenario: the building-local dates whose readings it
/// re-prices and the ordered schedule changes. Versions are append-only (the
/// database refuses updates and deletes), so a comparison can always name the
/// exact content it used through <see cref="ContentDigest"/>.
/// </summary>
public sealed class ScenarioVersion
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ScenarioId { get; set; }

    /// <summary>1 for the first version, +1 for each later one.</summary>
    public int Version { get; set; }

    /// <summary>First building-local date whose readings are re-priced.</summary>
    public DateOnly PeriodFrom { get; set; }

    /// <summary>Last building-local date (inclusive).</summary>
    public DateOnly PeriodTo { get; set; }

    /// <summary>Optional reason for this version, shown in the history.</summary>
    public string? Note { get; set; }

    /// <summary>SHA-256 (lowercase hex) of the period and changes, see <see cref="ScenarioRules.Digest"/>.</summary>
    public required string ContentDigest { get; set; }

    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public AppUser CreatedBy { get; set; } = null!;
    public List<ScenarioChange> Changes { get; } = [];
}

/// <summary>
/// One schedule change of a version: readings that start inside a weekly
/// building-local window (<c>[StartMinute, EndMinute)</c> on the days in
/// <see cref="DaysMask"/>) have <see cref="Percent"/> of their energy either
/// moved <see cref="ShiftMinutes"/> later or earlier (<c>shift_load</c>) or
/// removed (<c>reduce_load</c>).
/// </summary>
public sealed class ScenarioChange
{
    public Guid ScenarioVersionId { get; set; }

    /// <summary>Order the changes were given in; part of the key.</summary>
    public int Position { get; set; }

    /// <summary>One of <see cref="ScenarioRules.Kinds"/>.</summary>
    public required string Kind { get; set; }

    /// <summary>Bit 0 = Monday … bit 6 = Sunday, like tariff periods.</summary>
    public int DaysMask { get; set; }

    public int StartMinute { get; set; }

    /// <summary>Exclusive; 1440 means midnight at the end of the day.</summary>
    public int EndMinute { get; set; }

    /// <summary>Whole percent of each matching reading's energy, 1–100.</summary>
    public int Percent { get; set; }

    /// <summary>Wall-clock minutes the energy moves (negative = earlier); only for <c>shift_load</c>.</summary>
    public int? ShiftMinutes { get; set; }
}
