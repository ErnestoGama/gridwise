using GridWise.Api.Alerts;
using GridWise.Api.Analytics;
using GridWise.Api.Data;
using GridWise.Api.Identity;
using GridWise.Api.Migrations;
using GridWise.Api.Sites;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace GridWise.Api.Tests;

public sealed class AlertSchemaTests
{
    [Fact]
    public void One_alert_per_anomaly_of_the_same_meter_and_replacements_stay_with_the_meter()
    {
        using var db = NpgsqlContext();
        var alert = db.Model.FindEntityType(typeof(Alert))!;

        Assert.Equal("alerts", alert.GetTableName());
        var unique = alert.GetIndexes().Single(i => i.GetDatabaseName() == "ux_alerts_anomaly_id");
        Assert.True(unique.IsUnique);
        Assert.True(alert.GetIndexes().Single(i => i.GetDatabaseName() == "ux_alerts_replaces_alert_id").IsUnique);

        var anomalyFk = alert.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(MeterAnomaly));
        Assert.Equal(
            new[] { nameof(Alert.OrganizationId), nameof(Alert.MeterId), nameof(Alert.AnomalyId) },
            anomalyFk.Properties.Select(p => p.Name));
        Assert.Equal(
            new[] { nameof(MeterAnomaly.OrganizationId), nameof(MeterAnomaly.MeterId), nameof(MeterAnomaly.Id) },
            anomalyFk.PrincipalKey.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, anomalyFk.DeleteBehavior);

