using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GridWise.Api.Migrations;

/// <summary>
/// Adds <c>alerts</c>, raised by the analytics worker for every current
/// anomaly in the transaction that stores it. An alert references its
/// anomaly through <c>(organization_id, meter_id, id)</c> (new alternate key
/// on <c>meter_anomalies</c>) and the alert it replaces the same way, so
/// neither can point at another meter or organization. One alert per anomaly;
/// an alert is replaced at most once. Existing current anomalies get an open
/// alert. Rollback: <c>Down</c> drops the table and the alternate key; the
/// acknowledgment history added later would be lost with it.
/// </summary>
[DbContext(typeof(GridWiseDbContext))]
[Migration("20261204200000_AddAlerts")]
public partial class AddAlerts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddUniqueConstraint(
            name: "ak_meter_anomalies_organization_id_meter_id_id",
            table: "meter_anomalies",
            columns: new[] { "organization_id", "meter_id", "id" });

        migrationBuilder.CreateTable(
            name: "alerts",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                meter_id = table.Column<Guid>(type: "uuid", nullable: false),
                anomaly_id = table.Column<Guid>(type: "uuid", nullable: false),
                status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                resolution = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                raised_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                replaces_alert_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_alerts", x => x.id);
                table.UniqueConstraint("ak_alerts_organization_id_meter_id_id", x => new { x.organization_id, x.meter_id, x.id });
                table.CheckConstraint("ck_alerts_replaces_alert_id", "replaces_alert_id IS NULL OR replaces_alert_id <> id");
                table.CheckConstraint("ck_alerts_resolution", "resolution IS NULL OR resolution IN ('superseded')");
                table.CheckConstraint("ck_alerts_state", "(status = 'open' AND resolution IS NULL AND resolved_at IS NULL) OR (status = 'resolved' AND resolution IS NOT NULL AND resolved_at IS NOT NULL AND resolved_at >= raised_at)");
                table.CheckConstraint("ck_alerts_status", "status IN ('open', 'resolved')");
                table.ForeignKey(
                    name: "fk_alerts_alerts_replaces",
                    columns: x => new { x.organization_id, x.meter_id, x.replaces_alert_id },
                    principalTable: "alerts",
                    principalColumns: new[] { "organization_id", "meter_id", "id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_alerts_meter_anomalies_anomaly",
                    columns: x => new { x.organization_id, x.meter_id, x.anomaly_id },
                    principalTable: "meter_anomalies",
                    principalColumns: new[] { "organization_id", "meter_id", "id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_alerts_meters_organization_id_meter_id",
                    columns: x => new { x.organization_id, x.meter_id },
                    principalTable: "meters",
                    principalColumns: new[] { "organization_id", "id" },
                    onDelete: ReferentialAction.Restrict);
            });


        migrationBuilder.CreateIndex(
            name: "ix_alerts_organization_meter_anomaly",
            table: "alerts",
            columns: new[] { "organization_id", "meter_id", "anomaly_id" });

        migrationBuilder.CreateIndex(
            name: "ix_alerts_organization_meter_replaces_alert",
            table: "alerts",
            columns: new[] { "organization_id", "meter_id", "replaces_alert_id" });

        migrationBuilder.CreateIndex(
            name: "ix_alerts_organization_raised_at",
            table: "alerts",
            columns: new[] { "organization_id", "raised_at", "id" });

        migrationBuilder.CreateIndex(
            name: "ix_alerts_organization_status_raised_at",
            table: "alerts",
            columns: new[] { "organization_id", "status", "raised_at", "id" });

        migrationBuilder.CreateIndex(
            name: "ux_alerts_anomaly_id",
            table: "alerts",
            column: "anomaly_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ux_alerts_replaces_alert_id",
            table: "alerts",
            column: "replaces_alert_id",
            unique: true);

        // Anomalies stored before this migration get their alert now, so every
        // current anomaly has one. Superseded anomalies never raised one.
        migrationBuilder.Sql(
            "INSERT INTO alerts (id, organization_id, meter_id, anomaly_id, status, resolution, raised_at, resolved_at, "
            + "replaces_alert_id, created_at, updated_at) "
            + "SELECT gen_random_uuid(), organization_id, meter_id, id, 'open', NULL, detected_at, NULL, NULL, now(), now() "
            + "FROM meter_anomalies WHERE superseded_at IS NULL;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "alerts");

        migrationBuilder.DropUniqueConstraint(
            name: "ak_meter_anomalies_organization_id_meter_id_id",
            table: "meter_anomalies");
    }
}
