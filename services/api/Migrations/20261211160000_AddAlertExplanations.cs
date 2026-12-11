using GridWise.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GridWise.Api.Migrations;

/// <summary>
/// Adds <c>alert_explanations</c>: model-written drafts explaining an alert,
/// with the evidence the model saw (jsonb + SHA-256), the model, its version
/// and the prompt version, token counts and who asked. Each draft belongs to
/// an alert of the same meter and organization (composite key); one draft per
/// alert, evidence, model and prompt (unique index). Drafts are append-only:
/// a trigger refuses updates and deletes. Rollback: <c>Down</c> drops the
/// table and the trigger function; drafts are advice, nothing depends on them.
/// </summary>
[DbContext(typeof(GridWiseDbContext))]
[Migration("20261211160000_AddAlertExplanations")]
public partial class AddAlertExplanations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "alert_explanations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                meter_id = table.Column<Guid>(type: "uuid", nullable: false),
                alert_id = table.Column<Guid>(type: "uuid", nullable: false),
                status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                model_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                model_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                prompt_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                evidence = table.Column<string>(type: "jsonb", nullable: false),
                evidence_digest = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                content = table.Column<string>(type: "jsonb", nullable: false),
                input_tokens = table.Column<int>(type: "integer", nullable: false),
                output_tokens = table.Column<int>(type: "integer", nullable: false),
                requested_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_alert_explanations", x => x.id);
                table.CheckConstraint("ck_alert_explanations_digest", "evidence_digest ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("ck_alert_explanations_json", "jsonb_typeof(evidence) = 'array' AND jsonb_typeof(content) = 'object'");
                table.CheckConstraint("ck_alert_explanations_model", "char_length(model_name) BETWEEN 1 AND 100 AND char_length(model_version) BETWEEN 1 AND 50 AND char_length(prompt_version) BETWEEN 1 AND 50");
                table.CheckConstraint("ck_alert_explanations_status", "status IN ('draft')");
                table.CheckConstraint("ck_alert_explanations_tokens", "input_tokens >= 0 AND output_tokens >= 0");
                table.ForeignKey(
                    name: "fk_alert_explanations_alerts",
                    columns: x => new { x.organization_id, x.meter_id, x.alert_id },
                    principalTable: "alerts",
                    principalColumns: new[] { "organization_id", "meter_id", "id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_alert_explanations_users_requested_by",
                    column: x => x.requested_by_user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_alert_explanations_alert_created_at",
            table: "alert_explanations",
            columns: new[] { "organization_id", "meter_id", "alert_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_alert_explanations_organization_created_at",
            table: "alert_explanations",
            columns: new[] { "organization_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_alert_explanations_requested_by_user_id",
            table: "alert_explanations",
            column: "requested_by_user_id");

        migrationBuilder.CreateIndex(
            name: "ux_alert_explanations_source",
            table: "alert_explanations",
            columns: new[] { "alert_id", "evidence_digest", "model_name", "model_version", "prompt_version" },
            unique: true);

        // A draft records what the model said about exactly this evidence.
        migrationBuilder.Sql("""
            CREATE FUNCTION alert_explanations_reject_change() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'alert explanations are append-only'
                    USING ERRCODE = 'restrict_violation';
            END;
            $$;
            """);

        migrationBuilder.Sql("""
            CREATE TRIGGER trg_alert_explanations_reject_change
                BEFORE UPDATE OR DELETE ON alert_explanations
                FOR EACH ROW EXECUTE FUNCTION alert_explanations_reject_change();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "alert_explanations");

        // Dropping the table also drops its trigger.
        migrationBuilder.Sql("DROP FUNCTION IF EXISTS alert_explanations_reject_change();");
    }
}
