using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GridWise.Api.Migrations;

/// <summary>
/// Adds time-of-use tariffs: <c>tariffs</c> (name and currency per
/// organization), <c>tariff_periods</c> (weekly price bands in building-local
/// time, exact <c>numeric(12,6)</c> prices) and <c>building_tariffs</c> (which
/// tariff a building uses from a local date). Assignments reference buildings
/// and tariffs through <c>(organization_id, id)</c> keys, so a building can
/// never use another organization's tariff. Periods reject updates so stored
/// prices cannot change under calculated costs. Rollback: <c>Down</c> drops the
/// three tables and the trigger function; no other table depends on them yet.
/// </summary>
[DbContext(typeof(GridWiseDbContext))]
[Migration("20261201100000_AddTariffs")]
public partial class AddTariffs : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "tariffs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_tariffs", x => x.id);
                table.UniqueConstraint("ak_tariffs_organization_id_id", x => new { x.organization_id, x.id });
                table.CheckConstraint("ck_tariffs_currency",
                    "currency IN ('AUD', 'BRL', 'CAD', 'CHF', 'COP', 'EUR', 'GBP', 'JPY', 'MXN', 'USD')");
                table.CheckConstraint("ck_tariffs_name", "length(btrim(name)) > 0");
                table.ForeignKey(
                    name: "fk_tariffs_organizations_organization_id",
                    column: x => x.organization_id,
                    principalTable: "organizations",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "tariff_periods",
            columns: table => new
            {
                tariff_id = table.Column<Guid>(type: "uuid", nullable: false),
                position = table.Column<int>(type: "integer", nullable: false),
                name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                days_mask = table.Column<int>(type: "integer", nullable: false),
                start_minute = table.Column<int>(type: "integer", nullable: false),
                end_minute = table.Column<int>(type: "integer", nullable: false),
                rate_per_kwh = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_tariff_periods", x => new { x.tariff_id, x.position });
                table.CheckConstraint("ck_tariff_periods_days_mask", "days_mask BETWEEN 1 AND 127");
                table.CheckConstraint("ck_tariff_periods_minutes",
                    "start_minute >= 0 AND end_minute <= 1440 AND start_minute < end_minute "
                    + "AND start_minute % 15 = 0 AND end_minute % 15 = 0");
                table.CheckConstraint("ck_tariff_periods_name", "length(btrim(name)) > 0");
                table.CheckConstraint("ck_tariff_periods_position", "position >= 0 AND position < 48");
                table.CheckConstraint("ck_tariff_periods_rate", "rate_per_kwh >= 0 AND rate_per_kwh <= 1000");
                table.ForeignKey(
                    name: "fk_tariff_periods_tariffs_tariff_id",
                    column: x => x.tariff_id,
                    principalTable: "tariffs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "building_tariffs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                building_id = table.Column<Guid>(type: "uuid", nullable: false),
                tariff_id = table.Column<Guid>(type: "uuid", nullable: false),
                effective_from = table.Column<DateOnly>(type: "date", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_building_tariffs", x => x.id);
                table.CheckConstraint("ck_building_tariffs_effective_from",
                    "effective_from BETWEEN DATE '2000-01-01' AND DATE '2100-12-31'");
                table.ForeignKey(
                    name: "fk_building_tariffs_buildings_organization_id_building_id",
                    columns: x => new { x.organization_id, x.building_id },
                    principalTable: "buildings",
                    principalColumns: ["organization_id", "id"],
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_building_tariffs_tariffs_organization_id_tariff_id",
                    columns: x => new { x.organization_id, x.tariff_id },
                    principalTable: "tariffs",
                    principalColumns: ["organization_id", "id"],
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ux_tariffs_organization_name",
            table: "tariffs",
            columns: ["organization_id", "name"],
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ux_building_tariffs_building_effective_from",
            table: "building_tariffs",
            columns: ["building_id", "effective_from"],
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_building_tariffs_organization_building",
            table: "building_tariffs",
            columns: ["organization_id", "building_id"]);

        migrationBuilder.CreateIndex(
            name: "ix_building_tariffs_organization_tariff",
            table: "building_tariffs",
            columns: ["organization_id", "tariff_id"]);

        migrationBuilder.Sql("""
            CREATE FUNCTION tariff_periods_reject_update() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'tariff periods are immutable; create a new tariff instead'
                    USING ERRCODE = 'restrict_violation';
            END;
            $$;
            """);

        migrationBuilder.Sql("""
            CREATE TRIGGER trg_tariff_periods_reject_update
                BEFORE UPDATE ON tariff_periods
                FOR EACH ROW EXECUTE FUNCTION tariff_periods_reject_update();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "building_tariffs");
        // Dropping the table also drops its trigger.
        migrationBuilder.DropTable(name: "tariff_periods");
        migrationBuilder.Sql("DROP FUNCTION IF EXISTS tariff_periods_reject_update();");
        migrationBuilder.DropTable(name: "tariffs");
    }
}
