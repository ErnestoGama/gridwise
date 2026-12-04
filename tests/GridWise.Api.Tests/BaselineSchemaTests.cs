using GridWise.Api.Analytics;
using GridWise.Api.Data;
using GridWise.Api.Migrations;
using GridWise.Api.Sites;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace GridWise.Api.Tests;

public sealed class BaselineSchemaTests
{
    [Fact]
    public void Baselines_are_unique_per_meter_window_end_and_rule_version_and_tied_to_a_meter_of_the_same_organization()
    {
        using var db = NpgsqlContext();
        var baseline = db.Model.FindEntityType(typeof(MeterBaseline))!;

        Assert.Equal("meter_baselines", baseline.GetTableName());
        var unique = baseline.GetIndexes().Single(i => i.GetDatabaseName() == "ux_meter_baselines_meter_window_end_rule_version");
        Assert.True(unique.IsUnique);
        Assert.Equal(
            new[] { nameof(MeterBaseline.MeterId), nameof(MeterBaseline.WindowEnd), nameof(MeterBaseline.RuleVersion) },
            unique.Properties.Select(p => p.Name));

        var fk = Assert.Single(baseline.GetForeignKeys());
        Assert.Equal(typeof(Meter), fk.PrincipalEntityType.ClrType);
        Assert.Equal(
            new[] { nameof(MeterBaseline.OrganizationId), nameof(MeterBaseline.MeterId) },
            fk.Properties.Select(p => p.Name));
        Assert.Equal(
            new[] { nameof(Meter.OrganizationId), nameof(Meter.Id) },
            fk.PrincipalKey.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
    }

    [Fact]
    public void Slots_are_keyed_by_baseline_day_type_and_minute_and_go_with_their_baseline()
    {
        using var db = NpgsqlContext();
        var slot = db.Model.FindEntityType(typeof(MeterBaselineSlot))!;

        Assert.Equal("meter_baseline_slots", slot.GetTableName());
        Assert.Equal(
            new[] { nameof(MeterBaselineSlot.BaselineId), nameof(MeterBaselineSlot.DayType), nameof(MeterBaselineSlot.SlotMinute) },
            slot.FindPrimaryKey()!.Properties.Select(p => p.Name));
        var fk = Assert.Single(slot.GetForeignKeys());
        Assert.Equal(typeof(MeterBaseline), fk.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior);

        foreach (var name in new[] { nameof(MeterBaselineSlot.MedianKwh), nameof(MeterBaselineSlot.P10Kwh), nameof(MeterBaselineSlot.P90Kwh) })
        {
            var property = slot.FindProperty(name)!;
            Assert.True(property.IsNullable);
            Assert.Equal(13, property.GetPrecision());
            Assert.Equal(4, property.GetScale());
        }
    }

    [Fact]
    public void Migration_matches_the_model_and_rollback_drops_slots_first()
    {
        using var db = NpgsqlContext();
        var migration = new AddMeterBaselines();
        var tables = migration.UpOperations.OfType<CreateTableOperation>().ToDictionary(t => t.Name);

        Assert.Equal(["meter_baselines", "meter_baseline_slots"], tables.Keys);
        foreach (var (type, table) in new[] { (typeof(MeterBaseline), "meter_baselines"), (typeof(MeterBaselineSlot), "meter_baseline_slots") })
        {
            var checks = tables[table].CheckConstraints.ToDictionary(c => c.Name, c => c.Sql);
            var modelChecks = DesignModel(db).FindEntityType(type)!.GetCheckConstraints().ToList();
            Assert.Equal(modelChecks.Count, checks.Count);
            foreach (var check in modelChecks)
            {
                Assert.Equal(check.Sql, checks[check.ModelName]);
            }
        }

        var indexes = migration.UpOperations.OfType<CreateIndexOperation>().Select(i => i.Name).ToList();
        Assert.Equal(
            ["ux_meter_baselines_meter_window_end_rule_version", "ix_meter_baselines_organization_meter_window_end"],
            indexes);

        var down = migration.DownOperations.Cast<DropTableOperation>().Select(o => o.Name).ToList();
        Assert.Equal(["meter_baseline_slots", "meter_baselines"], down);
    }

    [Fact]
    public void Day_types_and_slot_minutes_match_the_checks()
    {
        using var db = NpgsqlContext();
        var checks = DesignModel(db).FindEntityType(typeof(MeterBaselineSlot))!.GetCheckConstraints()
            .ToDictionary(c => c.ModelName, c => c.Sql);

        Assert.Equal("day_type IN ('weekday', 'weekend')", checks["ck_meter_baseline_slots_day_type"]);
        // Every supported interval is a multiple of five minutes, so every slot start passes the check.
        Assert.All(MeterRules.IntervalMinutes, i => Assert.Equal(0, i % 5));
        Assert.Contains($"slot_minute < {BaselineRules.MinutesPerDay}", checks["ck_meter_baseline_slots_slot_minute"]);
    }

    private static IModel DesignModel(GridWiseDbContext db) => db.GetService<IDesignTimeModel>().Model;

    private static GridWiseDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<GridWiseDbContext>().UseNpgsql("Host=localhost;Database=unused").Options,
            TimeProvider.System);
}
