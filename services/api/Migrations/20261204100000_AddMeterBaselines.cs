using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GridWise.Api.Migrations;

/// <summary>
/// Adds <c>meter_baselines</c> and <c>meter_baseline_slots</c>, written by the
/// analytics worker: per meter and trailing window, the median and p10/p90 of
/// stored readings by local day type and time of day. Baselines reference the
/// meter through <c>(organization_id, id)</c> so they cannot point at another
/// organization's meter; one baseline per meter, window end and rule version
/// keeps concurrent workers from writing twice. Rollback: <c>Down</c> drops
/// both tables; baselines are derived data and the worker can recompute them.
/// </summary>
[DbContext(typeof(GridWiseDbContext))]
[Migration("20261204100000_AddMeterBaselines")]
public partial class AddMeterBaselines : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "meter_baselines",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                meter_id = table.Column<Guid>(type: "uuid", nullable: false),
                time_zone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                interval_minutes = table.Column<int>(type: "integer", nullable: false),
                window_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                window_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                rule_version = table.Column<int>(type: "integer", nullable: false),
                expected_readings = table.Column<int>(type: "integer", nullable: false),
                used_readings = table.Column<int>(type: "integer", nullable: false),
                excluded_readings = table.Column<int>(type: "integer", nullable: false),
                source_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                computed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_meter_baselines", x => x.id);
                table.CheckConstraint("ck_meter_baselines_counts",
                    "expected_readings > 0 AND used_readings >= 0 AND excluded_readings >= 0 "
                    + "AND used_readings + excluded_readings <= expected_readings");
                table.CheckConstraint("ck_meter_baselines_interval_minutes", "interval_minutes IN (5, 10, 15, 30, 60)");
                table.CheckConstraint("ck_meter_baselines_rule_version", "rule_version > 0");
                table.CheckConstraint("ck_meter_baselines_source_digest", "source_digest ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("ck_meter_baselines_window", "window_end > window_start");
                table.ForeignKey(
                    name: "fk_meter_baselines_meters_organization_id_meter_id",
                    columns: x => new { x.organization_id, x.meter_id },
                    principalTable: "meters",
                    principalColumns: ["organization_id", "id"],
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "meter_baseline_slots",
            columns: table => new
            {
                baseline_id = table.Column<Guid>(type: "uuid", nullable: false),
                day_type = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                slot_minute = table.Column<int>(type: "integer", nullable: false),
                sample_count = table.Column<int>(type: "integer", nullable: false),
                median_kwh = table.Column<decimal>(type: "numeric(13,4)", precision: 13, scale: 4, nullable: true),
                p10_kwh = table.Column<decimal>(type: "numeric(13,4)", precision: 13, scale: 4, nullable: true),
                p90_kwh = table.Column<decimal>(type: "numeric(13,4)", precision: 13, scale: 4, nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_meter_baseline_slots", x => new { x.baseline_id, x.day_type, x.slot_minute });
                table.CheckConstraint("ck_meter_baseline_slots_day_type", "day_type IN ('weekday', 'weekend')");
                table.CheckConstraint("ck_meter_baseline_slots_sample_count", "sample_count >= 0");
                table.CheckConstraint("ck_meter_baseline_slots_slot_minute",
                    "slot_minute >= 0 AND slot_minute < 1440 AND slot_minute % 5 = 0");
                table.CheckConstraint("ck_meter_baseline_slots_statistics",
                    "(median_kwh IS NULL AND p10_kwh IS NULL AND p90_kwh IS NULL) OR "
                    + "(median_kwh IS NOT NULL AND p10_kwh IS NOT NULL AND p90_kwh IS NOT NULL AND sample_count > 0 "
                    + "AND p10_kwh >= 0 AND p10_kwh <= median_kwh AND median_kwh <= p90_kwh)");
                table.ForeignKey(
                    name: "fk_meter_baseline_slots_meter_baselines_baseline_id",
                    column: x => x.baseline_id,
                    principalTable: "meter_baselines",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ux_meter_baselines_meter_window_end_rule_version",
            table: "meter_baselines",
            columns: ["meter_id", "window_end", "rule_version"],
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_meter_baselines_organization_meter_window_end",
            table: "meter_baselines",
            columns: ["organization_id", "meter_id", "window_end"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "meter_baseline_slots");
        migrationBuilder.DropTable(name: "meter_baselines");
    }
}
