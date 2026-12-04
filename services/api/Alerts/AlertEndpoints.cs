using System.Globalization;
using GridWise.Api.Analytics;
using GridWise.Api.Data;
using GridWise.Api.Http;
using GridWise.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace GridWise.Api.Alerts;

public sealed record AlertSummary(
    Guid Id, string Status, string? Resolution, string Kind, string Severity,
    Guid BuildingId, string BuildingName, Guid MeterId, string MeterSerial, DateOnly LocalDate,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, decimal ObservedKwh, decimal ExpectedKwh,
    DateTimeOffset RaisedAt, DateTimeOffset? ResolvedAt);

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
    DateTimeOffset? ResolvedAt, Guid? ReplacesAlertId, Guid? ReplacedByAlertId, string Explanation);

/// <summary>
/// Read side of the alerts the worker raises. Every member can read them:
/// operators are the ones who respond. Alerts are never created or resolved
/// here; the worker does both in the transaction that stores the anomalies.
/// </summary>
public static class AlertEndpoints
{
    public static IEndpointRouteBuilder MapAlertEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/v1/organizations/{organizationId:guid}/alerts").RequireAuthorization();
        group.MapGet("", ListAlertsAsync);
        group.MapGet("/{alertId:guid}", GetAlertAsync);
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
                a.RaisedAt, a.ResolvedAt))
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
            })
            .SingleOrDefaultAsync(ct);
        if (row is null)
        {
            return ApiErrors.NotFound(http, "Alert not found.");
        }

        var replacedBy = await db.Alerts
            .Where(a => a.OrganizationId == organizationId && a.ReplacesAlertId == alertId)
            .Select(a => (Guid?)a.Id)
            .SingleOrDefaultAsync(ct);

        var (alert, anomaly, evaluation) = (row.Alert, row.Anomaly, row.Evaluation);
        // The zone that defined the local day, not the building's current one.
        var zone = TimeZoneInfo.FindSystemTimeZoneById(evaluation.TimeZone);
        var localStart = TimeZoneInfo.ConvertTime(anomaly.StartsAt, zone);
        var localEnd = TimeZoneInfo.ConvertTime(anomaly.EndsAt, zone);
        var ratio = AlertText.Ratio(anomaly.ObservedKwh, anomaly.ExpectedKwh);

        return Results.Ok(new AlertDetail(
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
                anomaly.ExpectedKwh, anomaly.UpperKwh, ratio)));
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
