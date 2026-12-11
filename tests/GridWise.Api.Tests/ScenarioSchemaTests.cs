using GridWise.Api.Data;
using GridWise.Api.Migrations;
using GridWise.Api.Scenarios;
using GridWise.Api.Sites;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace GridWise.Api.Tests;

public sealed class ScenarioSchemaTests
{
    [Fact]
    public void Versions_stay_with_a_scenario_of_the_same_organization_and_names_are_unique_per_building()
    {
        using var db = NpgsqlContext();
        var scenario = db.Model.FindEntityType(typeof(Scenario))!;
        var version = db.Model.FindEntityType(typeof(ScenarioVersion))!;

        Assert.True(scenario.FindProperty(nameof(Scenario.LatestVersion))!.IsConcurrencyToken);
        var name = scenario.GetIndexes().Single(i => i.GetDatabaseName() == "ux_scenarios_organization_building_name");
        Assert.True(name.IsUnique);
        var buildingFk = scenario.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Building));
        Assert.Equal(new[] { nameof(Scenario.OrganizationId), nameof(Scenario.BuildingId) }, buildingFk.Properties.Select(p => p.Name));

        var scenarioFk = version.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Scenario));
        Assert.Equal(new[] { nameof(ScenarioVersion.OrganizationId), nameof(ScenarioVersion.ScenarioId) },
            scenarioFk.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, scenarioFk.DeleteBehavior);
        Assert.True(version.GetIndexes().Single(i => i.GetDatabaseName() == "ux_scenario_versions_scenario_version").IsUnique);
    }

    [Fact]
    public void Change_checks_use_the_shared_rules()
    {
        using var db = NpgsqlContext();
        var checks = DesignModel(db).FindEntityType(typeof(ScenarioChange))!.GetCheckConstraints()
            .ToDictionary(c => c.ModelName, c => c.Sql);

        Assert.Equal("kind IN ('shift_load', 'reduce_load')", checks["ck_scenario_changes_kind"]);
        Assert.Equal(ScenarioRules.ChangeShapeCheck, checks["ck_scenario_changes_shape"]);
        Assert.Equal("percent BETWEEN 1 AND 100", checks["ck_scenario_changes_percent"]);
        Assert.Equal($"position BETWEEN 0 AND {ScenarioRules.MaxChanges - 1}", checks["ck_scenario_changes_position"]);
    }

    [Fact]
    public void Migration_matches_the_model_makes_versions_append_only_and_rolls_back()
    {
        using var db = NpgsqlContext();
        var migration = new AddScenarios();
        var up = migration.UpOperations;

        var tables = up.OfType<CreateTableOperation>().ToDictionary(t => t.Name);
        Assert.Equal(["scenarios", "scenario_versions", "scenario_changes"], tables.Keys);
        foreach (var (type, table) in new[]
        {
            (typeof(Scenario), "scenarios"), (typeof(ScenarioVersion), "scenario_versions"), (typeof(ScenarioChange), "scenario_changes"),
        })
        {
            var expected = DesignModel(db).FindEntityType(type)!.GetCheckConstraints().ToDictionary(c => c.ModelName, c => c.Sql);
            Assert.Equal(expected.OrderBy(c => c.Key), tables[table].CheckConstraints.ToDictionary(c => c.Name, c => c.Sql).OrderBy(c => c.Key));
        }
        // The week-2 meter_readings index drift stays out of this migration.
        Assert.DoesNotContain(up.OfType<CreateIndexOperation>(), i => i.Table == "meter_readings");
        var sql = string.Join("\n", up.OfType<SqlOperation>().Select(s => s.Sql));
        Assert.Contains("BEFORE UPDATE OR DELETE ON scenario_versions", sql);
        Assert.Contains("BEFORE UPDATE OR DELETE ON scenario_changes", sql);

        var down = migration.DownOperations;
        Assert.Equal(["scenario_changes", "scenario_versions", "scenarios"], down.OfType<DropTableOperation>().Select(t => t.Name));
        Assert.Contains("DROP FUNCTION", Assert.IsType<SqlOperation>(down[^1]).Sql);
    }

    private static IModel DesignModel(GridWiseDbContext db) => db.GetService<IDesignTimeModel>().Model;

    private static GridWiseDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<GridWiseDbContext>().UseNpgsql("Host=localhost;Database=unused").Options,
            TimeProvider.System);
}
