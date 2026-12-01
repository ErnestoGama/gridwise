using System.Globalization;
using GridWise.Api.Data;
using GridWise.Api.Http;
using GridWise.Api.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GridWise.Api.Tariffs;

public sealed record TariffPeriodRequest(string? Name, string?[]? Days, string? Start, string? End, decimal? RatePerKwh);

public sealed record CreateTariffRequest(string? Name, string? Currency, TariffPeriodRequest?[]? Periods);

public sealed record CreateAssignmentRequest(Guid? TariffId, string? EffectiveFrom);

public sealed record TariffPeriodView(string Name, IReadOnlyList<string> Days, string Start, string End, decimal RatePerKwh);

public sealed record TariffSummaryView(Guid Id, string Name, string Currency, int PeriodCount, DateTimeOffset CreatedAt);

public sealed record TariffView(
    Guid Id, string Name, string Currency, IReadOnlyList<TariffPeriodView> Periods, DateTimeOffset CreatedAt);

public sealed record AssignmentView(
    Guid Id, Guid BuildingId, Guid TariffId, string TariffName, string Currency, string EffectiveFrom, DateTimeOffset CreatedAt);

/// <summary>
/// Tariffs and their assignment to buildings. Analysts and above can read;
/// only admins create tariffs or assign them. Tariffs cannot be edited:
/// changing prices means creating a new tariff and assigning it from a later date.
/// </summary>
public static class TariffEndpoints
{
    private static readonly DateOnly MinEffectiveFrom = new(2000, 1, 1);
    private static readonly DateOnly MaxEffectiveFrom = new(2100, 12, 31);

    public static IEndpointRouteBuilder MapTariffEndpoints(this IEndpointRouteBuilder routes)
    {
        var org = routes.MapGroup("/v1/organizations/{organizationId:guid}").RequireAuthorization();

        org.MapGet("/tariffs", ListTariffsAsync);
        org.MapPost("/tariffs", CreateTariffAsync);
        org.MapGet("/tariffs/{tariffId:guid}", GetTariffAsync);
        org.MapGet("/buildings/{buildingId:guid}/tariff-assignments", ListAssignmentsAsync);
        org.MapPost("/buildings/{buildingId:guid}/tariff-assignments", CreateAssignmentAsync);

        return routes;
    }

    private static async Task<IResult> ListTariffsAsync(
        Guid organizationId, int? limit, string? cursor,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        var (size, after) = Paging.Read(limit, cursor, errors);
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        var query = db.Tariffs.Where(t => t.OrganizationId == organizationId);
        if (after is not null)
        {
            query = query.Where(t => string.Compare(t.Name, after) > 0);
        }
        var rows = await query
            .OrderBy(t => t.Name)
            .Take(size + 1)
            .Select(t => new TariffSummaryView(t.Id, t.Name, t.Currency, t.Periods.Count, t.CreatedAt))
            .ToListAsync(ct);

        return Results.Ok(Paging.Build(rows, size, t => t.Name));
    }

    private static async Task<IResult> GetTariffAsync(
        Guid organizationId, Guid tariffId,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var tariff = await db.Tariffs.AsNoTracking()
            .Include(t => t.Periods)
            .SingleOrDefaultAsync(t => t.OrganizationId == organizationId && t.Id == tariffId, ct);
        return tariff is null ? ApiErrors.NotFound(http, "Tariff not found.") : Results.Ok(ToView(tariff));
    }

    private static async Task<IResult> CreateTariffAsync(
        Guid organizationId, CreateTariffRequest request,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, ILoggerFactory logs, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Admin, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var (errors, periods) = Validate(request);
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        var name = request.Name!.Trim();
        if (await db.Tariffs.AnyAsync(t => t.OrganizationId == organizationId && t.Name == name, ct))
        {
            return TariffNameTaken(http);
        }

        var tariff = new Tariff { OrganizationId = organizationId, Name = name, Currency = request.Currency! };
        for (var i = 0; i < periods.Count; i++)
        {
            var p = periods[i];
            tariff.Periods.Add(new TariffPeriod
            {
                TariffId = tariff.Id,
                Position = i,
                Name = p.Name,
                DaysMask = p.DaysMask,
                StartMinute = p.StartMinute,
                EndMinute = p.EndMinute,
                RatePerKwh = p.RatePerKwh,
            });
        }
        db.Tariffs.Add(tariff);
        if (!await TrySaveAsync(db, ct))
        {
            return TariffNameTaken(http);
        }

        logs.CreateLogger("GridWise.Tariffs").LogInformation(
            "Tariff {TariffId} created in organization {OrganizationId} with {PeriodCount} periods",
            tariff.Id, organizationId, tariff.Periods.Count);
        return Results.Created($"/v1/organizations/{organizationId}/tariffs/{tariff.Id}", ToView(tariff));
    }

