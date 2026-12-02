using GridWise.Api.Costs;
using GridWise.Api.Seeding;
using GridWise.Api.Tariffs;

namespace GridWise.Api.Tests;

public sealed class CostCalculatorTests
{
    private static readonly TimeZoneInfo Madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private static readonly Guid Main = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Hvac = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private static BuildingTariff Assignment(string tariffName, DateOnly effectiveFrom, string currency = "EUR")
    {
        var seeded = DemoSeeder.Tariffs.SingleOrDefault(t => t.Name == tariffName);
        var specs = seeded.Periods ?? [new PeriodSpec("flat", TariffDays.AllDays, 0, TariffRules.MinutesPerDay, 0.1m)];
        var tariff = new Tariff { Name = tariffName, Currency = seeded.Currency ?? currency };
        for (var i = 0; i < specs.Length; i++)
        {
            var p = specs[i];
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
        return new BuildingTariff { TariffId = tariff.Id, Tariff = tariff, EffectiveFrom = effectiveFrom };
    }

    private static readonly BuildingTariff HarborTou = Assignment("Harbor Time-of-Use 2026", new DateOnly(2026, 1, 1));
    private static readonly BuildingTariff LanternNight = Assignment("Lantern Night Saver 2026", new DateOnly(2026, 1, 1));

    private static CostReading At(string utc, decimal kwh, Guid? meter = null) =>
        new(meter ?? Main, DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture), kwh);

    private static DateOnly Date(int month, int day, int year = 2026) => new(year, month, day);

    [Fact]
    public void The_same_utc_hour_is_priced_by_the_building_wall_clock_across_dst()
    {
        // 08:00 UTC is 09:00 CET (shoulder) before the spring change and 10:00 CEST (peak) after it.
        var result = CostCalculator.Calculate(
            [At("2026-03-23T08:00:00Z", 2.000m), At("2026-03-30T08:00:00Z", 2.000m)],
            [HarborTou], Madrid, Date(3, 23), Date(3, 30));

        Assert.Equal("EUR", result.Currency);
        Assert.Equal(4.000m, result.EnergyKwh);
        Assert.Equal(0.2628m + 0.4472m, result.ExactCost);
        Assert.Equal(["shoulder", "peak"], result.Periods.Select(p => p.Period));
        Assert.Equal([0.1314m, 0.2236m], result.Periods.Select(p => p.RatePerKwh));
        Assert.Equal(8, result.Days.Count);
        Assert.Equal(0.2628m, result.Days[0].ExactCost);
        Assert.Equal(0.4472m, result.Days[7].ExactCost);
        Assert.All(result.Days.Skip(1).Take(6), d => Assert.Equal(0, d.Readings));
    }

    [Fact]
    public void The_repeated_autumn_hour_is_priced_twice()
    {
        // 00:15Z is 01:15 BST and 01:15Z is 01:15 GMT on 2026-10-25: both in the 00:30–07:30 night band.
        var result = CostCalculator.Calculate(
            [At("2026-10-25T00:15:00Z", 1.000m), At("2026-10-25T01:15:00Z", 1.000m)],
            [LanternNight], London, Date(10, 25), Date(10, 25));

        var night = Assert.Single(result.Periods);
        Assert.Equal("night", night.Period);
        Assert.Equal(2, night.Readings);
        Assert.Equal(0.2684m, result.ExactCost);
        Assert.Equal("GBP", result.Currency);
    }

    [Fact]
    public void Readings_belong_to_the_local_date_and_other_dates_are_ignored()
    {
        // 22:00Z on 15 June is 00:00 on 16 June in Madrid.
        var readings = new[] { At("2026-06-15T21:45:00Z", 1.000m), At("2026-06-15T22:00:00Z", 5.000m) };

        var monday = CostCalculator.Calculate(readings, [HarborTou], Madrid, Date(6, 15), Date(6, 15));
        var both = CostCalculator.Calculate(readings, [HarborTou], Madrid, Date(6, 15), Date(6, 16));

        Assert.Equal(1, monday.Readings);
        Assert.Equal(1.000m, monday.EnergyKwh);
        Assert.Equal([1.000m, 5.000m], both.Days.Select(d => d.EnergyKwh));
    }

    [Fact]
    public void Bands_with_the_same_name_and_price_are_one_line_in_tariff_order()
    {
        // 11:00 and 19:00 local are both peak; 07:00 local is valley, listed first like in the tariff.
        var result = CostCalculator.Calculate(
            [At("2026-06-15T09:00:00Z", 1.000m), At("2026-06-15T17:00:00Z", 3.000m), At("2026-06-15T05:00:00Z", 2.000m, Hvac)],
            [HarborTou], Madrid, Date(6, 15), Date(6, 15));

        Assert.Equal(["valley", "peak"], result.Periods.Select(p => p.Period));
        var peak = result.Periods[1];
        Assert.Equal(2, peak.Readings);
        Assert.Equal(4.000m, peak.EnergyKwh);
        Assert.Equal(0.8944m, peak.ExactCost);
        Assert.Equal([Main, Hvac], result.Meters.Select(m => m.MeterId));
        Assert.Equal(0.1642m, result.Meters[1].ExactCost);
    }

