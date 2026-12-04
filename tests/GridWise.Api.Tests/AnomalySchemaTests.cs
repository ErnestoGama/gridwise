using GridWise.Api.Analytics;
using GridWise.Api.Data;
using GridWise.Api.Migrations;
using GridWise.Api.Sites;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace GridWise.Api.Tests;

public sealed class AnomalySchemaTests
{
    [Fact]
    public void Evaluations_are_unique_per_meter_local_date_and_rule_version_and_use_a_baseline_of_the_same_meter()
    {
        using var db = NpgsqlContext();
        var evaluation = db.Model.FindEntityType(typeof(AnomalyEvaluation))!;

        Assert.Equal("anomaly_evaluations", evaluation.GetTableName());
        var unique = evaluation.GetIndexes().Single(i => i.GetDatabaseName() == "ux_anomaly_evaluations_meter_local_date_rule_version");
        Assert.True(unique.IsUnique);
        Assert.Equal(
            new[] { nameof(AnomalyEvaluation.MeterId), nameof(AnomalyEvaluation.LocalDate), nameof(AnomalyEvaluation.RuleVersion) },
            unique.Properties.Select(p => p.Name));

        var meterFk = evaluation.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Meter));
        Assert.Equal(
            new[] { nameof(AnomalyEvaluation.OrganizationId), nameof(AnomalyEvaluation.MeterId) },
            meterFk.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, meterFk.DeleteBehavior);

        var baselineFk = evaluation.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(MeterBaseline));
        Assert.Equal(
            new[] { nameof(AnomalyEvaluation.OrganizationId), nameof(AnomalyEvaluation.MeterId), nameof(AnomalyEvaluation.BaselineId) },
            baselineFk.Properties.Select(p => p.Name));
        Assert.Equal(
            new[] { nameof(MeterBaseline.OrganizationId), nameof(MeterBaseline.MeterId), nameof(MeterBaseline.Id) },
            baselineFk.PrincipalKey.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, baselineFk.DeleteBehavior);
    }

    [Fact]
    public void Only_one_current_anomaly_per_meter_rule_version_and_start_and_it_stays_with_its_evaluation()
    {
        using var db = NpgsqlContext();
        var anomaly = db.Model.FindEntityType(typeof(MeterAnomaly))!;

        Assert.Equal("meter_anomalies", anomaly.GetTableName());
        var unique = anomaly.GetIndexes().Single(i => i.GetDatabaseName() == "ux_meter_anomalies_current_meter_rule_version_starts_at");
        Assert.True(unique.IsUnique);
        Assert.Equal("superseded_at IS NULL", unique.GetFilter());
        Assert.Equal(
            new[] { nameof(MeterAnomaly.MeterId), nameof(MeterAnomaly.RuleVersion), nameof(MeterAnomaly.StartsAt) },
            unique.Properties.Select(p => p.Name));

        var fk = Assert.Single(anomaly.GetForeignKeys());
        Assert.Equal(typeof(AnomalyEvaluation), fk.PrincipalEntityType.ClrType);
        Assert.Equal(
            new[] { nameof(MeterAnomaly.OrganizationId), nameof(MeterAnomaly.MeterId), nameof(MeterAnomaly.EvaluationId) },
            fk.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);

        Assert.Equal((15, 3), (anomaly.FindProperty(nameof(MeterAnomaly.ObservedKwh))!.GetPrecision(), anomaly.FindProperty(nameof(MeterAnomaly.ObservedKwh))!.GetScale()));
        Assert.True(anomaly.FindProperty(nameof(MeterAnomaly.SupersededAt))!.IsNullable);
    }

    [Fact]
    public void Kinds_severities_and_minimum_length_match_the_checks()
    {
        using var db = NpgsqlContext();
        var checks = DesignModel(db).FindEntityType(typeof(MeterAnomaly))!.GetCheckConstraints()
            .ToDictionary(c => c.ModelName, c => c.Sql);

        Assert.Equal("kind IN ('overnight_load', 'high_consumption')", checks["ck_meter_anomalies_kind"]);
        Assert.Equal("severity IN ('low', 'medium', 'high')", checks["ck_meter_anomalies_severity"]);
        Assert.Equal($"reading_count >= {AnomalyRules.MinReadings}", checks["ck_meter_anomalies_reading_count"]);
    }

    [Fact]
    public void Migration_matches_the_model_and_rollback_undoes_it_in_reverse()
    {
        using var db = NpgsqlContext();
        var migration = new AddAnomalies();
        var up = migration.UpOperations;

        var key = Assert.IsType<AddUniqueConstraintOperation>(up[0]);
        Assert.Equal("meter_baselines", key.Table);
        Assert.Equal(["organization_id", "meter_id", "id"], key.Columns);

        var tables = up.OfType<CreateTableOperation>().ToDictionary(t => t.Name);
        Assert.Equal(["anomaly_evaluations", "meter_anomalies"], tables.Keys);
        foreach (var (type, table) in new[] { (typeof(AnomalyEvaluation), "anomaly_evaluations"), (typeof(MeterAnomaly), "meter_anomalies") })
        {
            var checks = tables[table].CheckConstraints.ToDictionary(c => c.Name, c => c.Sql);
            var modelChecks = DesignModel(db).FindEntityType(type)!.GetCheckConstraints().ToList();
            Assert.Equal(modelChecks.Count, checks.Count);
            foreach (var check in modelChecks)
            {
                Assert.Equal(check.Sql, checks[check.ModelName]);
            }
        }

        // The week-2 meter_readings index drift is a separate decision and stays out of this migration.
        Assert.All(up.OfType<CreateIndexOperation>(), i => Assert.NotEqual("meter_readings", i.Table));

        var down = migration.DownOperations;
        Assert.Equal(
            ["meter_anomalies", "anomaly_evaluations"],
            down.OfType<DropTableOperation>().Select(o => o.Name));
        Assert.IsType<DropUniqueConstraintOperation>(down[^1]);
    }

    private static IModel DesignModel(GridWiseDbContext db) => db.GetService<IDesignTimeModel>().Model;

    private static GridWiseDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<GridWiseDbContext>().UseNpgsql("Host=localhost;Database=unused").Options,
            TimeProvider.System);
}
