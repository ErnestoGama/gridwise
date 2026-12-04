using System.Globalization;
using GridWise.Api.Analytics;
using GridWise.Api.Data;
using GridWise.Api.Http;
using GridWise.Api.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GridWise.Api.Alerts;

public sealed record AlertSummary(
    Guid Id, string Status, string? Resolution, string Kind, string Severity,
    Guid BuildingId, string BuildingName, Guid MeterId, string MeterSerial, DateOnly LocalDate,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, decimal ObservedKwh, decimal ExpectedKwh,
    DateTimeOffset RaisedAt, DateTimeOffset? AcknowledgedAt, DateTimeOffset? ResolvedAt);

/// <summary>Counts of the evaluation that found the anomaly: how much of the day could be judged.</summary>
public sealed record AlertEvaluation(
    Guid Id, int ExpectedReadings, int ComparedReadings, int UnknownReadings, int ExcludedReadings,
    DateTimeOffset DayStart, DateTimeOffset DayEnd, DateTimeOffset EvaluatedAt);

public sealed record AlertDetail(
    Guid Id, string Status, string? Resolution, string Kind, string Severity,
    Guid BuildingId, string BuildingName, Guid MeterId, string MeterSerial, DateOnly LocalDate,
    string TimeZone, DateTimeOffset StartsAt, DateTimeOffset EndsAt, DateTimeOffset LocalStartsAt,
    DateTimeOffset LocalEndsAt, int ReadingCount, decimal ObservedKwh, decimal ExpectedKwh, decimal UpperKwh,
    decimal? RatioToExpected, int RuleVersion, Guid AnomalyId, DateTimeOffset DetectedAt,
    DateTimeOffset? AnomalySupersededAt, AlertEvaluation Evaluation, DateTimeOffset RaisedAt,
    DateTimeOffset? ResolvedAt, Guid? ReplacesAlertId, Guid? ReplacedByAlertId, string Explanation,
    int Version, DateTimeOffset? AcknowledgedAt, AlertActor? AcknowledgedBy, AlertActor? ResolvedBy,
    string? ResolutionNote, IReadOnlyList<string> AllowedActions, IReadOnlyList<AlertHistoryEntry> History);

/// <summary>A member who worked an alert, by display name only.</summary>
public sealed record AlertActor(Guid Id, string DisplayName);

/// <summary>
/// One step of an alert's life: <c>raised</c> (version 1, by the worker), then
/// each stored <see cref="AlertEvent"/>. A null actor means the worker.
/// </summary>
public sealed record AlertHistoryEntry(
    int Version, string Type, string? Resolution, AlertActor? Actor, string? Note, DateTimeOffset OccurredAt);

public sealed record AcknowledgeAlertRequest(int? Version, string? Note);

public sealed record ResolveAlertRequest(int? Version, string? Resolution, string? Note);

