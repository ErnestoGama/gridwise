using System.Globalization;
using GridWise.Api.Costs;
using GridWise.Api.Data;
using GridWise.Api.Http;
using GridWise.Api.Identity;
using GridWise.Api.Tariffs;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GridWise.Api.Scenarios;

public sealed record ChangeRequest(
    string? Kind, IReadOnlyList<string?>? Days, string? Start, string? End, int? Percent, int? ShiftMinutes);

public sealed record CreateScenarioRequest(
    Guid? BuildingId, string? Name, string? From, string? To, IReadOnlyList<ChangeRequest?>? Changes, string? Note);

public sealed record AddScenarioVersionRequest(
    int? BaseVersion, string? From, string? To, IReadOnlyList<ChangeRequest?>? Changes, string? Note);

/// <summary>A member who saved a scenario or version, by display name only.</summary>
public sealed record ScenarioActor(Guid Id, string DisplayName);

public sealed record ScenarioChangeView(
    string Kind, IReadOnlyList<string> Days, string Start, string End, int Percent, int? ShiftMinutes);

public sealed record ScenarioVersionView(
    int Version, string From, string To, string? Note, string ContentDigest, ScenarioActor CreatedBy,
    DateTimeOffset CreatedAt, IReadOnlyList<ScenarioChangeView> Changes);

public sealed record ScenarioVersionSummary(
    int Version, string From, string To, string? Note, string ContentDigest, ScenarioActor CreatedBy,
    DateTimeOffset CreatedAt, int ChangeCount);

