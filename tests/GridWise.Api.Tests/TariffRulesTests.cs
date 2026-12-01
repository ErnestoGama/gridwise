using System.Globalization;
using GridWise.Api.Data;
using GridWise.Api.Migrations;
using GridWise.Api.Seeding;
using GridWise.Api.Sites;
using GridWise.Api.Tariffs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace GridWise.Api.Tests;

public sealed class TariffRulesTests
{
    private const int Weekdays = 0b001_1111;
    private const int Weekend = 0b110_0000;

    [Theory]
    [InlineData("00:00", false, 0)]
    [InlineData("07:45", false, 465)]
    [InlineData("23:45", false, 1425)]
    [InlineData("24:00", true, 1440)]
    [InlineData("24:00", false, null)]
    [InlineData("07:40", false, null)]
    [InlineData("7:45", false, null)]
    [InlineData("24:15", true, null)]
    [InlineData("12:60", false, null)]
    [InlineData("+1:00", false, null)]
    [InlineData("", false, null)]
    [InlineData(null, false, null)]
    public void Times_are_quarter_hours_and_only_an_end_may_be_24_00(string? value, bool endOfDay, int? expected) =>
        Assert.Equal(expected, TariffRules.ParseTime(value, endOfDay));

    [Theory]
    [InlineData("0", true)]
    [InlineData("0.123456", true)]
    [InlineData("1000", true)]
    [InlineData("0.1234567", false)]
    [InlineData("-0.000001", false)]
    [InlineData("1000.000001", false)]
    public void Rates_are_exact_with_at_most_six_decimals(string rate, bool expected) =>
        Assert.Equal(expected, TariffRules.IsValidRate(decimal.Parse(rate, CultureInfo.InvariantCulture)));

    [Fact]
    public void Day_names_map_to_a_monday_first_mask_and_back()
    {
        Assert.Equal(Weekdays, TariffDays.ToMask(["mon", "tue", "wed", "thu", "fri"]));
        Assert.Equal(new[] { "sat", "sun" }, TariffDays.ToNames(Weekend));
        Assert.Equal(1 << 6, TariffDays.Bit(DayOfWeek.Sunday));
        Assert.Null(TariffDays.ToMask([]));
        Assert.Null(TariffDays.ToMask(["mon", "mon"]));
        Assert.Null(TariffDays.ToMask(["Mon"]));
        Assert.Null(TariffDays.ToMask([null]));
    }

    [Fact]
    public void Every_demo_tariff_covers_the_whole_week()
    {
        foreach (var tariff in DemoSeeder.Tariffs)
        {
            Assert.Empty(TariffRules.CoverageProblems(tariff.Periods));
            Assert.True(TariffRules.Currencies.ContainsKey(tariff.Currency));
            Assert.All(tariff.Periods, p => Assert.True(TariffRules.IsValidRate(p.RatePerKwh)));
        }
    }

    [Fact]
    public void Coverage_reports_gaps_per_day_as_ranges()
    {
        var problems = TariffRules.CoverageProblems(
        [
            new("day", TariffDays.AllDays, 8 * 60, 24 * 60, 0.2m),
            new("night", Weekdays, 0, 7 * 60, 0.1m),
        ]);

        Assert.Equal(
        new[]
        {
            "Monday 07:00–08:00 has no period.",
            "Tuesday 07:00–08:00 has no period.",
            "Wednesday 07:00–08:00 has no period.",
            "Thursday 07:00–08:00 has no period.",
            "Friday 07:00–08:00 has no period.",
            "Saturday 00:00–08:00 has no period.",
            "Sunday 00:00–08:00 has no period.",
        }, problems);
    }

    [Fact]
    public void Coverage_reports_each_overlapping_pair_once_per_day()
    {
        var problems = TariffRules.CoverageProblems(
        [
            new("all", TariffDays.AllDays, 0, 24 * 60, 0.2m),
            new("peak", TariffDays.Bit(DayOfWeek.Wednesday), 10 * 60, 14 * 60, 0.3m),
        ]);

        Assert.Equal(new[] { "Periods 0 and 1 overlap on Wednesday at 10:00." }, problems);
    }

    [Fact]
    public void Coverage_problems_are_capped()
    {
        var problems = TariffRules.CoverageProblems([new("tiny", Weekdays, 0, 15, 0.1m)], maxProblems: 3);
        Assert.Equal(3, problems.Count);
    }

    [Theory]
    [InlineData("2026-03-02T07:59:00", "valley")] // Monday
    [InlineData("2026-03-02T08:00:00", "shoulder")]
    [InlineData("2026-03-02T13:45:00", "peak")]
    [InlineData("2026-03-02T23:59:00", "valley")]
    [InlineData("2026-03-07T12:00:00", "valley")] // Saturday
    public void Periods_are_found_by_local_day_and_time(string local, string expected)
    {
        var periods = Stored(DemoSeeder.Tariffs[0].Periods);
        Assert.Equal(expected, TariffSchedule.PeriodAt(periods, DateTime.Parse(local, CultureInfo.InvariantCulture)).Name);
    }