/// <summary>
/// Alerts the worker raises, and the operators' acknowledgment workflow.
/// Every member can read and work them: operators are the ones who respond.
/// Alerts are never created here, and the <c>superseded</c> resolution is the
/// worker's; operators acknowledge an open alert and resolve open or
/// acknowledged ones with a resolution and a note. Each change names the
/// version the caller saw and appends one <see cref="AlertEvent"/>.
/// </summary>
public static class AlertEndpoints
{
    public static IEndpointRouteBuilder MapAlertEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/v1/organizations/{organizationId:guid}/alerts").RequireAuthorization();
        group.MapGet("", ListAlertsAsync);
        group.MapGet("/{alertId:guid}", GetAlertAsync);
        group.MapPost("/{alertId:guid}/acknowledge", AcknowledgeAlertAsync);
        group.MapPost("/{alertId:guid}/resolve", ResolveAlertAsync);
        return routes;
    }

    /// <summary>
    /// Alerts newest first (by when they were raised). Filters: <c>status</c>,
    /// <c>severity</c>, <c>kind</c>, <c>buildingId</c>, <c>meterId</c>.
    /// </summary>
    private static async Task<IResult> ListAlertsAsync(
        Guid organizationId, string? status, string? severity, string? kind, Guid? buildingId, Guid? meterId,
        int? limit, string? cursor, HttpContext http, OrganizationAccess access, GridWiseDbContext db,
        CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Operator, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        var (size, after) = Paging.Read(limit, cursor, errors);
        CheckValue(status, "status", AlertRules.Statuses, errors);
        CheckValue(severity, "severity", AnomalyRules.Severities, errors);
        CheckValue(kind, "kind", AnomalyRules.Kinds, errors);
        (DateTimeOffset RaisedAt, Guid Id)? afterKey = null;
        if (after is not null)
        {
            afterKey = ReadCursor(after);
            if (afterKey is null)
            {
                errors["cursor"] = ["Cursor is not valid."];
            }
        }
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        var query = db.Alerts.Where(a => a.OrganizationId == organizationId);
        if (status is not null)
        {
            query = query.Where(a => a.Status == status);
        }
        if (severity is not null)
        {
            query = query.Where(a => a.Anomaly.Severity == severity);
        }
        if (kind is not null)
        {
            query = query.Where(a => a.Anomaly.Kind == kind);
        }
        if (buildingId is { } building)
        {
            query = query.Where(a => a.Meter.BuildingId == building);
        }
        if (meterId is { } meter)
        {
            query = query.Where(a => a.MeterId == meter);
        }
        if (afterKey is { } key)
        {
            query = query.Where(a => a.RaisedAt < key.RaisedAt
                || (a.RaisedAt == key.RaisedAt && a.Id.CompareTo(key.Id) < 0));
        }

        var rows = await query
            .OrderByDescending(a => a.RaisedAt).ThenByDescending(a => a.Id)
            .Take(size + 1)
            .Select(a => new AlertSummary(
                a.Id, a.Status, a.Resolution, a.Anomaly.Kind, a.Anomaly.Severity,
                a.Meter.BuildingId, a.Meter.Building.Name, a.MeterId, a.Meter.Serial, a.Anomaly.LocalDate,
                a.Anomaly.StartsAt, a.Anomaly.EndsAt, a.Anomaly.ObservedKwh, a.Anomaly.ExpectedKwh,
                a.RaisedAt, a.AcknowledgedAt, a.ResolvedAt))
            .ToListAsync(ct);

        return Results.Ok(Paging.Build(rows, size,
            a => $"{a.RaisedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}:{a.Id:D}"));
    }

    private static async Task<IResult> GetAlertAsync(
        Guid organizationId, Guid alertId,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Operator, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var detail = await LoadDetailAsync(db, organizationId, alertId, ct);
        return detail is null ? ApiErrors.NotFound(http, "Alert not found.") : Results.Ok(detail);
    }

    /// <summary>
    /// Open → acknowledged. Body: <c>version</c> (the one the caller saw) and
    /// an optional <c>note</c>. 409 <c>stale_version</c> when the alert changed
    /// since, 409 <c>invalid_transition</c> when it is not open.
    /// </summary>
    private static async Task<IResult> AcknowledgeAlertAsync(
        Guid organizationId, Guid alertId, AcknowledgeAlertRequest? body,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, TimeProvider clock,
        ILogger<AlertLog> log, CancellationToken ct)
    {
        var (decision, context) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Operator, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        var version = ReadVersion(body?.Version, errors);
        var note = AlertCommands.ReadNote(body?.Note, required: false, errors);
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        return await ChangeAsync(http, db, log, organizationId, alertId, version, ct, alert =>
        {
            if (alert.Status != AlertRules.Open)
            {
                return "Only open alerts can be acknowledged.";
            }
            var at = AlertCommands.NotBefore(clock.GetUtcNow(), alert.RaisedAt);
            alert.Status = AlertRules.Acknowledged;
            alert.AcknowledgedAt = at;
            alert.AcknowledgedByUserId = context!.UserId;
            return new AlertEvent
            {
                OrganizationId = alert.OrganizationId,
                MeterId = alert.MeterId,
                AlertId = alert.Id,
                Type = AlertRules.Acknowledged,
                ActorUserId = context.UserId,
                Note = note,
                OccurredAt = at,
            };
        });
    }

    /// <summary>
    /// Open or acknowledged → resolved. Body: <c>version</c>,
    /// <c>resolution</c> (<c>action_taken</c> or <c>expected_usage</c>) and a
    /// required <c>note</c>. Same conflicts as acknowledging.
    /// </summary>
    private static async Task<IResult> ResolveAlertAsync(
        Guid organizationId, Guid alertId, ResolveAlertRequest? body,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, TimeProvider clock,
        ILogger<AlertLog> log, CancellationToken ct)
    {
        var (decision, context) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Operator, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        var version = ReadVersion(body?.Version, errors);
        var resolution = body?.Resolution;
        if (resolution is null || !AlertRules.OperatorResolutions.Contains(resolution))
        {
            errors["resolution"] = [$"Resolution must be one of: {string.Join(", ", AlertRules.OperatorResolutions)}."];
        }
        var note = AlertCommands.ReadNote(body?.Note, required: true, errors);
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        return await ChangeAsync(http, db, log, organizationId, alertId, version, ct, alert =>
        {
            if (alert.Status == AlertRules.Resolved)
            {
                return "The alert is already resolved.";
            }
            var at = AlertCommands.NotBefore(clock.GetUtcNow(), alert.AcknowledgedAt ?? alert.RaisedAt);
            alert.Status = AlertRules.Resolved;
            alert.Resolution = resolution;
            alert.ResolvedAt = at;
            alert.ResolvedByUserId = context!.UserId;
            alert.ResolutionNote = note;
            return new AlertEvent
            {
                OrganizationId = alert.OrganizationId,
                MeterId = alert.MeterId,
                AlertId = alert.Id,
                Type = AlertRules.Resolved,
                Resolution = resolution,
                ActorUserId = context.UserId,
                Note = note,
                OccurredAt = at,
            };
        });
    }

    /// <summary>
    /// Loads the alert, checks the caller's version, applies
    /// <paramref name="apply"/> (an event, or the reason the move is refused)
    /// and stores the alert with its next version and the event in one
    /// <c>SaveChanges</c>. The version is a concurrency token, so a writer
    /// that read the same version loses with 409 <c>stale_version</c>.
    /// </summary>
    private static async Task<IResult> ChangeAsync(
        HttpContext http, GridWiseDbContext db, ILogger<AlertLog> log, Guid organizationId, Guid alertId,
        int version, CancellationToken ct, Func<Alert, OneOf> apply)
    {
        var alert = await db.Alerts.SingleOrDefaultAsync(a => a.OrganizationId == organizationId && a.Id == alertId, ct);
        if (alert is null)
        {
            return ApiErrors.NotFound(http, "Alert not found.");
        }
        if (alert.Version != version)
        {
            return StaleVersion(http);
        }
        var outcome = apply(alert);
        if (outcome.Refusal is { } refusal)
        {
            return ApiErrors.Conflict(http, "invalid_transition", refusal);
        }

        var change = outcome.Event!;
        alert.Version = version + 1;
        change.Version = alert.Version;
        db.AlertEvents.Add(change);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException
            || e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The version token no longer matched, or the unique (alert,
            // version) index of the events fired: another writer moved first.
            return StaleVersion(http);
        }

        log.LogInformation("Alert {AlertId} in organization {OrganizationId} {Change} (version {Version})",
            alert.Id, organizationId, change.Type, alert.Version);
        db.ChangeTracker.Clear();
        return Results.Ok(await LoadDetailAsync(db, organizationId, alertId, ct));
    }

    private static IResult StaleVersion(HttpContext http) =>
        ApiErrors.Conflict(http, "stale_version", "The alert changed since you loaded it. Reload it and try again.");

    private static int ReadVersion(int? version, Dictionary<string, string[]> errors)
    {
        if (version is not { } v || v < 1)
        {
            errors["version"] = ["Version is required: send the version of the alert you are changing."];
            return 0;
        }
        return v;
    }

    /// <summary>A refused move, or the event recording the change.</summary>
    private readonly record struct OneOf(string? Refusal, AlertEvent? Event)
    {
        public static implicit operator OneOf(string refusal) => new(refusal, null);
        public static implicit operator OneOf(AlertEvent change) => new(null, change);
    }

    private static async Task<AlertDetail?> LoadDetailAsync(
        GridWiseDbContext db, Guid organizationId, Guid alertId, CancellationToken ct)
    {
        var row = await db.Alerts
            .Where(a => a.OrganizationId == organizationId && a.Id == alertId)
            .Select(a => new
            {
                Alert = a,
                a.Anomaly,
                a.Anomaly.Evaluation,
                a.Meter.BuildingId,
                BuildingName = a.Meter.Building.Name,
                a.Meter.Serial,
                AcknowledgedBy = a.AcknowledgedBy == null ? null : new AlertActor(a.AcknowledgedBy.Id, a.AcknowledgedBy.DisplayName),
                ResolvedBy = a.ResolvedBy == null ? null : new AlertActor(a.ResolvedBy.Id, a.ResolvedBy.DisplayName),
            })
            .SingleOrDefaultAsync(ct);
        if (row is null)
        {
            return null;
        }

        var replacedBy = await db.Alerts
            .Where(a => a.OrganizationId == organizationId && a.ReplacesAlertId == alertId)
            .Select(a => (Guid?)a.Id)
            .SingleOrDefaultAsync(ct);

        var events = await db.AlertEvents
            .Where(e => e.OrganizationId == organizationId && e.AlertId == alertId)
            .OrderBy(e => e.Version)
            .Select(e => new AlertHistoryEntry(
                e.Version, e.Type, e.Resolution,
                e.Actor == null ? null : new AlertActor(e.Actor.Id, e.Actor.DisplayName),
                e.Note, e.OccurredAt))
            .ToListAsync(ct);

        var (alert, anomaly, evaluation) = (row.Alert, row.Anomaly, row.Evaluation);
        // The zone that defined the local day, not the building's current one.
        var zone = TimeZoneInfo.FindSystemTimeZoneById(evaluation.TimeZone);
        var localStart = TimeZoneInfo.ConvertTime(anomaly.StartsAt, zone);
        var localEnd = TimeZoneInfo.ConvertTime(anomaly.EndsAt, zone);
        var ratio = AlertText.Ratio(anomaly.ObservedKwh, anomaly.ExpectedKwh);
        List<AlertHistoryEntry> history = [new(1, "raised", null, null, null, alert.RaisedAt), .. events];

        return new AlertDetail(
            alert.Id, alert.Status, alert.Resolution, anomaly.Kind, anomaly.Severity,
            row.BuildingId, row.BuildingName, alert.MeterId, row.Serial, anomaly.LocalDate,
            evaluation.TimeZone, anomaly.StartsAt, anomaly.EndsAt, localStart, localEnd, anomaly.ReadingCount,
            anomaly.ObservedKwh, anomaly.ExpectedKwh, anomaly.UpperKwh, ratio, anomaly.RuleVersion, anomaly.Id,
            anomaly.DetectedAt, anomaly.SupersededAt,
            new AlertEvaluation(
                evaluation.Id, evaluation.ExpectedReadings, evaluation.ComparedReadings, evaluation.UnknownReadings,
                evaluation.ExcludedReadings, evaluation.DayStart, evaluation.DayEnd, evaluation.EvaluatedAt),
            alert.RaisedAt, alert.ResolvedAt, alert.ReplacesAlertId, replacedBy,
            AlertText.Explain(row.Serial, anomaly.LocalDate, localStart, localEnd, anomaly.ObservedKwh,
                anomaly.ExpectedKwh, anomaly.UpperKwh, ratio),
            alert.Version, alert.AcknowledgedAt, row.AcknowledgedBy, row.ResolvedBy, alert.ResolutionNote,
            AlertRules.AllowedActions(alert.Status), history);
    }

    private static void CheckValue(string? value, string field, IReadOnlyList<string> allowed,
        Dictionary<string, string[]> errors)
    {
        if (value is not null && !allowed.Contains(value))
        {
            var name = char.ToUpperInvariant(field[0]) + field[1..];
            errors[field] = [$"{name} must be one of: {string.Join(", ", allowed)}."];
        }
    }

    private static (DateTimeOffset RaisedAt, Guid Id)? ReadCursor(string value)
    {
        var parts = value.Split(':');
        if (parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks
            && Guid.TryParseExact(parts[1], "D", out var id))
        {
            return (new DateTimeOffset(ticks, TimeSpan.Zero), id);
        }
        return null;
    }
}