    private static async Task<IResult> ListAssignmentsAsync(
        Guid organizationId, Guid buildingId,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }
        if (!await db.Buildings.AnyAsync(b => b.OrganizationId == organizationId && b.Id == buildingId, ct))
        {
            return ApiErrors.NotFound(http, "Building not found.");
        }

        var rows = await db.BuildingTariffs
            .Where(a => a.OrganizationId == organizationId && a.BuildingId == buildingId)
            .OrderByDescending(a => a.EffectiveFrom)
            .Select(a => new { a.Id, a.BuildingId, a.TariffId, a.Tariff.Name, a.Tariff.Currency, a.EffectiveFrom, a.CreatedAt })
            .ToListAsync(ct);

        return Results.Ok(new
        {
            items = rows.Select(a => new AssignmentView(
                a.Id, a.BuildingId, a.TariffId, a.Name, a.Currency, FormatDate(a.EffectiveFrom), a.CreatedAt)),
        });
    }

    private static async Task<IResult> CreateAssignmentAsync(
        Guid organizationId, Guid buildingId, CreateAssignmentRequest request,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Admin, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }
        if (!await db.Buildings.AnyAsync(b => b.OrganizationId == organizationId && b.Id == buildingId, ct))
        {
            return ApiErrors.NotFound(http, "Building not found.");
        }

        var errors = new Dictionary<string, string[]>();
        var effectiveFrom = ParseDate(request.EffectiveFrom);
        if (string.IsNullOrEmpty(request.EffectiveFrom))
        {
            errors["effectiveFrom"] = ["Effective date is required."];
        }
        else if (effectiveFrom is null)
        {
            errors["effectiveFrom"] = ["Effective date must be a date (YYYY-MM-DD) between 2000-01-01 and 2100-12-31."];
        }

        // A tariff from another organization is reported exactly like a missing one.
        var tariff = request.TariffId is { } tariffId
            ? await db.Tariffs.Where(t => t.OrganizationId == organizationId && t.Id == tariffId)
                .Select(t => new { t.Id, t.Name, t.Currency })
                .SingleOrDefaultAsync(ct)
            : null;
        if (request.TariffId is null || request.TariffId == Guid.Empty)
        {
            errors["tariffId"] = ["Tariff is required."];
        }
        else if (tariff is null)
        {
            errors["tariffId"] = ["Tariff not found."];
        }
        else
        {
            // One currency per building keeps cost reports summable across tariff changes.
            var otherCurrency = await db.BuildingTariffs
                .Where(a => a.OrganizationId == organizationId && a.BuildingId == buildingId && a.Tariff.Currency != tariff.Currency)
                .Select(a => a.Tariff.Currency)
                .FirstOrDefaultAsync(ct);
            if (otherCurrency is not null)
            {
                errors["tariffId"] = [$"This building's tariffs are priced in {otherCurrency}; the tariff uses {tariff.Currency}."];
            }
        }
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        if (await db.BuildingTariffs.AnyAsync(a => a.BuildingId == buildingId && a.EffectiveFrom == effectiveFrom!.Value, ct))
        {
            return AssignmentExists(http);
        }

        var assignment = new BuildingTariff
        {
            OrganizationId = organizationId,
            BuildingId = buildingId,
            TariffId = tariff!.Id,
            EffectiveFrom = effectiveFrom!.Value,
        };
        db.BuildingTariffs.Add(assignment);
        if (!await TrySaveAsync(db, ct))
        {
            return AssignmentExists(http);
        }

        return Results.Created(
            $"/v1/organizations/{organizationId}/buildings/{buildingId}/tariff-assignments",
            new AssignmentView(assignment.Id, buildingId, tariff.Id, tariff.Name, tariff.Currency,
                FormatDate(assignment.EffectiveFrom), assignment.CreatedAt));
    }

    /// <summary>Field errors keyed like <c>periods[2].start</c>, plus the parsed periods when there are none.</summary>
    internal static (Dictionary<string, string[]> Errors, IReadOnlyList<PeriodSpec> Periods) Validate(CreateTariffRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            errors["name"] = ["Name is required."];
        }
        else if (name.Length > Tariff.NameMaxLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"Name must be at most {Tariff.NameMaxLength} printable characters."];
        }

        if (string.IsNullOrEmpty(request.Currency))
        {
            errors["currency"] = ["Currency is required."];
        }
        else if (!TariffRules.Currencies.ContainsKey(request.Currency))
        {
            errors["currency"] = [$"Currency must be one of: {string.Join(", ", TariffRules.Currencies.Keys.Order(StringComparer.Ordinal))}."];
        }

        var periods = new List<PeriodSpec>();
        if (request.Periods is not { Length: > 0 } items)
        {
            errors["periods"] = ["At least one period is required."];
            return (errors, periods);
        }
        if (items.Length > Tariff.MaxPeriods)
        {
            errors["periods"] = [$"A tariff has at most {Tariff.MaxPeriods} periods."];
            return (errors, periods);
        }

        for (var i = 0; i < items.Length; i++)
        {
            if (ValidatePeriod(items[i], $"periods[{i}]", errors) is { } spec)
            {
                periods.Add(spec);
            }
        }

        // Coverage is only meaningful once every period parsed.
        if (periods.Count == items.Length && TariffRules.CoverageProblems(periods) is { Count: > 0 } problems)
        {
            errors["periods"] = [.. problems];
        }
        return (errors, periods);
    }

    private static PeriodSpec? ValidatePeriod(TariffPeriodRequest? item, string prefix, Dictionary<string, string[]> errors)
    {
        if (item is null)
        {
            errors[prefix] = ["Period is required."];
            return null;
        }
        var before = errors.Count;

        var name = item.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            errors[$"{prefix}.name"] = ["Name is required."];
        }
        else if (name.Length > TariffPeriod.NameMaxLength || name.Any(char.IsControl))
        {
            errors[$"{prefix}.name"] = [$"Name must be at most {TariffPeriod.NameMaxLength} printable characters."];
        }

        var mask = item.Days is null ? null : TariffDays.ToMask(item.Days);
        if (mask is null)
        {
            errors[$"{prefix}.days"] = [$"Days must list each of {string.Join(", ", TariffDays.Names)} at most once, and at least one."];
        }

        var start = TariffRules.ParseTime(item.Start, allowEndOfDay: false);
        var end = TariffRules.ParseTime(item.End, allowEndOfDay: true);
        if (start is null)
        {
            errors[$"{prefix}.start"] = ["Start must be a local time HH:mm on a quarter hour, from 00:00 to 23:45."];
        }
        if (end is null)
        {
            errors[$"{prefix}.end"] = ["End must be a local time HH:mm on a quarter hour, from 00:15 to 24:00."];
        }
        else if (start is not null && end <= start)
        {
            errors[$"{prefix}.end"] = ["End must be after start; split periods that run past midnight in two."];
        }

        if (item.RatePerKwh is not { } rate)
        {
            errors[$"{prefix}.ratePerKwh"] = ["Rate per kWh is required."];
        }
        else if (!TariffRules.IsValidRate(rate))
        {
            errors[$"{prefix}.ratePerKwh"] = [$"Rate per kWh must be between 0 and {TariffRules.MaxRatePerKwh} with at most {TariffRules.RateScale} decimals."];
        }

        return errors.Count == before
            ? new PeriodSpec(name!, mask!.Value, start!.Value, end!.Value, item.RatePerKwh!.Value)
            : null;
    }

    internal static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        && date >= MinEffectiveFrom && date <= MaxEffectiveFrom
            ? date
            : null;

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static TariffView ToView(Tariff tariff) => new(
        tariff.Id, tariff.Name, tariff.Currency,
        tariff.Periods.OrderBy(p => p.Position)
            .Select(p => new TariffPeriodView(
                p.Name, TariffDays.ToNames(p.DaysMask),
                TariffRules.FormatTime(p.StartMinute), TariffRules.FormatTime(p.EndMinute), p.RatePerKwh))
            .ToList(),
        tariff.CreatedAt);

    private static async Task<bool> TrySaveAsync(GridWiseDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private static IResult TariffNameTaken(HttpContext http) =>
        ApiErrors.Conflict(http, "tariff_name_taken", "A tariff with this name already exists in the organization.");

    private static IResult AssignmentExists(HttpContext http) =>
        ApiErrors.Conflict(http, "tariff_assignment_exists", "The building already has a tariff starting on this date.");
}
