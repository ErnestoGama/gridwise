using System.Text.Json;
using GridWise.Api.Alerts;
using GridWise.Api.Data;
using GridWise.Api.Http;
using GridWise.Api.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace GridWise.Api.Explanations;

public sealed record ExplanationModelInfo(string Name, string Version);

public sealed record ExplanationDetail(
    Guid Id, Guid AlertId, string Status, string Summary, IReadOnlyList<ExplanationPoint> Points,
    IReadOnlyList<EvidenceItem> Evidence, string EvidenceDigest, ExplanationModelInfo Model, string PromptVersion,
    int InputTokens, int OutputTokens, AlertActor RequestedBy, DateTimeOffset CreatedAt, string Caveat);

public sealed record ExplanationResponse(bool Created, ExplanationDetail Explanation);

/// <summary>
/// Model-written explanations of an alert. Facts come first: the evidence is
/// built from stored numbers only (the anomaly, the day's coverage and each
/// reading with its baseline slot), then a replaceable model writes a
/// summary and points that must cite that evidence. Output that fails
/// <see cref="ExplanationChecker"/> is refused (502) and nothing is stored.
/// Accepted output is stored as a draft; the same evidence, model and prompt
/// return that draft instead of calling the model again.
/// </summary>
public static class ExplanationEndpoints
{
    public const string Caveat =
        "Written by a model from the evidence listed. It is a draft for a person to check, "
        + "not a confirmed fault or an instruction.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapExplanationEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/v1/organizations/{organizationId:guid}/alerts/{alertId:guid}/explanations")
            .RequireAuthorization();
        group.MapPost("", CreateAsync);
        group.MapGet("", ListAsync);
        group.MapGet("/{explanationId:guid}", GetAsync);
        return routes;
    }

    private static async Task<IResult> CreateAsync(
        Guid organizationId, Guid alertId, HttpContext http, OrganizationAccess access, GridWiseDbContext db,
        IExplanationModel model, IOptions<ExplanationOptions> options, TimeProvider clock,
        ILogger<ExplanationLog> log, CancellationToken ct)
    {
        var (decision, context) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Operator, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var source = await ExplanationFacts.LoadAsync(db, organizationId, alertId, ct);
        if (source is null)
        {
            return ApiErrors.NotFound(http, "Alert not found.");
        }

        var evidence = EvidenceBuilder.Build(source.Facts);
        var prompt = ExplanationPrompts.Build(evidence);
        var digest = EvidenceBuilder.Digest(prompt.EvidenceJson);

        var existing = await FindAsync(db, organizationId, alertId, digest, model, ct);
        if (existing is not null)
        {
            return Results.Ok(new ExplanationResponse(false, existing));
        }

        var budget = options.Value.DailyTokenBudget;
        var now = clock.GetUtcNow();
        if (budget > 0)
        {
            var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var used = await db.AlertExplanations
                .Where(e => e.OrganizationId == organizationId && e.CreatedAt >= dayStart)
                .SumAsync(e => e.InputTokens + e.OutputTokens, ct);
            if (used >= budget)
            {
                log.LogWarning("Explanation budget used up for organization {OrganizationId} ({Used} of {Budget} tokens)",
                    organizationId, used, budget);
                return ApiErrors.Result(http, StatusCodes.Status429TooManyRequests, "budget_exceeded",
                    "Today's explanation budget for this organization is used up. Try again tomorrow (UTC).");
            }
        }

        ModelReply reply;
        try
        {
            reply = await model.CompleteAsync(prompt, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The exception type only: messages from a client library may carry request details.
            log.LogWarning("Explanation model {Model} unavailable for alert {AlertId}: {ErrorType}",
                model.Name, alertId, e.GetType().Name);
            return ApiErrors.Result(http, StatusCodes.Status503ServiceUnavailable, "model_unavailable",
                "Explanations are not available right now. The alert's own description still applies.");
        }

        var checkedReply = ExplanationChecker.Check(reply.Text, evidence);
        if (!checkedReply.Accepted)
        {
            var codes = checkedReply.Issues.Select(i => $"{i.Code} at {i.Path}").ToArray();
            log.LogWarning("Explanation output of {Model} {ModelVersion} refused for alert {AlertId}: {Issues}",
                model.Name, model.Version, alertId, string.Join(", ", codes));
            return ApiErrors.Result(http, StatusCodes.Status502BadGateway, "model_output_invalid",
                "The model's answer did not pass the evidence checks, so it was not saved.",
                new Dictionary<string, string[]> { ["output"] = codes });
        }

        var row = new AlertExplanation
        {
            OrganizationId = organizationId,
            MeterId = source.MeterId,
            AlertId = alertId,
            Status = ExplanationRules.Draft,
            ModelName = model.Name,
            ModelVersion = model.Version,
            PromptVersion = prompt.Version,
            Evidence = prompt.EvidenceJson,
            EvidenceDigest = digest,
            Content = JsonSerializer.Serialize(checkedReply.Content, JsonOptions),
            InputTokens = Math.Max(0, reply.InputTokens),
            OutputTokens = Math.Max(0, reply.OutputTokens),
            RequestedByUserId = context!.UserId,
            // PostgreSQL keeps microseconds; trim so the response equals later reads.
            CreatedAt = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero),
        };
        db.AlertExplanations.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A concurrent request stored the same explanation first.
            db.ChangeTracker.Clear();
            var winner = await FindAsync(db, organizationId, alertId, digest, model, ct);
            if (winner is not null)
            {
                return Results.Ok(new ExplanationResponse(false, winner));
            }
            throw;
        }

        log.LogInformation(
            "Explanation {ExplanationId} drafted for alert {AlertId} in organization {OrganizationId} by {Model} {ModelVersion} "
            + "({Points} points, {InputTokens}+{OutputTokens} tokens)",
            row.Id, alertId, organizationId, model.Name, model.Version, checkedReply.Content!.Points.Count,
            row.InputTokens, row.OutputTokens);
        db.ChangeTracker.Clear();
        var detail = await LoadAsync(db, organizationId, alertId, row.Id, ct);
        return Results.Created(
            $"/v1/organizations/{organizationId}/alerts/{alertId}/explanations/{row.Id}",
            new ExplanationResponse(true, detail!));
    }

    /// <summary>Drafts of the alert, newest first (at most 20).</summary>
    private static async Task<IResult> ListAsync(
        Guid organizationId, Guid alertId, HttpContext http, OrganizationAccess access, GridWiseDbContext db,
        CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Operator, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }
        if (!await db.Alerts.AnyAsync(a => a.OrganizationId == organizationId && a.Id == alertId, ct))
        {
            return ApiErrors.NotFound(http, "Alert not found.");
        }
        var rows = await Project(Of(db, organizationId, alertId)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .Take(20))
            .ToListAsync(ct);
        return Results.Ok(new { items = rows.Select(ToDetail).ToList() });
    }

    private static async Task<IResult> GetAsync(
        Guid organizationId, Guid alertId, Guid explanationId, HttpContext http, OrganizationAccess access,
        GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Operator, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }
        var detail = await LoadAsync(db, organizationId, alertId, explanationId, ct);
        return detail is null ? ApiErrors.NotFound(http, "Explanation not found.") : Results.Ok(detail);
    }

    private static IQueryable<AlertExplanation> Of(GridWiseDbContext db, Guid organizationId, Guid alertId) =>
        db.AlertExplanations.Where(e => e.OrganizationId == organizationId && e.AlertId == alertId);

    // Filter and order before projecting: PostgreSQL cannot translate either after the record constructor.
    private static IQueryable<ExplanationRow> Project(IQueryable<AlertExplanation> query) =>
        query.Select(e => new ExplanationRow(e, new AlertActor(e.RequestedBy.Id, e.RequestedBy.DisplayName)));

    private static async Task<ExplanationDetail?> FindAsync(
        GridWiseDbContext db, Guid organizationId, Guid alertId, string digest, IExplanationModel model,
        CancellationToken ct)
    {
        var row = await Project(Of(db, organizationId, alertId)
                .Where(e => e.EvidenceDigest == digest && e.ModelName == model.Name && e.ModelVersion == model.Version
                    && e.PromptVersion == ExplanationRules.PromptVersion))
            .SingleOrDefaultAsync(ct);
        return row is null ? null : ToDetail(row);
    }

    private static async Task<ExplanationDetail?> LoadAsync(
        GridWiseDbContext db, Guid organizationId, Guid alertId, Guid explanationId, CancellationToken ct)
    {
        var row = await Project(Of(db, organizationId, alertId).Where(e => e.Id == explanationId))
            .SingleOrDefaultAsync(ct);
        return row is null ? null : ToDetail(row);
    }

    private static ExplanationDetail ToDetail(ExplanationRow row)
    {
        var e = row.Explanation;
        var content = JsonSerializer.Deserialize<ExplanationContent>(e.Content, JsonOptions)!;
        return new ExplanationDetail(
            e.Id, e.AlertId, e.Status, content.Summary, content.Points, EvidenceBuilder.FromJson(e.Evidence),
            e.EvidenceDigest, new ExplanationModelInfo(e.ModelName, e.ModelVersion), e.PromptVersion,
            e.InputTokens, e.OutputTokens, row.RequestedBy, e.CreatedAt, Caveat);
    }

    private sealed record ExplanationRow(AlertExplanation Explanation, AlertActor RequestedBy);
}

