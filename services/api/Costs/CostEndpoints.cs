using System.Globalization;
using GridWise.Api.Data;
using GridWise.Api.Http;
using GridWise.Api.Identity;
using GridWise.Api.Tariffs;
using Microsoft.EntityFrameworkCore;

namespace GridWise.Api.Costs;

public sealed record CostTotalsView(
    decimal EnergyKwh, decimal PricedEnergyKwh, decimal UnpricedEnergyKwh, decimal Cost, int Readings, int UnpricedReadings);

public sealed record PeriodCostView(
    Guid TariffId, string TariffName, string Period, decimal RatePerKwh, decimal EnergyKwh, decimal Cost, int Readings);

public sealed record DayCostView(string Date, decimal EnergyKwh, decimal Cost, decimal UnpricedEnergyKwh, int Readings);

public sealed record MeterCostView(
    Guid MeterId, string Serial, string Kind, int IntervalMinutes,
    decimal EnergyKwh, decimal Cost, decimal UnpricedEnergyKwh, int Readings, int ExpectedReadings);

public sealed record BuildingCostView(
    Guid BuildingId,
    string TimeZone,
    string? Currency,
    string From,
    string To,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    CostTotalsView Totals,
    IReadOnlyList<PeriodCostView> Periods,
    IReadOnlyList<DayCostView> Days,
    IReadOnlyList<MeterCostView> Meters);

/// <summary>
/// Energy cost of a building over building-local dates, priced with the
/// tariffs assigned to it. Analysts and above can read costs, like tariffs.
/// </summary>
public static class CostEndpoints
{
    /// <summary>A quarter of 5-minute readings is about 26,500 per meter, still fine to price in memory.</summary>
    public const int MaxDays = 92;

    public static IEndpointRouteBuilder MapCostEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/v1/organizations/{organizationId:guid}/buildings/{buildingId:guid}/costs", GetCostsAsync)
            .RequireAuthorization();
        return routes;
    }

    private static async Task<IResult> GetCostsAsync(
        Guid organizationId, Guid buildingId, string? from, string? to,
        HttpContext http, OrganizationAccess access, GridWiseDbContext db, CancellationToken ct)
    {
        var (decision, _) = await access.CheckAsync(http.User, organizationId, OrganizationRole.Analyst, ct);
        if (decision != AccessDecision.Granted)
        {
            return decision.ToError(http);
        }

        var errors = new Dictionary<string, string[]>();
        var first = ReadDate(from, "from", errors);
        var last = ReadDate(to, "to", errors);
        if (first is { } f && last is { } l)
        {
            if (l < f)
            {
                errors["to"] = ["To must be on or after from."];
            }
            else if (l.DayNumber - f.DayNumber + 1 > MaxDays)
            {
                errors["to"] = [$"A report covers at most {MaxDays} days."];
            }
        }
        if (errors.Count > 0)
        {
            return ApiErrors.Validation(http, errors);
        }

        var building = await db.Buildings.AsNoTracking()
            .Where(b => b.OrganizationId == organizationId && b.Id == buildingId)
            .Select(b => new { b.Id, b.TimeZone })
            .SingleOrDefaultAsync(ct);
        if (building is null)
        {
            return ApiErrors.NotFound(http, "Building not found.");
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(building.TimeZone);
        var windowStart = LocalDays.StartOf(first!.Value, zone);
        var windowEnd = LocalDays.StartOf(last!.Value.AddDays(1), zone);

        var meters = await db.Meters.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId && m.BuildingId == buildingId)
            .OrderBy(m => m.Serial)
            .Select(m => new { m.Id, m.Serial, m.Kind, m.IntervalMinutes })
            .ToListAsync(ct);
        var meterIds = meters.Select(m => m.Id).ToList();

        var readings = await db.MeterReadings.AsNoTracking()
            .Where(r => r.OrganizationId == organizationId && meterIds.Contains(r.MeterId)
                && r.ReadingStart >= windowStart && r.ReadingStart < windowEnd)
            .Select(r => new CostReading(r.MeterId, r.ReadingStart, r.EnergyKwh))
            .ToListAsync(ct);

        var assignments = await db.BuildingTariffs.AsNoTracking()
            .Where(a => a.OrganizationId == organizationId && a.BuildingId == buildingId)
            .Include(a => a.Tariff).ThenInclude(t => t.Periods)
            .ToListAsync(ct);

        var breakdown = CostCalculator.Calculate(readings, assignments, zone, first.Value, last.Value);
        decimal Round(decimal exact) => breakdown.Currency is { } currency ? CostRounding.ToMinorUnits(exact, currency) : 0m;

        var byMeter = breakdown.Meters.ToDictionary(m => m.MeterId);
        var window = windowEnd - windowStart;
        var view = new BuildingCostView(
            building.Id,
            building.TimeZone,
            breakdown.Currency,
            FormatDate(first.Value),
            FormatDate(last.Value),
            windowStart,
            windowEnd,
            new CostTotalsView(
                breakdown.EnergyKwh,
                breakdown.EnergyKwh - breakdown.UnpricedEnergyKwh,
                breakdown.UnpricedEnergyKwh,
                Round(breakdown.ExactCost),
                breakdown.Readings,
                breakdown.UnpricedReadings),
            breakdown.Periods
                .Select(p => new PeriodCostView(p.TariffId, p.TariffName, p.Period, p.RatePerKwh, p.EnergyKwh, Round(p.ExactCost), p.Readings))
                .ToList(),
            breakdown.Days
                .Select(d => new DayCostView(FormatDate(d.Date), d.EnergyKwh, Round(d.ExactCost), d.UnpricedEnergyKwh, d.Readings))
                .ToList(),
            meters
                .Select(m =>
                {
                    var totals = byMeter.GetValueOrDefault(m.Id);
                    return new MeterCostView(
                        m.Id, m.Serial, m.Kind, m.IntervalMinutes,
                        totals?.EnergyKwh ?? 0m, Round(totals?.ExactCost ?? 0m), totals?.UnpricedEnergyKwh ?? 0m,
                        totals?.Readings ?? 0, (int)(window.Ticks / TimeSpan.FromMinutes(m.IntervalMinutes).Ticks));
                })
                .ToList());

        return Results.Ok(view);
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

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