    [Fact]
    public void Instants_are_priced_on_the_buildings_wall_clock_across_dst()
    {
        var periods = Stored(DemoSeeder.Tariffs[0].Periods);
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");

        // Monday 2026-03-30 08:00 UTC is 10:00 CEST (peak); in winter the same UTC time is 09:00 CET (shoulder).
        Assert.Equal("peak", TariffSchedule.PeriodAt(periods, DateTimeOffset.Parse("2026-03-30T08:00:00Z", CultureInfo.InvariantCulture), madrid).Name);
        Assert.Equal("shoulder", TariffSchedule.PeriodAt(periods, DateTimeOffset.Parse("2026-03-23T08:00:00Z", CultureInfo.InvariantCulture), madrid).Name);
    }

    [Fact]
    public void An_incomplete_schedule_is_refused_rather_than_priced_at_zero()
    {
        var periods = Stored([new PeriodSpec("day", TariffDays.AllDays, 8 * 60, 24 * 60, 0.2m)]);
        Assert.Throws<InvalidOperationException>(() =>
            TariffSchedule.PeriodAt(periods, new DateTime(2026, 3, 2, 3, 0, 0, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void The_assignment_in_force_is_the_latest_one_starting_on_or_before_the_date()
    {
        var first = new BuildingTariff { EffectiveFrom = new DateOnly(2026, 1, 1) };
        var second = new BuildingTariff { EffectiveFrom = new DateOnly(2026, 7, 1) };
        BuildingTariff[] assignments = [second, first];

        Assert.Null(TariffSchedule.AssignmentOn(assignments, new DateOnly(2025, 12, 31)));
        Assert.Same(first, TariffSchedule.AssignmentOn(assignments, new DateOnly(2026, 6, 30)));
        Assert.Same(second, TariffSchedule.AssignmentOn(assignments, new DateOnly(2026, 7, 1)));
    }

    [Fact]
    public void Assignments_point_at_a_building_and_a_tariff_of_the_same_organization()
    {
        using var db = NpgsqlContext();
        var assignment = db.Model.FindEntityType(typeof(BuildingTariff))!;

        var keys = assignment.GetForeignKeys().ToDictionary(fk => fk.PrincipalEntityType.ClrType);
        Assert.Equal(
            new[] { nameof(BuildingTariff.OrganizationId), nameof(BuildingTariff.BuildingId) },
            keys[typeof(Building)].Properties.Select(p => p.Name));
        Assert.Equal(
            new[] { nameof(BuildingTariff.OrganizationId), nameof(BuildingTariff.TariffId) },
            keys[typeof(Tariff)].Properties.Select(p => p.Name));
        Assert.All(keys.Values, fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));

        var unique = assignment.GetIndexes().Single(i => i.GetDatabaseName() == "ux_building_tariffs_building_effective_from");
        Assert.True(unique.IsUnique);

        var rate = db.Model.FindEntityType(typeof(TariffPeriod))!.FindProperty(nameof(TariffPeriod.RatePerKwh))!;
        Assert.Equal(12, rate.GetPrecision());
        Assert.Equal(6, rate.GetScale());
    }

    [Fact]
    public void Migration_check_constraints_match_the_model_and_periods_reject_updates()
    {
        using var db = NpgsqlContext();
        var migration = new AddTariffs();
        var up = migration.UpOperations.ToList();
        var checks = up.OfType<CreateTableOperation>()
            .SelectMany(t => t.CheckConstraints)
            .ToDictionary(c => c.Name, c => c.Sql);
        var model = db.GetService<IDesignTimeModel>().Model;

        var modelChecks = new[] { typeof(Tariff), typeof(TariffPeriod), typeof(BuildingTariff) }
            .SelectMany(t => model.FindEntityType(t)!.GetCheckConstraints())
            .ToList();
        Assert.Equal(modelChecks.Count, checks.Count);
        foreach (var check in modelChecks)
        {
            Assert.Equal(check.Sql, checks[check.ModelName]);
        }

        var periods = up.FindIndex(o => o is CreateTableOperation { Name: "tariff_periods" });
        var trigger = up.FindIndex(o =>
            o is SqlOperation { Sql: var sql } && sql.Contains("BEFORE UPDATE ON tariff_periods", StringComparison.Ordinal));
        Assert.True(trigger > periods, "the update trigger is created after the table");
    }

    [Fact]
    public void Migration_rollback_drops_assignments_before_tariffs_and_keeps_buildings()
    {
        var down = new AddTariffs().DownOperations.ToList();

        var assignments = down.FindIndex(o => o is DropTableOperation { Name: "building_tariffs" });
        var tariffs = down.FindIndex(o => o is DropTableOperation { Name: "tariffs" });

        Assert.InRange(assignments, 0, tariffs - 1);
        Assert.DoesNotContain(down, o => o is DropTableOperation { Name: "buildings" });
    }

    private static List<TariffPeriod> Stored(IReadOnlyList<PeriodSpec> specs) =>
        specs.Select((p, i) => new TariffPeriod
        {
            Position = i,
            Name = p.Name,
            DaysMask = p.DaysMask,
            StartMinute = p.StartMinute,
            EndMinute = p.EndMinute,
            RatePerKwh = p.RatePerKwh,
        }).ToList();

    private static GridWiseDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<GridWiseDbContext>().UseNpgsql("Host=localhost;Database=unused").Options,
            TimeProvider.System);
}
