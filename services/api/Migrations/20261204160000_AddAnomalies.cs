using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GridWise.Api.Migrations;

/// <summary>
/// Adds <c>anomaly_evaluations</c> and <c>meter_anomalies</c>, written by the
/// analytics worker: per meter and local day, the readings compared with the
/// latest baseline that ended before the day, and the runs of readings found
/// well above it. An evaluation references its baseline through
/// <c>(organization_id, meter_id, id)</c> (new alternate key on
/// <c>meter_baselines</c>) and an anomaly its evaluation the same way, so
/// neither can point at another meter or organization. One evaluation per
/// meter, local date and rule version; at most one current anomaly per meter,
/// rule version and start. Rollback: <c>Down</c> drops both tables and the
/// alternate key; anomalies are derived data the worker can recompute.
/// </summary>
[DbContext(typeof(GridWiseDbContext))]
[Migration("20261204160000_AddAnomalies")]
public partial class AddAnomalies : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddUniqueConstraint(
            name: "ak_meter_baselines_organization_id_meter_id_id",
            table: "meter_baselines",
            columns: new[] { "organization_id", "meter_id", "id" });

        migrationBuilder.CreateTable(
            name: "anomaly_evaluations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                meter_id = table.Column<Guid>(type: "uuid", nullable: false),
                local_date = table.Column<DateOnly>(type: "date", nullable: false),
                rule_version = table.Column<int>(type: "integer", nullable: false),
                baseline_id = table.Column<Guid>(type: "uuid", nullable: false),
                time_zone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                day_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                day_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expected_readings = table.Column<int>(type: "integer", nullable: false),
                compared_readings = table.Column<int>(type: "integer", nullable: false),
                unknown_readings = table.Column<int>(type: "integer", nullable: false),
                excluded_readings = table.Column<int>(type: "integer", nullable: false),
                anomaly_count = table.Column<int>(type: "integer", nullable: false),
                source_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                evaluated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_anomaly_evaluations", x => x.id);
                table.UniqueConstraint("ak_anomaly_evaluations_organization_id_meter_id_id", x => new { x.organization_id, x.meter_id, x.id });
                table.CheckConstraint("ck_anomaly_evaluations_counts", "expected_readings > 0 AND compared_readings >= 0 AND unknown_readings >= 0 AND excluded_readings >= 0 AND anomaly_count >= 0 AND compared_readings + unknown_readings + excluded_readings <= expected_readings");
                table.CheckConstraint("ck_anomaly_evaluations_day", "day_end > day_start");
                table.CheckConstraint("ck_anomaly_evaluations_rule_version", "rule_version > 0");
                table.CheckConstraint("ck_anomaly_evaluations_source_digest", "source_digest ~ '^[0-9a-f]{64}$'");
                table.ForeignKey(
                    name: "fk_anomaly_evaluations_meter_baselines_baseline",
                    columns: x => new { x.organization_id, x.meter_id, x.baseline_id },
                    principalTable: "meter_baselines",
                    principalColumns: new[] { "organization_id", "meter_id", "id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_anomaly_evaluations_meters_organization_id_meter_id",
                    columns: x => new { x.organization_id, x.meter_id },
                    principalTable: "meters",
                    principalColumns: new[] { "organization_id", "id" },
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "meter_anomalies",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                meter_id = table.Column<Guid>(type: "uuid", nullable: false),
                evaluation_id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                severity = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                rule_version = table.Column<int>(type: "integer", nullable: false),
                local_date = table.Column<DateOnly>(type: "date", nullable: false),
                starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                reading_count = table.Column<int>(type: "integer", nullable: false),
                observed_kwh = table.Column<decimal>(type: "numeric(15,3)", precision: 15, scale: 3, nullable: false),
                expected_kwh = table.Column<decimal>(type: "numeric(17,4)", precision: 17, scale: 4, nullable: false),
                upper_kwh = table.Column<decimal>(type: "numeric(17,4)", precision: 17, scale: 4, nullable: false),
                detected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                superseded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_meter_anomalies", x => x.id);
                table.CheckConstraint("ck_meter_anomalies_energy", "expected_kwh >= 0 AND upper_kwh >= expected_kwh AND observed_kwh > expected_kwh");
                table.CheckConstraint("ck_meter_anomalies_kind", "kind IN ('overnight_load', 'high_consumption')");
                table.CheckConstraint("ck_meter_anomalies_period", "ends_at > starts_at");
                table.CheckConstraint("ck_meter_anomalies_reading_count", "reading_count >= 2");
                table.CheckConstraint("ck_meter_anomalies_rule_version", "rule_version > 0");
                table.CheckConstraint("ck_meter_anomalies_severity", "severity IN ('low', 'medium', 'high')");
                table.CheckConstraint("ck_meter_anomalies_superseded_at", "superseded_at IS NULL OR superseded_at >= detected_at");
                table.ForeignKey(
                    name: "fk_meter_anomalies_anomaly_evaluations_evaluation",
                    columns: x => new { x.organization_id, x.meter_id, x.evaluation_id },
                    principalTable: "anomaly_evaluations",
                    principalColumns: new[] { "organization_id", "meter_id", "id" },
                    onDelete: ReferentialAction.Restrict);
            });


        migrationBuilder.CreateIndex(
            name: "ix_anomaly_evaluations_organization_meter_baseline",
            table: "anomaly_evaluations",
            columns: new[] { "organization_id", "meter_id", "baseline_id" });

        migrationBuilder.CreateIndex(
            name: "ix_anomaly_evaluations_organization_meter_local_date",
            table: "anomaly_evaluations",
            columns: new[] { "organization_id", "meter_id", "local_date" });

        migrationBuilder.CreateIndex(
            name: "ux_anomaly_evaluations_meter_local_date_rule_version",
            table: "anomaly_evaluations",
            columns: new[] { "meter_id", "local_date", "rule_version" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_meter_anomalies_current_organization_starts_at",
            table: "meter_anomalies",
            columns: new[] { "organization_id", "starts_at" },
            filter: "superseded_at IS NULL");

        migrationBuilder.CreateIndex(
            name: "ix_meter_anomalies_organization_meter_evaluation",
            table: "meter_anomalies",
            columns: new[] { "organization_id", "meter_id", "evaluation_id" });

        migrationBuilder.CreateIndex(
            name: "ux_meter_anomalies_current_meter_rule_version_starts_at",
            table: "meter_anomalies",
            columns: new[] { "meter_id", "rule_version", "starts_at" },
            unique: true,
            filter: "superseded_at IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "meter_anomalies");

        migrationBuilder.DropTable(
            name: "anomaly_evaluations");

        migrationBuilder.DropUniqueConstraint(
            name: "ak_meter_baselines_organization_id_meter_id_id",
            table: "meter_baselines");
    }
}
