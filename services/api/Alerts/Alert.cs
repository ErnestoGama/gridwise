using GridWise.Api.Analytics;
using GridWise.Api.Identity;
using GridWise.Api.Sites;

namespace GridWise.Api.Alerts;

/// <summary>
/// Something an operator should look at: raised by the worker for every
/// current anomaly, in the same transaction that stores the anomaly. An alert
/// always points at the anomaly it was raised for; when a later evaluation of
/// the day supersedes that anomaly, an open alert is resolved as
/// <c>superseded</c> and the alert raised for an overlapping replacement
/// records it in <see cref="ReplacesAlertId"/>.
/// <para>
/// Operators work an alert through the API: open → acknowledged → resolved
/// (or open → resolved directly) with an operator resolution and a note.
/// Every change bumps <see cref="Version"/> (a concurrency token, also bumped
/// by the worker) and appends an <see cref="AlertEvent"/>.
/// </para>
/// </summary>
public sealed class Alert : ITimestamped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid OrganizationId { get; set; }

    public Guid MeterId { get; set; }

    /// <summary>The anomaly this alert was raised for; one alert per anomaly.</summary>
    public Guid AnomalyId { get; set; }

    /// <summary>One of <see cref="AlertRules.Statuses"/>.</summary>
    public required string Status { get; set; }

    /// <summary>One of <see cref="AlertRules.Resolutions"/> once resolved, otherwise null.</summary>
    public string? Resolution { get; set; }

    public DateTimeOffset RaisedAt { get; set; }

    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>When an operator acknowledged the alert; kept after it is resolved.</summary>
    public DateTimeOffset? AcknowledgedAt { get; set; }

    public Guid? AcknowledgedByUserId { get; set; }

    /// <summary>The operator who resolved it; null when the worker resolved it as superseded.</summary>
    public Guid? ResolvedByUserId { get; set; }

    /// <summary>Required for operator resolutions, never set by the worker.</summary>
    public string? ResolutionNote { get; set; }

    /// <summary>Starts at 1; +1 on every change. Clients send the version they saw.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Resolved alert of the same meter whose anomaly this alert's anomaly replaced.</summary>
    public Guid? ReplacesAlertId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Meter Meter { get; set; } = null!;
    public MeterAnomaly Anomaly { get; set; } = null!;
    public AppUser? AcknowledgedBy { get; set; }
    public AppUser? ResolvedBy { get; set; }
}

/// <summary>
/// Append-only history of an alert after it was raised: one row per change,
/// numbered by the alert version it produced. The database refuses updates
/// and deletes.
/// </summary>
public sealed class AlertEvent
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid MeterId { get; set; }
    public Guid AlertId { get; set; }

    /// <summary>The alert version this change produced (2, 3, …).</summary>
    public int Version { get; set; }

    /// <summary>One of <see cref="AlertRules.EventTypes"/>.</summary>
    public required string Type { get; set; }

    /// <summary>Set for <c>resolved</c> events only.</summary>
    public string? Resolution { get; set; }

    /// <summary>The operator; null for changes made by the worker.</summary>
    public Guid? ActorUserId { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public AppUser? Actor { get; set; }
}

/// <summary>Values shared with the worker; the database checks use the same lists.</summary>
public static class AlertRules
{
    public const string Open = "open";
    public const string Acknowledged = "acknowledged";
    public const string Resolved = "resolved";

    public const string Superseded = "superseded";
    public const string ActionTaken = "action_taken";
    public const string ExpectedUsage = "expected_usage";

    public const int NoteMaxLength = 500;

    /// <summary>Same list as <c>ck_alerts_status</c>.</summary>
    public static readonly IReadOnlyList<string> Statuses = [Open, Acknowledged, Resolved];

    /// <summary>Same list as <c>ck_alerts_resolution</c>.</summary>
    public static readonly IReadOnlyList<string> Resolutions = [Superseded, ActionTaken, ExpectedUsage];

    /// <summary>Resolutions an operator may choose; <c>superseded</c> is the worker's.</summary>
    public static readonly IReadOnlyList<string> OperatorResolutions = [ActionTaken, ExpectedUsage];

    /// <summary>Same list as <c>ck_alert_events_type</c>.</summary>
    public static readonly IReadOnlyList<string> EventTypes = [Acknowledged, Resolved, Superseded];

    /// <summary>
    /// The state each status allows. Open alerts carry nothing; acknowledged
    /// ones carry who and when (not before they were raised); resolved ones
    /// carry a resolution and a time no earlier than when they were raised,
    /// keep an acknowledgment if there was one, and either came from the
    /// worker (<c>superseded</c>: no operator, no note) or from an operator
    /// (both required). Each column is tested with <c>IS NULL</c>/<c>IS NOT
    /// NULL</c> because a check that evaluates to NULL passes. The resolution
    /// time is not compared with the acknowledgment: a worker run that started
    /// before an operator acknowledged may still supersede the alert.
    /// </summary>
    public const string StateCheck =
        "(status = 'open' AND acknowledged_at IS NULL AND acknowledged_by_user_id IS NULL "
        + "AND resolution IS NULL AND resolved_at IS NULL AND resolved_by_user_id IS NULL AND resolution_note IS NULL) OR "
        + "(status = 'acknowledged' AND acknowledged_at IS NOT NULL AND acknowledged_by_user_id IS NOT NULL "
        + "AND acknowledged_at >= raised_at "
        + "AND resolution IS NULL AND resolved_at IS NULL AND resolved_by_user_id IS NULL AND resolution_note IS NULL) OR "
        + "(status = 'resolved' AND resolution IS NOT NULL AND resolved_at IS NOT NULL AND resolved_at >= raised_at "
        + "AND (acknowledged_at IS NULL) = (acknowledged_by_user_id IS NULL) "
        + "AND (acknowledged_at IS NULL OR acknowledged_at >= raised_at) "
        + "AND ((resolution = 'superseded' AND resolved_by_user_id IS NULL AND resolution_note IS NULL) "
        + "OR (resolution <> 'superseded' AND resolved_by_user_id IS NOT NULL AND resolution_note IS NOT NULL)))";

    /// <summary>
    /// Acknowledgments name the operator and may carry a note; resolutions by
    /// an operator name the operator, the resolution and a note; the worker's
    /// supersede has neither.
    /// </summary>
    public const string EventCheck =
        "(type = 'acknowledged' AND actor_user_id IS NOT NULL AND resolution IS NULL) OR "
        + "(type = 'resolved' AND actor_user_id IS NOT NULL AND resolution IS NOT NULL AND resolution <> 'superseded' "
        + "AND note IS NOT NULL) OR "
        + "(type = 'superseded' AND actor_user_id IS NULL AND resolution IS NULL AND note IS NULL)";

    /// <summary>What a caller may do next with an alert in <paramref name="status"/>.</summary>
    public static IReadOnlyList<string> AllowedActions(string status) => status switch
    {
        Open => ["acknowledge", "resolve"],
        Acknowledged => ["resolve"],
        _ => [],
    };
}
