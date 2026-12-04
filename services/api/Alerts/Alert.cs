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

    /// <summary>Resolved alert of the same meter whose anomaly this alert's anomaly replaced.</summary>
    public Guid? ReplacesAlertId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Meter Meter { get; set; } = null!;
    public MeterAnomaly Anomaly { get; set; } = null!;
}

/// <summary>Values shared with the worker; the database checks use the same lists.</summary>
public static class AlertRules
{
    public const string Open = "open";
    public const string Resolved = "resolved";
    public const string Superseded = "superseded";

    /// <summary>Same list as <c>ck_alerts_status</c>.</summary>
    public static readonly IReadOnlyList<string> Statuses = [Open, Resolved];

    /// <summary>Same list as <c>ck_alerts_resolution</c>.</summary>
    public static readonly IReadOnlyList<string> Resolutions = [Superseded];

    /// <summary>
    /// Open alerts have no resolution; resolved ones have both a resolution and
    /// a time no earlier than when they were raised. Each column is tested
    /// with <c>IS NULL</c>/<c>IS NOT NULL</c> because a check that evaluates to
    /// NULL passes.
    /// </summary>
    public const string StateCheck =
        "(status = 'open' AND resolution IS NULL AND resolved_at IS NULL) OR "
        + "(status = 'resolved' AND resolution IS NOT NULL AND resolved_at IS NOT NULL AND resolved_at >= raised_at)";
}
