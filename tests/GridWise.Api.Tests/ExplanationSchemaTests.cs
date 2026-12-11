using GridWise.Api.Alerts;
using GridWise.Api.Data;
using GridWise.Api.Explanations;
using GridWise.Api.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace GridWise.Api.Tests;

public sealed class ExplanationSchemaTests
{
    [Fact]
    public void Drafts_stay_with_an_alert_of_the_same_meter_and_are_unique_per_source()
    {
        using var db = NpgsqlContext();
        var entity = db.Model.FindEntityType(typeof(AlertExplanation))!;

        var alertFk = entity.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Alert));
        Assert.Equal(
            new[] { nameof(AlertExplanation.OrganizationId), nameof(AlertExplanation.MeterId), nameof(AlertExplanation.AlertId) },
            alertFk.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, alertFk.DeleteBehavior);
        var source = entity.GetIndexes().Single(i => i.GetDatabaseName() == "ux_alert_explanations_source");
        Assert.True(source.IsUnique);
        Assert.Equal(
            new[]
            {
                nameof(AlertExplanation.AlertId), nameof(AlertExplanation.EvidenceDigest), nameof(AlertExplanation.ModelName),
                nameof(AlertExplanation.ModelVersion), nameof(AlertExplanation.PromptVersion),
            },
            source.Properties.Select(p => p.Name));
        Assert.Equal("jsonb", entity.FindProperty(nameof(AlertExplanation.Evidence))!.GetColumnType());
    }

    [Fact]
    public void Migration_matches_the_model_makes_drafts_append_only_and_rolls_back()
    {
        using var db = NpgsqlContext();
        var migration = new AddAlertExplanations();
        var up = migration.UpOperations;

        var table = Assert.Single(up.OfType<CreateTableOperation>());
        Assert.Equal("alert_explanations", table.Name);
        var expected = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(AlertExplanation))!
            .GetCheckConstraints().ToDictionary(c => c.ModelName, c => c.Sql);
        Assert.Equal(expected.OrderBy(c => c.Key), table.CheckConstraints.ToDictionary(c => c.Name, c => c.Sql).OrderBy(c => c.Key));
        Assert.Equal("status IN ('draft')", expected["ck_alert_explanations_status"]);
        // The week-2 meter_readings index drift stays out of this migration.
        Assert.DoesNotContain(up.OfType<CreateIndexOperation>(), i => i.Table == "meter_readings");
        var sql = string.Join("\n", up.OfType<SqlOperation>().Select(s => s.Sql));
        Assert.Contains("BEFORE UPDATE OR DELETE ON alert_explanations", sql);

        var down = migration.DownOperations;
        Assert.Equal(["alert_explanations"], down.OfType<DropTableOperation>().Select(t => t.Name));
        Assert.Contains("DROP FUNCTION", Assert.IsType<SqlOperation>(down[^1]).Sql);
    }

    private static GridWiseDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<GridWiseDbContext>().UseNpgsql("Host=localhost;Database=unused").Options,
            TimeProvider.System);
}