public sealed record ScenarioSummary(
    Guid Id, string Name, Guid BuildingId, string BuildingName, int LatestVersion,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary><c>created</c> is false when a save matched the latest version and nothing was stored.</summary>
public sealed record ScenarioDetail(
    Guid Id, string Name, Guid BuildingId, string BuildingName, string TimeZone, int LatestVersion,
    ScenarioActor CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    ScenarioVersionView Current, IReadOnlyList<ScenarioVersionSummary> Versions, bool? Created = null);

public sealed record ComparisonTotals(decimal EnergyKwh, decimal PricedEnergyKwh, decimal UnpricedEnergyKwh, decimal Cost);

public sealed record ComparisonDifference(decimal EnergyKwh, decimal Cost);

public sealed record PeriodComparisonView(
    Guid TariffId, string TariffName, string Period, decimal RatePerKwh,
    decimal BaselineEnergyKwh, decimal ScenarioEnergyKwh, decimal BaselineCost, decimal ScenarioCost);

public sealed record ChangeEffectView(
    int Position, string Kind, IReadOnlyList<string> Days, string Start, string End, int Percent, int? ShiftMinutes,
    int Readings, decimal MatchedKwh, decimal MovedKwh, decimal RemovedKwh);

public sealed record ScenarioComparisonView(
    Guid ScenarioId, string Name, int Version, string ContentDigest, Guid BuildingId, string TimeZone,
    string? Currency, string From, string To, DateTimeOffset WindowStart, DateTimeOffset WindowEnd,
    int MeasuredReadings, ComparisonTotals Baseline, ComparisonTotals Scenario, ComparisonDifference Difference,
    IReadOnlyList<PeriodComparisonView> Periods, IReadOnlyList<ChangeEffectView> Changes,
    IReadOnlyList<string> Assumptions);

/// <summary>
/// Versioned schedule scenarios and their cost comparison. Analysts and above
/// study costs, so they read and save scenarios. A scenario belongs to one
/// building; every save is a new immutable version that names the version the
/// caller started from (409 <c>stale_version</c> otherwise). Comparisons are
/// computed from the readings and tariffs stored at request time and name the
/// version digest they used.
/// </summary>
public static class ScenarioEndpoints
{
    public static IReadOnlyList<string> Assumptions { get; } =
    [
        "Measured readings are re-priced with the building's tariffs; nothing is switched or controlled.",
        "Intervals without readings stay unknown in both columns; the scenario never fills them in.",
        "Shifted energy keeps its local date and moves by wall-clock minutes; a time inside a skipped hour starts at the next quarter hour that exists.",
        "Load that is moved or removed is assumed to change nothing else in the building.",
        "Costs are rounded half away from zero to the currency's minor unit only after the exact totals are summed.",
    ];

    public static IEndpointRouteBuilder MapScenarioEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/v1/organizations/{organizationId:guid}/scenarios").RequireAuthorization();
        group.MapGet("", ListScenariosAsync);
        group.MapPost("", CreateScenarioAsync);
        group.MapGet("/{scenarioId:guid}", GetScenarioAsync);
        group.MapPost("/{scenarioId:guid}/versions", AddVersionAsync);
        group.MapGet("/{scenarioId:guid}/versions/{version:int}", GetVersionAsync);
        group.MapGet("/{scenarioId:guid}/comparison", GetComparisonAsync);
        return routes;
    }

    /// <summary>Scenarios newest first; filter <c>buildingId</c>.</summary>
    private static async Task<IResult> ListScenariosAsync(
        Guid organizationId, Guid? buildingId, int? limit, string? cursor,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        var (size, after) = Paging.Read(limit, cursor, errors);
        (DateTimeOffset CreatedAt, Guid Id)? afterKey = null;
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

        var query = db.Scenarios.Where(s => s.OrganizationId == organizationId);
        if (buildingId is { } building)
        {
            query = query.Where(s => s.BuildingId == building);
        }
        if (afterKey is { } key)
        {
            query = query.Where(s => s.CreatedAt < key.CreatedAt
                || (s.CreatedAt == key.CreatedAt && s.Id.CompareTo(key.Id) < 0));
        }
        var rows = await query
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .Take(size + 1)
            .Select(s => new ScenarioSummary(
                s.Id, s.Name, s.BuildingId, s.Building.Name, s.LatestVersion, s.CreatedAt, s.UpdatedAt))
            .ToListAsync(ct);
        return Results.Ok(Paging.Build(rows, size,
            s => $"{s.CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}:{s.Id:D}"));
    }

    /// <summary>
    /// Creates a scenario with version 1. 422 for invalid fields (a building
    /// of another organization is reported like a missing one), 409
    /// <c>scenario_name_taken</c> when the building already has the name.
    /// </summary>
    private static async Task<IResult> CreateScenarioAsync(
        Guid organizationId, CreateScenarioRequest? body,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, TimeProvider clock,
        ILogger<ScenarioLog> log, CancellationToken ct)
    {
        var (decision, context) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        var name = ScenarioInput.ReadName(body?.Name, errors);
        var content = ScenarioInput.ReadContent(body?.From, body?.To, body?.Changes, body?.Note, errors);
        if (body?.BuildingId is not { } buildingId)
        {
            errors["buildingId"] = ["Building is required."];
        }
        else if (!await db.Buildings.AnyAsync(b => b.OrganizationId == organizationId && b.Id == buildingId, ct))
        {
            errors["buildingId"] = ["Building not found."];
        }
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        var building = body!.BuildingId!.Value;
        if (await db.Scenarios.AnyAsync(s => s.OrganizationId == organizationId && s.BuildingId == building && s.Name == name, ct))
        {
            return NameTaken(http);
        }

        var scenario = new Scenario
        {
            OrganizationId = organizationId,
            BuildingId = building,
            Name = name!,
            CreatedByUserId = context!.UserId,
            LatestVersion = 1,
        };
        db.Scenarios.Add(scenario);
        db.ScenarioVersions.Add(content!.ToVersion(scenario, 1, context.UserId, clock.GetUtcNow()));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return NameTaken(http);
        }

        log.LogInformation("Scenario {ScenarioId} created in organization {OrganizationId} (version 1, {Changes} changes)",
            scenario.Id, organizationId, content.Changes.Count);
        db.ChangeTracker.Clear();
        var detail = await LoadDetailAsync(db, organizationId, scenario.Id, null, ct);
        return Results.Json(detail! with { Created = true }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> GetScenarioAsync(
        Guid organizationId, Guid scenarioId,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }
        var detail = await LoadDetailAsync(db, organizationId, scenarioId, null, ct);
        return detail is null ? ScenarioNotFound(http) : Results.Ok(detail);
    }

    /// <summary>
    /// Saves a new version. Body: <c>baseVersion</c> (the latest version the
    /// caller saw), <c>from</c>, <c>to</c>, <c>changes</c>, optional
    /// <c>note</c>. 201 with the new version; 200 <c>created: false</c> when
    /// the content equals the latest version; 409 <c>stale_version</c> when
    /// someone saved a version since.
    /// </summary>
    private static async Task<IResult> AddVersionAsync(
        Guid organizationId, Guid scenarioId, AddScenarioVersionRequest? body,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, TimeProvider clock,
        ILogger<ScenarioLog> log, CancellationToken ct)
    {
        var (decision, context) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        if (body?.BaseVersion is not { } baseVersion || baseVersion < 1)
        {
            errors["baseVersion"] = ["Base version is required: send the latest version you loaded."];
            baseVersion = 0;
        }
        var content = ScenarioInput.ReadContent(body?.From, body?.To, body?.Changes, body?.Note, errors);

        var scenario = await db.Scenarios
            .SingleOrDefaultAsync(s => s.OrganizationId == organizationId && s.Id == scenarioId, ct);
        if (scenario is null)
        {
            return ScenarioNotFound(http);
        }
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }
        if (baseVersion != scenario.LatestVersion)
        {
            return StaleVersion(http);
        }

        var latestDigest = await db.ScenarioVersions
            .Where(v => v.OrganizationId == organizationId && v.ScenarioId == scenarioId && v.Version == scenario.LatestVersion)
            .Select(v => v.ContentDigest)
            .SingleAsync(ct);
        if (latestDigest == content!.Digest)
        {
            db.ChangeTracker.Clear();
            var unchanged = await LoadDetailAsync(db, organizationId, scenarioId, null, ct);
            return Results.Ok(unchanged! with { Created = false });
        }

        scenario.LatestVersion = baseVersion + 1;
        db.ScenarioVersions.Add(content.ToVersion(scenario, scenario.LatestVersion, context!.UserId, clock.GetUtcNow()));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException
            || e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The latest version moved, or the unique (scenario, version) index fired.
            return StaleVersion(http);
        }

        log.LogInformation("Scenario {ScenarioId} in organization {OrganizationId} saved as version {Version} ({Changes} changes)",
            scenario.Id, organizationId, scenario.LatestVersion, content.Changes.Count);
        db.ChangeTracker.Clear();
        var detail = await LoadDetailAsync(db, organizationId, scenarioId, null, ct);
        return Results.Json(detail! with { Created = true }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> GetVersionAsync(
        Guid organizationId, Guid scenarioId, int version,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }
        var view = await LoadVersionAsync(db, organizationId, scenarioId, version, ct);
        return view is null ? ApiErrors.NotFound(http, "Scenario version not found.") : Results.Ok(view);
    }

    /// <summary>
    /// Baseline (measured readings) against the scenario for one version
    /// (<c>version</c>, default the latest), both priced by
    /// <see cref="CostCalculator"/> over the version's local dates.
    /// </summary>
    private static async Task<IResult> GetComparisonAsync(
        Guid organizationId, Guid scenarioId, int? version,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }
        if (version is < 1)
        {
            return ApiErrors.Validation(http, new Dictionary<string, string[]> { ["version"] = ["Version must be 1 or more."] });
        }

        var scenario = await db.Scenarios.AsNoTracking()
            .Where(s => s.OrganizationId == organizationId && s.Id == scenarioId)
            .Select(s => new { s.Id, s.Name, s.BuildingId, s.LatestVersion, s.Building.TimeZone })
            .SingleOrDefaultAsync(ct);
        if (scenario is null)
        {
            return ScenarioNotFound(http);
        }
        var number = version ?? scenario.LatestVersion;
        var stored = await db.ScenarioVersions.AsNoTracking()
            .Include(v => v.Changes)
            .SingleOrDefaultAsync(v => v.OrganizationId == organizationId && v.ScenarioId == scenarioId && v.Version == number, ct);
        if (stored is null)
        {
            return ApiErrors.NotFound(http, "Scenario version not found.");
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(scenario.TimeZone);
        var windowStart = LocalDays.StartOf(stored.PeriodFrom, zone);
        var windowEnd = LocalDays.StartOf(stored.PeriodTo.AddDays(1), zone);
        var meterIds = await db.Meters.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId && m.BuildingId == scenario.BuildingId)
            .Select(m => m.Id)
            .ToListAsync(ct);
        var readings = await db.MeterReadings.AsNoTracking()
            .Where(r => r.OrganizationId == organizationId && meterIds.Contains(r.MeterId)
                && r.ReadingStart >= windowStart && r.ReadingStart < windowEnd)
            .Select(r => new CostReading(r.MeterId, r.ReadingStart, r.EnergyKwh))
            .ToListAsync(ct);
        var assignments = await db.BuildingTariffs.AsNoTracking()
            .Where(a => a.OrganizationId == organizationId && a.BuildingId == scenario.BuildingId)
            .Include(a => a.Tariff).ThenInclude(t => t.Periods)
            .ToListAsync(ct);

        var changes = stored.Changes.OrderBy(c => c.Position).ToList();
        var specs = changes.Select(ChangeSpec.From).ToList();
        var applied = ScenarioEngine.Apply(readings, specs, zone);
        var baseline = CostCalculator.Calculate(readings, assignments, zone, stored.PeriodFrom, stored.PeriodTo);
        var projected = CostCalculator.Calculate(applied.Readings, assignments, zone, stored.PeriodFrom, stored.PeriodTo);
        var currency = baseline.Currency;
        decimal Round(decimal exact) => currency is { } c ? CostRounding.ToMinorUnits(exact, c) : 0m;
        ComparisonTotals Totals(CostBreakdown b) =>
            new(b.EnergyKwh, b.EnergyKwh - b.UnpricedEnergyKwh, b.UnpricedEnergyKwh, Round(b.ExactCost));

        var view = new ScenarioComparisonView(
            scenario.Id, scenario.Name, stored.Version, stored.ContentDigest, scenario.BuildingId, scenario.TimeZone,
            currency, FormatDate(stored.PeriodFrom), FormatDate(stored.PeriodTo), windowStart, windowEnd,
            readings.Count, Totals(baseline), Totals(projected),
            // Rounded from the exact difference, so it can differ by a minor unit from the rounded totals' difference.
            new ComparisonDifference(projected.EnergyKwh - baseline.EnergyKwh, Round(projected.ExactCost - baseline.ExactCost)),
            ScenarioComparison.Periods(baseline, projected)
                .Select(p => new PeriodComparisonView(p.TariffId, p.TariffName, p.Period, p.RatePerKwh,
                    p.BaselineEnergyKwh, p.ScenarioEnergyKwh, Round(p.BaselineExactCost), Round(p.ScenarioExactCost)))
                .ToList(),
            applied.Effects
                .Select(e =>
                {
                    var c = ToView(changes[e.Position]);
                    return new ChangeEffectView(e.Position, c.Kind, c.Days, c.Start, c.End, c.Percent, c.ShiftMinutes,
                        e.Readings, e.MatchedKwh, e.MovedKwh, e.RemovedKwh);
                })
                .ToList(),
            Assumptions);
        return Results.Ok(view);
    }

    private static async Task<ScenarioDetail?> LoadDetailAsync(
        GridWiseDbContext db, Guid organizationId, Guid scenarioId, int? version, CancellationToken ct)
    {
        var row = await db.Scenarios.AsNoTracking()
            .Where(s => s.OrganizationId == organizationId && s.Id == scenarioId)
            .Select(s => new
            {
                s.Id,
                s.Name,
                s.BuildingId,
                BuildingName = s.Building.Name,
                s.Building.TimeZone,
                s.LatestVersion,
                CreatedBy = new ScenarioActor(s.CreatedBy.Id, s.CreatedBy.DisplayName),
                s.CreatedAt,
                s.UpdatedAt,
            })
            .SingleOrDefaultAsync(ct);
        if (row is null)
        {
            return null;
        }
        var current = await LoadVersionAsync(db, organizationId, scenarioId, version ?? row.LatestVersion, ct);
        var versions = await db.ScenarioVersions.AsNoTracking()
            .Where(v => v.OrganizationId == organizationId && v.ScenarioId == scenarioId)
            .OrderByDescending(v => v.Version)
            .Select(v => new
            {
                v.Version,
                v.PeriodFrom,
                v.PeriodTo,
                v.Note,
                v.ContentDigest,
                CreatedBy = new ScenarioActor(v.CreatedBy.Id, v.CreatedBy.DisplayName),
                v.CreatedAt,
                ChangeCount = v.Changes.Count,
            })
            .ToListAsync(ct);
        return new ScenarioDetail(
            row.Id, row.Name, row.BuildingId, row.BuildingName, row.TimeZone, row.LatestVersion, row.CreatedBy,
            row.CreatedAt, row.UpdatedAt, current!,
            versions.Select(v => new ScenarioVersionSummary(v.Version, FormatDate(v.PeriodFrom), FormatDate(v.PeriodTo),
                v.Note, v.ContentDigest, v.CreatedBy, v.CreatedAt, v.ChangeCount)).ToList());
    }

    private static async Task<ScenarioVersionView?> LoadVersionAsync(
        GridWiseDbContext db, Guid organizationId, Guid scenarioId, int version, CancellationToken ct)
    {
        var v = await db.ScenarioVersions.AsNoTracking()
            .Include(x => x.Changes)
            .Include(x => x.CreatedBy)
            .SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.ScenarioId == scenarioId && x.Version == version, ct);
        return v is null
            ? null
            : new ScenarioVersionView(
                v.Version, FormatDate(v.PeriodFrom), FormatDate(v.PeriodTo), v.Note, v.ContentDigest,
                new ScenarioActor(v.CreatedBy.Id, v.CreatedBy.DisplayName), v.CreatedAt,
                v.Changes.OrderBy(c => c.Position).Select(ToView).ToList());
    }

    private static ScenarioChangeView ToView(ScenarioChange c) => new(
        c.Kind, TariffDays.ToNames(c.DaysMask), TariffRules.FormatTime(c.StartMinute), TariffRules.FormatTime(c.EndMinute),
        c.Percent, c.ShiftMinutes);

    private static IResult ScenarioNotFound(HttpContext http) => ApiErrors.NotFound(http, "Scenario not found.");

    private static IResult NameTaken(HttpContext http) =>
        ApiErrors.Conflict(http, "scenario_name_taken", "This building already has a scenario with that name.");

    private static IResult StaleVersion(HttpContext http) =>
        ApiErrors.Conflict(http, "stale_version", "Someone saved a newer version of this scenario. Reload it and try again.");

    internal static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static (DateTimeOffset CreatedAt, Guid Id)? ReadCursor(string value)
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