        var meterFk = alert.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Meter));
        Assert.Equal(new[] { nameof(Alert.OrganizationId), nameof(Alert.MeterId) }, meterFk.Properties.Select(p => p.Name));

        var replacesFk = alert.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Alert));
        Assert.Equal(
            new[] { nameof(Alert.OrganizationId), nameof(Alert.MeterId), nameof(Alert.ReplacesAlertId) },
            replacesFk.Properties.Select(p => p.Name));
        Assert.False(replacesFk.IsRequired);
        Assert.Equal(DeleteBehavior.Restrict, replacesFk.DeleteBehavior);
    }

    [Fact]
    public void Statuses_resolutions_and_state_match_the_checks()
    {
        using var db = NpgsqlContext();
        var checks = DesignModel(db).FindEntityType(typeof(Alert))!.GetCheckConstraints()
            .ToDictionary(c => c.ModelName, c => c.Sql);

        Assert.Equal("status IN ('open', 'acknowledged', 'resolved')", checks["ck_alerts_status"]);
        Assert.Equal("resolution IS NULL OR resolution IN ('superseded', 'action_taken', 'expected_usage')",
            checks["ck_alerts_resolution"]);
        Assert.Equal(AlertRules.StateCheck, checks["ck_alerts_state"]);
        Assert.Contains("resolved_at >= raised_at", checks["ck_alerts_state"]);
        Assert.Contains("acknowledged_at >= raised_at", checks["ck_alerts_state"]);
        Assert.Equal("version >= 1", checks["ck_alerts_version"]);
    }

    [Fact]
    public void Version_is_a_concurrency_token_and_events_are_one_per_alert_version()
    {
        using var db = NpgsqlContext();
        var alert = db.Model.FindEntityType(typeof(Alert))!;
        Assert.True(alert.FindProperty(nameof(Alert.Version))!.IsConcurrencyToken);
        var users = alert.GetForeignKeys().Where(f => f.PrincipalEntityType.ClrType == typeof(AppUser)).ToList();
        Assert.Equal(2, users.Count);
        Assert.All(users, f => Assert.Equal(DeleteBehavior.Restrict, f.DeleteBehavior));

        var events = db.Model.FindEntityType(typeof(AlertEvent))!;
        Assert.Equal("alert_events", events.GetTableName());
        var unique = events.GetIndexes().Single(i => i.GetDatabaseName() == "ux_alert_events_alert_version");
        Assert.True(unique.IsUnique);
        Assert.Equal([nameof(AlertEvent.AlertId), nameof(AlertEvent.Version)], unique.Properties.Select(p => p.Name));
        var alertFk = events.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Alert));
        Assert.Equal(
            new[] { nameof(AlertEvent.OrganizationId), nameof(AlertEvent.MeterId), nameof(AlertEvent.AlertId) },
            alertFk.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, alertFk.DeleteBehavior);

        var checks = DesignModel(db).FindEntityType(typeof(AlertEvent))!.GetCheckConstraints()
            .ToDictionary(c => c.ModelName, c => c.Sql);
        Assert.Equal("type IN ('acknowledged', 'resolved', 'superseded')", checks["ck_alert_events_type"]);
        Assert.Equal(AlertRules.EventCheck, checks["ck_alert_events_shape"]);
        Assert.Equal("version >= 2", checks["ck_alert_events_version"]);
    }

    [Fact]
    public void Acknowledgment_migration_replaces_the_checks_adds_the_trigger_and_guards_its_rollback()
    {
        using var db = NpgsqlContext();
        var migration = new AddAlertAcknowledgment();
        var up = migration.UpOperations;

        Assert.Equal(
            ["ck_alerts_resolution", "ck_alerts_state", "ck_alerts_status"],
            up.OfType<DropCheckConstraintOperation>().Select(c => c.Name));
        var added = up.OfType<AddCheckConstraintOperation>().ToDictionary(c => c.Name, c => c.Sql);
        var modelChecks = DesignModel(db).FindEntityType(typeof(Alert))!.GetCheckConstraints()
            .ToDictionary(c => c.ModelName, c => c.Sql);
        foreach (var (name, sql) in added)
        {
            Assert.Equal(modelChecks[name], sql);
        }
        var version = up.OfType<AddColumnOperation>().Single(c => c.Name == "version");
        Assert.Equal(1, version.DefaultValue);
        Assert.False(version.IsNullable);
        Assert.Equal("alert_events", Assert.Single(up.OfType<CreateTableOperation>()).Name);
        // The week-2 meter_readings index drift stays out of this migration.
        Assert.DoesNotContain(up.OfType<CreateIndexOperation>(), i => i.Table == "meter_readings");
        Assert.Contains("BEFORE UPDATE OR DELETE ON alert_events", Assert.IsType<SqlOperation>(up[^1]).Sql);

        var down = migration.DownOperations;
        Assert.Contains("RAISE EXCEPTION", Assert.IsType<SqlOperation>(down[0]).Sql);
        Assert.Contains(down.OfType<DropTableOperation>(), t => t.Name == "alert_events");
        var restored = down.OfType<AddCheckConstraintOperation>().ToDictionary(c => c.Name, c => c.Sql);
        Assert.Equal("status IN ('open', 'resolved')", restored["ck_alerts_status"]);
    }

    [Fact]
    public void Migration_matches_the_model_backfills_current_anomalies_and_rolls_back_in_reverse()
    {
        using var db = NpgsqlContext();
        var migration = new AddAlerts();
        var up = migration.UpOperations;

        var key = Assert.IsType<AddUniqueConstraintOperation>(up[0]);
        Assert.Equal("meter_anomalies", key.Table);
        Assert.Equal(["organization_id", "meter_id", "id"], key.Columns);

        var table = Assert.Single(up.OfType<CreateTableOperation>());
        Assert.Equal("alerts", table.Name);
        var checks = table.CheckConstraints.ToDictionary(c => c.Name, c => c.Sql);
        // The model's checks, except those the acknowledgment migration replaced:
        // those must be what its Down restores.
        var expected = DesignModel(db).FindEntityType(typeof(Alert))!.GetCheckConstraints()
            .ToDictionary(c => c.ModelName, c => c.Sql);
        var later = new AddAlertAcknowledgment();
        foreach (var added in later.UpOperations.OfType<AddCheckConstraintOperation>())
        {
            expected.Remove(added.Name);
        }
        foreach (var restored in later.DownOperations.OfType<AddCheckConstraintOperation>())
        {
            expected[restored.Name] = restored.Sql;
        }
        Assert.Equal(expected.OrderBy(c => c.Key), checks.OrderBy(c => c.Key));
        Assert.All(up.OfType<CreateIndexOperation>(), i => Assert.Equal("alerts", i.Table));

        var backfill = Assert.IsType<SqlOperation>(up[^1]);
        Assert.Contains("FROM meter_anomalies WHERE superseded_at IS NULL", backfill.Sql);

        var down = migration.DownOperations;
        Assert.Equal("alerts", Assert.IsType<DropTableOperation>(down[0]).Name);
        Assert.Equal("meter_anomalies", Assert.IsType<DropUniqueConstraintOperation>(down[^1]).Table);
    }

    private static IModel DesignModel(GridWiseDbContext db) => db.GetService<IDesignTimeModel>().Model;

    private static GridWiseDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<GridWiseDbContext>().UseNpgsql("Host=localhost;Database=unused").Options,
            TimeProvider.System);
}