    [Fact]
    public void A_new_assignment_prices_readings_from_its_local_date()
    {
        var flat = Assignment("Harbor Flat", Date(7, 1));
        var result = CostCalculator.Calculate(
            [At("2026-06-30T21:30:00Z", 1.000m), At("2026-06-30T22:00:00Z", 1.000m)],
            [flat, HarborTou], Madrid, Date(6, 30), Date(7, 1));

        Assert.Equal(["Harbor Time-of-Use 2026", "Harbor Flat"], result.Periods.Select(p => p.TariffName));
        Assert.Equal([0.0821m, 0.1m], result.Periods.Select(p => p.ExactCost));
        Assert.Equal([flat.TariffId], result.Periods.Skip(1).Select(p => p.TariffId));
    }

    [Fact]
    public void Readings_before_the_first_assignment_are_unpriced_not_free()
    {
        var result = CostCalculator.Calculate(
            [At("2025-12-31T12:00:00Z", 4.000m), At("2026-01-01T06:00:00Z", 1.000m)],
            [HarborTou], Madrid, Date(12, 31, 2025), Date(1, 1));

        Assert.Equal(5.000m, result.EnergyKwh);
        Assert.Equal(4.000m, result.UnpricedEnergyKwh);
        Assert.Equal(1, result.UnpricedReadings);
        Assert.Equal(4.000m, result.Days[0].UnpricedEnergyKwh);
        Assert.Equal(0m, result.Days[0].ExactCost);
        Assert.Equal(0.0821m, result.ExactCost);
        Assert.Equal(4.000m, Assert.Single(result.Meters).UnpricedEnergyKwh);
    }

    [Fact]
    public void Without_any_assignment_there_is_no_currency_and_everything_is_unpriced()
    {
        var result = CostCalculator.Calculate([At("2026-06-15T12:00:00Z", 2.500m)], [], Madrid, Date(6, 15), Date(6, 15));

        Assert.Null(result.Currency);
        Assert.Empty(result.Periods);
        Assert.Equal(2.500m, result.UnpricedEnergyKwh);
        Assert.Equal(0m, result.ExactCost);
    }

    [Fact]
    public void Costs_stay_exact_until_rounded()
    {
        // 0.001 kWh at 0.000001 per kWh is far below a cent but is kept.
        var tiny = Assignment("Tiny", Date(1, 1));
        tiny.Tariff.Periods[0].RatePerKwh = 0.000001m;
        var result = CostCalculator.Calculate(
            Enumerable.Range(0, 3).Select(i => At($"2026-06-15T0{i}:00:00Z", 0.001m)),
            [tiny], Madrid, Date(6, 15), Date(6, 15));

        Assert.Equal(0.000000003m, result.ExactCost);
        Assert.Equal(0m, CostRounding.ToMinorUnits(result.ExactCost, "EUR"));
    }

    [Theory]
    [InlineData(0.125, "EUR", 0.13)]
    [InlineData(0.124999, "EUR", 0.12)]
    [InlineData(1.0157, "EUR", 1.02)]
    [InlineData(12.5, "JPY", 13)]
    [InlineData(12.4999, "JPY", 12)]
    [InlineData(780.5, "COP", 780.5)]
    public void Rounding_is_half_away_from_zero_to_the_minor_unit(double exact, string currency, double expected) =>
        Assert.Equal((decimal)expected, CostRounding.ToMinorUnits((decimal)exact, currency));

    [Fact]
    public void Mixed_currencies_and_reversed_ranges_are_refused()
    {
        var usd = Assignment("Dollar Flat", Date(7, 1), "USD");
        Assert.Throws<ArgumentException>(() => CostCalculator.Calculate([], [HarborTou, usd], Madrid, Date(6, 1), Date(6, 2)));
        Assert.Throws<ArgumentException>(() => CostCalculator.Calculate([], [HarborTou], Madrid, Date(6, 2), Date(6, 1)));
    }

    [Fact]
    public void A_local_day_starts_at_local_midnight_or_the_first_time_after_a_skipped_midnight()
    {
        Assert.Equal(DateTimeOffset.Parse("2026-03-28T23:00:00Z"), LocalDays.StartOf(Date(3, 29), Madrid));
        Assert.Equal(DateTimeOffset.Parse("2026-03-29T22:00:00Z"), LocalDays.StartOf(Date(3, 30), Madrid));

        // Chile moves its clocks from 00:00 to 01:00 on the first Sunday of September.
        var santiago = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
        Assert.Equal(DateTimeOffset.Parse("2026-09-06T04:00:00Z"), LocalDays.StartOf(Date(9, 6), santiago));
        Assert.Equal(DateTimeOffset.Parse("2026-09-05T04:00:00Z"), LocalDays.StartOf(Date(9, 5), santiago));
    }
}