/// <summary>Log category for scenario saves (IDs, versions and counts only, never names or notes).</summary>
public sealed class ScenarioLog;

/// <summary>A validated period, change list and note, ready to store as a version.</summary>
public sealed record ScenarioContent(DateOnly From, DateOnly To, IReadOnlyList<ChangeSpec> Changes, string? Note, string Digest)
{
    public ScenarioVersion ToVersion(Scenario scenario, int version, Guid userId, DateTimeOffset now)
    {
        var stored = new ScenarioVersion
        {
            OrganizationId = scenario.OrganizationId,
            ScenarioId = scenario.Id,
            Version = version,
            PeriodFrom = From,
            PeriodTo = To,
            Note = Note,
            ContentDigest = Digest,
            CreatedByUserId = userId,
            CreatedAt = now,
        };
        for (var i = 0; i < Changes.Count; i++)
        {
            var c = Changes[i];
            stored.Changes.Add(new ScenarioChange
            {
                ScenarioVersionId = stored.Id,
                Position = i,
                Kind = c.Kind,
                DaysMask = c.DaysMask,
                StartMinute = c.StartMinute,
                EndMinute = c.EndMinute,
                Percent = c.Percent,
                ShiftMinutes = c.ShiftMinutes,
            });
        }
        return stored;
    }
}

