using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GridWise.Api.Migrations;

/// <summary>
/// Adds versioned schedule scenarios: <c>scenarios</c> (one name per
/// building, <c>latest_version</c> as the concurrency token),
/// <c>scenario_versions</c> (period, note and content digest; unique per
/// scenario and version, tied to a scenario of the same organization) and
/// <c>scenario_changes</c> (one row per change with the window, percent and
/// shift checks of <c>ScenarioRules</c>). Versions and their changes are
/// append-only: a trigger refuses updates and deletes. Rollback: <c>Down</c>
/// drops the three tables and the trigger function; scenarios are working
/// studies, so nothing else depends on them.
/// </summary>
[DbContext(typeof(GridWiseDbContext))]
[Migration("20261211100000_AddScenarios")]
public partial class AddScenarios : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "scenarios",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                building_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                latest_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_scenarios", x => x.id);
                table.UniqueConstraint("ak_scenarios_organization_id_id", x => new { x.organization_id, x.id });
                table.CheckConstraint("ck_scenarios_latest_version", "latest_version >= 1");
                table.CheckConstraint("ck_scenarios_name", "char_length(name) BETWEEN 1 AND 120 AND name = btrim(name)");
                table.ForeignKey(
                    name: "fk_scenarios_buildings_organization_id_building_id",
                    columns: x => new { x.organization_id, x.building_id },
                    principalTable: "buildings",
                    principalColumns: new[] { "organization_id", "id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_scenarios_users_created_by",
                    column: x => x.created_by_user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "scenario_versions",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                scenario_id = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<int>(type: "integer", nullable: false),
                period_from = table.Column<DateOnly>(type: "date", nullable: false),
                period_to = table.Column<DateOnly>(type: "date", nullable: false),
                note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                content_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_scenario_versions", x => x.id);
                table.CheckConstraint("ck_scenario_versions_digest", "content_digest ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("ck_scenario_versions_note", "note IS NULL OR (char_length(note) BETWEEN 1 AND 500)");
                table.CheckConstraint("ck_scenario_versions_period", "period_to >= period_from AND period_to - period_from < 92");
                table.CheckConstraint("ck_scenario_versions_version", "version >= 1");
                table.ForeignKey(
                    name: "fk_scenario_versions_scenarios",
                    columns: x => new { x.organization_id, x.scenario_id },
                    principalTable: "scenarios",
                    principalColumns: new[] { "organization_id", "id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_scenario_versions_users_created_by",
                    column: x => x.created_by_user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "scenario_changes",
            columns: table => new
            {
                scenario_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                position = table.Column<int>(type: "integer", nullable: false),
                kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                days_mask = table.Column<int>(type: "integer", nullable: false),
                start_minute = table.Column<int>(type: "integer", nullable: false),
                end_minute = table.Column<int>(type: "integer", nullable: false),
                percent = table.Column<int>(type: "integer", nullable: false),
                shift_minutes = table.Column<int>(type: "integer", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_scenario_changes", x => new { x.scenario_version_id, x.position });
                table.CheckConstraint("ck_scenario_changes_days_mask", "days_mask BETWEEN 1 AND 127");
                table.CheckConstraint("ck_scenario_changes_kind", "kind IN ('shift_load', 'reduce_load')");
                table.CheckConstraint("ck_scenario_changes_percent", "percent BETWEEN 1 AND 100");
                table.CheckConstraint("ck_scenario_changes_position", "position BETWEEN 0 AND 9");
                table.CheckConstraint("ck_scenario_changes_shape", "(kind = 'shift_load' AND shift_minutes IS NOT NULL AND shift_minutes <> 0 AND shift_minutes % 15 = 0 AND start_minute + shift_minutes >= 0 AND end_minute + shift_minutes <= 1440) OR (kind = 'reduce_load' AND shift_minutes IS NULL)");
                table.CheckConstraint("ck_scenario_changes_window", "start_minute >= 0 AND end_minute <= 1440 AND start_minute < end_minute AND start_minute % 15 = 0 AND end_minute % 15 = 0");
                table.ForeignKey(
                    name: "fk_scenario_changes_scenario_versions",
                    column: x => x.scenario_version_id,
                    principalTable: "scenario_versions",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });


        migrationBuilder.CreateIndex(
            name: "ix_scenario_versions_created_by_user_id",
            table: "scenario_versions",
            column: "created_by_user_id");

        migrationBuilder.CreateIndex(
            name: "ix_scenario_versions_organization_scenario",
            table: "scenario_versions",
            columns: new[] { "organization_id", "scenario_id" });

        migrationBuilder.CreateIndex(
            name: "ux_scenario_versions_scenario_version",
            table: "scenario_versions",
            columns: new[] { "scenario_id", "version" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_scenarios_created_by_user_id",
            table: "scenarios",
            column: "created_by_user_id");

        migrationBuilder.CreateIndex(
            name: "ix_scenarios_organization_created_at",
            table: "scenarios",
            columns: new[] { "organization_id", "created_at", "id" });

        migrationBuilder.CreateIndex(
            name: "ux_scenarios_organization_building_name",
            table: "scenarios",
            columns: new[] { "organization_id", "building_id", "name" },
            unique: true);
        // Versions are history: a comparison names the digest of exactly this content.
        migrationBuilder.Sql("""
            CREATE FUNCTION scenario_versions_reject_change() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'scenario versions are append-only'
                    USING ERRCODE = 'restrict_violation';
            END;
            $$;
            """);

        migrationBuilder.Sql("""
            CREATE TRIGGER trg_scenario_versions_reject_change
                BEFORE UPDATE OR DELETE ON scenario_versions
                FOR EACH ROW EXECUTE FUNCTION scenario_versions_reject_change();
            """);

        migrationBuilder.Sql("""
            CREATE TRIGGER trg_scenario_changes_reject_change
                BEFORE UPDATE OR DELETE ON scenario_changes
                FOR EACH ROW EXECUTE FUNCTION scenario_versions_reject_change();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "scenario_changes");

        migrationBuilder.DropTable(
            name: "scenario_versions");

        migrationBuilder.DropTable(
            name: "scenarios");

        // Dropping the tables also drops their triggers.
        migrationBuilder.Sql("DROP FUNCTION IF EXISTS scenario_versions_reject_change();");
    }
}
