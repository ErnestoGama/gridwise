using GridWise.Api.Alerts;
using GridWise.Api.Analytics;
using GridWise.Api.Data;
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

        Assert.Equal("status IN ('open', 'resolved')", checks["ck_alerts_status"]);
        Assert.Equal("resolution IS NULL OR resolution IN ('superseded')", checks["ck_alerts_resolution"]);
        Assert.Equal(AlertRules.StateCheck, checks["ck_alerts_state"]);
        Assert.Contains("resolved_at >= raised_at", checks["ck_alerts_state"]);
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
        var modelChecks = DesignModel(db).FindEntityType(typeof(Alert))!.GetCheckConstraints().ToList();
        Assert.Equal(modelChecks.Count, checks.Count);
        foreach (var check in modelChecks)
        {
            Assert.Equal(check.Sql, checks[check.ModelName]);
        }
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
