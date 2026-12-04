using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GridWise.Api.Migrations;

/// <summary>
/// Adds the acknowledgment workflow to <c>alerts</c>: who acknowledged and
/// when, who resolved it with which operator resolution and note, and a
/// <c>version</c> bumped by every change (existing alerts start at 1). The
/// status, resolution and state checks are replaced by ones that also allow
/// <c>acknowledged</c>, <c>action_taken</c> and <c>expected_usage</c>.
/// <c>alert_events</c> keeps one append-only row per change (unique per alert
/// and version; a trigger refuses updates and deletes). Rollback: <c>Down</c>
/// refuses while any alert holds operator work, otherwise it drops the table,
/// the trigger function and the columns and restores the earlier checks.
/// </summary>
[DbContext(typeof(GridWiseDbContext))]
[Migration("20261204230000_AddAlertAcknowledgment")]
public partial class AddAlertAcknowledgment : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_resolution",
            table: "alerts");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_state",
            table: "alerts");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_status",
            table: "alerts");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "acknowledged_at",
            table: "alerts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "acknowledged_by_user_id",
            table: "alerts",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "resolution_note",
            table: "alerts",
            type: "character varying(500)",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "resolved_by_user_id",
            table: "alerts",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "version",
            table: "alerts",
            type: "integer",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.CreateTable(
            name: "alert_events",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                meter_id = table.Column<Guid>(type: "uuid", nullable: false),
                alert_id = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<int>(type: "integer", nullable: false),
                type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                resolution = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_alert_events", x => x.id);
                table.CheckConstraint("ck_alert_events_note", "note IS NULL OR (char_length(note) BETWEEN 1 AND 500)");
                table.CheckConstraint("ck_alert_events_resolution", "resolution IS NULL OR resolution IN ('superseded', 'action_taken', 'expected_usage')");
                table.CheckConstraint("ck_alert_events_shape", "(type = 'acknowledged' AND actor_user_id IS NOT NULL AND resolution IS NULL) OR (type = 'resolved' AND actor_user_id IS NOT NULL AND resolution IS NOT NULL AND resolution <> 'superseded' AND note IS NOT NULL) OR (type = 'superseded' AND actor_user_id IS NULL AND resolution IS NULL AND note IS NULL)");
                table.CheckConstraint("ck_alert_events_type", "type IN ('acknowledged', 'resolved', 'superseded')");
                table.CheckConstraint("ck_alert_events_version", "version >= 2");
                table.ForeignKey(
                    name: "fk_alert_events_alerts",
                    columns: x => new { x.organization_id, x.meter_id, x.alert_id },
                    principalTable: "alerts",
                    principalColumns: new[] { "organization_id", "meter_id", "id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_alert_events_users_actor",
                    column: x => x.actor_user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_alerts_acknowledged_by_user_id",
            table: "alerts",
            column: "acknowledged_by_user_id");

        migrationBuilder.CreateIndex(
            name: "ix_alerts_resolved_by_user_id",
            table: "alerts",
            column: "resolved_by_user_id");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_resolution",
            table: "alerts",
            sql: "resolution IS NULL OR resolution IN ('superseded', 'action_taken', 'expected_usage')");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_resolution_note",
            table: "alerts",
            sql: "resolution_note IS NULL OR (char_length(resolution_note) BETWEEN 1 AND 500)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_state",
            table: "alerts",
            sql: "(status = 'open' AND acknowledged_at IS NULL AND acknowledged_by_user_id IS NULL AND resolution IS NULL AND resolved_at IS NULL AND resolved_by_user_id IS NULL AND resolution_note IS NULL) OR (status = 'acknowledged' AND acknowledged_at IS NOT NULL AND acknowledged_by_user_id IS NOT NULL AND acknowledged_at >= raised_at AND resolution IS NULL AND resolved_at IS NULL AND resolved_by_user_id IS NULL AND resolution_note IS NULL) OR (status = 'resolved' AND resolution IS NOT NULL AND resolved_at IS NOT NULL AND resolved_at >= raised_at AND (acknowledged_at IS NULL) = (acknowledged_by_user_id IS NULL) AND (acknowledged_at IS NULL OR acknowledged_at >= raised_at) AND ((resolution = 'superseded' AND resolved_by_user_id IS NULL AND resolution_note IS NULL) OR (resolution <> 'superseded' AND resolved_by_user_id IS NOT NULL AND resolution_note IS NOT NULL)))");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_status",
            table: "alerts",
            sql: "status IN ('open', 'acknowledged', 'resolved')");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_version",
            table: "alerts",
            sql: "version >= 1");

        migrationBuilder.CreateIndex(
            name: "ix_alert_events_actor_user_id",
            table: "alert_events",
            column: "actor_user_id");

        migrationBuilder.CreateIndex(
            name: "ix_alert_events_organization_meter_alert",
            table: "alert_events",
            columns: new[] { "organization_id", "meter_id", "alert_id" });

        migrationBuilder.CreateIndex(
            name: "ux_alert_events_alert_version",
            table: "alert_events",
            columns: new[] { "alert_id", "version" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "fk_alerts_users_acknowledged_by",
            table: "alerts",
            column: "acknowledged_by_user_id",
            principalTable: "users",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "fk_alerts_users_resolved_by",
            table: "alerts",
            column: "resolved_by_user_id",
            principalTable: "users",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        // Events are history: never changed or removed.
        migrationBuilder.Sql("""
            CREATE FUNCTION alert_events_reject_change() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'alert events are append-only'
                    USING ERRCODE = 'restrict_violation';
            END;
            $$;
            """);

        migrationBuilder.Sql("""
            CREATE TRIGGER trg_alert_events_reject_change
                BEFORE UPDATE OR DELETE ON alert_events
                FOR EACH ROW EXECUTE FUNCTION alert_events_reject_change();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The old checks cannot hold operator work; refuse instead of losing it.
        migrationBuilder.Sql("""
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM alerts WHERE version > 1 AND (acknowledged_at IS NOT NULL
                        OR resolved_by_user_id IS NOT NULL)) THEN
                    RAISE EXCEPTION 'alerts were acknowledged or resolved by operators; export alert_events before rolling back'
                        USING ERRCODE = 'restrict_violation';
                END IF;
            END;
            $$;
            """);

        migrationBuilder.DropForeignKey(
            name: "fk_alerts_users_acknowledged_by",
            table: "alerts");

        migrationBuilder.DropForeignKey(
            name: "fk_alerts_users_resolved_by",
            table: "alerts");

        migrationBuilder.DropTable(
            name: "alert_events");

        // Dropping the table also drops its trigger.
        migrationBuilder.Sql("DROP FUNCTION IF EXISTS alert_events_reject_change();");

        migrationBuilder.DropIndex(
            name: "ix_alerts_acknowledged_by_user_id",
            table: "alerts");

        migrationBuilder.DropIndex(
            name: "ix_alerts_resolved_by_user_id",
            table: "alerts");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_resolution",
            table: "alerts");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_resolution_note",
            table: "alerts");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_state",
            table: "alerts");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_status",
            table: "alerts");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alerts_version",
            table: "alerts");

        migrationBuilder.DropColumn(
            name: "acknowledged_at",
            table: "alerts");

        migrationBuilder.DropColumn(
            name: "acknowledged_by_user_id",
            table: "alerts");

        migrationBuilder.DropColumn(
            name: "resolution_note",
            table: "alerts");

        migrationBuilder.DropColumn(
            name: "resolved_by_user_id",
            table: "alerts");

        migrationBuilder.DropColumn(
            name: "version",
            table: "alerts");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_resolution",
            table: "alerts",
            sql: "resolution IS NULL OR resolution IN ('superseded')");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_state",
            table: "alerts",
            sql: "(status = 'open' AND resolution IS NULL AND resolved_at IS NULL) OR (status = 'resolved' AND resolution IS NOT NULL AND resolved_at IS NOT NULL AND resolved_at >= raised_at)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alerts_status",
            table: "alerts",
            sql: "status IN ('open', 'resolved')");
    }
}