/// <summary>Request field rules for scenarios; errors are keyed like the request (<c>changes[1].start</c>).</summary>
public static class ScenarioInput
{
    public static string? ReadName(string? value, Dictionary<string, string[]> errors)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            errors["name"] = ["Name is required."];
            return null;
        }
        if (name.Length > ScenarioRules.NameMaxLength)
        {
            errors["name"] = [$"Name must be at most {ScenarioRules.NameMaxLength} characters."];
        }
        else if (name.Any(char.IsControl))
        {
            errors["name"] = ["Name must not contain control characters."];
        }
        return name;
    }

    /// <summary>Period, changes and note; null when any of them is invalid (errors added).</summary>
    public static ScenarioContent? ReadContent(
        string? from, string? to, IReadOnlyList<ChangeRequest?>? changes, string? note, Dictionary<string, string[]> errors)
    {
        var before = errors.Count;
        var first = ReadDate(from, "from", errors);
        var last = ReadDate(to, "to", errors);
        if (first is { } f && last is { } l)
        {
            if (l < f)
            {
                errors["to"] = ["To must be on or after from."];
            }
            else if (l.DayNumber - f.DayNumber + 1 > ScenarioRules.MaxDays)
            {
                errors["to"] = [$"A scenario covers at most {ScenarioRules.MaxDays} days."];
            }
        }

        var specs = new List<ChangeSpec>();
        if (changes is null || changes.Count == 0)
        {
            errors["changes"] = ["Add at least one schedule change."];
        }
        else if (changes.Count > ScenarioRules.MaxChanges)
        {
            errors["changes"] = [$"A scenario has at most {ScenarioRules.MaxChanges} changes."];
        }
        else
        {
            var valid = true;
            for (var i = 0; i < changes.Count; i++)
            {
                var spec = ReadChange(changes[i], $"changes[{i}]", errors);
                valid &= spec is not null;
                specs.Add(spec ?? new ChangeSpec("", 0, 0, 0, 0, null));
            }
            if (valid)
            {
                foreach (var (a, b) in ScenarioRules.Overlaps(specs))
                {
                    errors[$"changes[{b}]"] = [$"This change overlaps change {a + 1}: windows on the same day must not overlap."];
                }
            }
        }

        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim().ReplaceLineEndings("\n");
        if (cleanNote is not null)
        {
            if (cleanNote.Length > ScenarioRules.NoteMaxLength)
            {
                errors["note"] = [$"Note must be at most {ScenarioRules.NoteMaxLength} characters."];
            }
            else if (cleanNote.Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
            {
                errors["note"] = ["Note must not contain control characters."];
            }
        }

        return errors.Count > before
            ? null
            : new ScenarioContent(first!.Value, last!.Value, specs, cleanNote, ScenarioRules.Digest(first.Value, last.Value, specs));
    }

    private static ChangeSpec? ReadChange(ChangeRequest? request, string prefix, Dictionary<string, string[]> errors)
    {
        if (request is null)
        {
            errors[prefix] = ["Change is required."];
            return null;
        }
        var problems = new Dictionary<string, string>();
        var mask = request.Days is null ? null : TariffDays.ToMask(request.Days);
        if (mask is null)
        {
            problems["days"] = "Days must list at least one of mon, tue, wed, thu, fri, sat, sun, each once.";
        }
        var start = TariffRules.ParseTime(request.Start, allowEndOfDay: false);
        if (start is null)
        {
            problems["start"] = "Start must be a time HH:mm on a quarter hour, 00:00–23:45.";
        }
        var end = TariffRules.ParseTime(request.End, allowEndOfDay: true);
        if (end is null)
        {
            problems["end"] = "End must be a time HH:mm on a quarter hour, 00:15–24:00.";
        }
        if (request.Percent is null)
        {
            problems["percent"] = "Percent is required.";
        }

        var spec = new ChangeSpec(request.Kind ?? "", mask ?? 0, start ?? 0, end ?? 0, request.Percent ?? 0, request.ShiftMinutes);
        foreach (var (field, message) in ScenarioRules.ChangeProblems(spec))
        {
            // Parsing problems are clearer than the rule they make fail.
            problems.TryAdd(field, message);
        }
        if (request.Kind is null)
        {
            problems["kind"] = $"Kind is required: one of {string.Join(", ", ScenarioRules.Kinds)}.";
        }
        if (start is null || end is null)
        {
            if (problems.TryGetValue("end", out var endProblem) && endProblem == "End must be after start.")
            {
                problems.Remove("end");
            }
            if (spec.Kind == ScenarioRules.ShiftLoad && problems.GetValueOrDefault("shiftMinutes")?.StartsWith("The shifted", StringComparison.Ordinal) == true)
            {
                problems.Remove("shiftMinutes");
            }
        }
        foreach (var (field, message) in problems)
        {
            errors[$"{prefix}.{field}"] = [message];
        }
        return problems.Count == 0 ? spec : null;
    }

    private static DateOnly? ReadDate(string? value, string field, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrEmpty(value))
        {
            errors[field] = [$"{char.ToUpperInvariant(field[0])}{field[1..]} is required."];
            return null;
        }
        var date = TariffEndpoints.ParseDate(value);
        if (date is null)
        {
            errors[field] = ["Use a local date YYYY-MM-DD between 2000-01-01 and 2100-12-31."];
        }
        return date;
    }
}