/// <summary>Log category for alert changes (IDs and versions only, never notes).</summary>
public sealed class AlertLog;

/// <summary>Input rules shared by the alert commands.</summary>
public static class AlertCommands
{
    /// <summary>
    /// Trimmed note, or null when absent/blank. Refused when required and
    /// missing, longer than <see cref="AlertRules.NoteMaxLength"/> characters
    /// or containing control characters other than line breaks and tabs.
    /// </summary>
    public static string? ReadNote(string? value, bool required, Dictionary<string, string[]> errors)
    {
        var note = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ReplaceLineEndings("\n");
        if (note is null)
        {
            if (required)
            {
                errors["note"] = ["Note is required: say what was done or why the usage was expected."];
            }
            return null;
        }
        if (note.Length > AlertRules.NoteMaxLength)
        {
            errors["note"] = [$"Note must be at most {AlertRules.NoteMaxLength} characters."];
        }
        else if (note.Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
        {
            errors["note"] = ["Note must not contain control characters."];
        }
        return note;
    }

    /// <summary>
    /// <paramref name="now"/>, or <paramref name="earliest"/> if this server's
    /// clock is behind the worker's, so the state checks always hold.
    /// </summary>
    public static DateTimeOffset NotBefore(DateTimeOffset now, DateTimeOffset earliest) =>
        now < earliest ? earliest : now;
}

/// <summary>Plain-language description of an alert, built only from stored numbers.</summary>
public static class AlertText
{
    /// <summary>Observed ÷ expected, two decimals; null when nothing was expected.</summary>
    public static decimal? Ratio(decimal observedKwh, decimal expectedKwh) =>
        expectedKwh > 0 ? Math.Round(observedKwh / expectedKwh, 2, MidpointRounding.AwayFromZero) : null;

    public static string Explain(
        string meterSerial, DateOnly localDate, DateTimeOffset localStart, DateTimeOffset localEnd,
        decimal observedKwh, decimal expectedKwh, decimal upperKwh, decimal? ratio)
    {
        var inv = CultureInfo.InvariantCulture;
        // A run cut at local midnight ends at 24:00 of its own day.
        var end = DateOnly.FromDateTime(localEnd.DateTime) > localDate ? "24:00" : localEnd.ToString("HH:mm", inv);
        var usual = ratio is { } r
            ? $"{r.ToString("0.##", inv)}× the usual {Kwh(expectedKwh)} kWh for those times"
            : $"while those times usually use {Kwh(expectedKwh)} kWh";
        return $"Meter {meterSerial} used {Kwh(observedKwh)} kWh from {localStart.ToString("HH:mm", inv)} to {end} "
            + $"on {localDate.ToString("yyyy-MM-dd", inv)} (building time), {usual} "
            + $"and above the {Kwh(upperKwh)} kWh of the same slots' 90th percentiles. "
            + "This shows unusual consumption, not a confirmed fault.";
    }

    private static string Kwh(decimal value) => value.ToString("0.0##", CultureInfo.InvariantCulture);
}