/// <summary>Log category for explanations: IDs, model names, token counts and issue codes only.</summary>
public sealed class ExplanationLog;

/// <summary>Loads the stored facts of one alert of an organization for <see cref="EvidenceBuilder"/>.</summary>
public static class ExplanationFacts
{
    public sealed record Source(Guid MeterId, AlertFacts Facts);

    public static async Task<Source?> LoadAsync(
        GridWiseDbContext db, Guid organizationId, Guid alertId, CancellationToken ct)
    {
        var row = await db.Alerts
            .Where(a => a.OrganizationId == organizationId && a.Id == alertId)
            .Select(a => new { a.MeterId, a.Anomaly, a.Anomaly.Evaluation })
            .SingleOrDefaultAsync(ct);
        if (row is null)
        {
            return null;
        }
        var (anomaly, evaluation) = (row.Anomaly, row.Evaluation);

        var readings = await db.MeterReadings
            .Where(r => r.OrganizationId == organizationId && r.MeterId == row.MeterId
                && r.ReadingStart >= anomaly.StartsAt && r.ReadingStart < anomaly.EndsAt)
            .OrderBy(r => r.ReadingStart)
            .Select(r => new { r.ReadingStart, r.EnergyKwh })
            .ToListAsync(ct);
        var slots = await db.MeterBaselineSlots
            .Where(s => s.BaselineId == evaluation.BaselineId)
            .Select(s => new { s.DayType, s.SlotMinute, s.MedianKwh, s.P90Kwh })
            .ToListAsync(ct);
        var bySlot = slots.ToDictionary(s => (s.DayType, s.SlotMinute));

        // The zone that defined the local day, as the worker used it.
        var zone = TimeZoneInfo.FindSystemTimeZoneById(evaluation.TimeZone);
        var facts = readings.Select(r =>
        {
            var local = TimeZoneInfo.ConvertTime(r.ReadingStart, zone);
            var dayType = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "weekend" : "weekday";
            bySlot.TryGetValue((dayType, local.Hour * 60 + local.Minute), out var slot);
            return new ReadingFact(local, r.EnergyKwh, slot?.MedianKwh, slot?.P90Kwh);
        }).ToList();

        return new Source(row.MeterId, new AlertFacts(
            anomaly.Kind, anomaly.Severity, anomaly.LocalDate, evaluation.TimeZone,
            TimeZoneInfo.ConvertTime(anomaly.StartsAt, zone), TimeZoneInfo.ConvertTime(anomaly.EndsAt, zone),
            anomaly.ReadingCount, anomaly.ObservedKwh, anomaly.ExpectedKwh, anomaly.UpperKwh,
            evaluation.ExpectedReadings, evaluation.ComparedReadings, evaluation.UnknownReadings,
            evaluation.ExcludedReadings, facts));
    }
}
