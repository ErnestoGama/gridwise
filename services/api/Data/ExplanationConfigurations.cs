using GridWise.Api.Explanations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GridWise.Api.Data;

internal sealed class AlertExplanationConfiguration : IEntityTypeConfiguration<AlertExplanation>
{
    public void Configure(EntityTypeBuilder<AlertExplanation> b)
    {
        var statuses = string.Join(", ", ExplanationRules.Statuses.Select(s => $"'{s}'"));
        b.ToTable("alert_explanations", t =>
        {
            t.HasCheckConstraint("ck_alert_explanations_status", $"status IN ({statuses})");
            t.HasCheckConstraint("ck_alert_explanations_digest", "evidence_digest ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_alert_explanations_tokens", "input_tokens >= 0 AND output_tokens >= 0");
            t.HasCheckConstraint("ck_alert_explanations_model",
                "char_length(model_name) BETWEEN 1 AND 100 AND char_length(model_version) BETWEEN 1 AND 50 "
                + "AND char_length(prompt_version) BETWEEN 1 AND 50");
            t.HasCheckConstraint("ck_alert_explanations_json",
                "jsonb_typeof(evidence) = 'array' AND jsonb_typeof(content) = 'object'");
        });
        b.HasKey(x => x.Id).HasName("pk_alert_explanations");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.MeterId).HasColumnName("meter_id");
        b.Property(x => x.AlertId).HasColumnName("alert_id");
        b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        b.Property(x => x.ModelName).HasColumnName("model_name").HasMaxLength(100).IsRequired();
        b.Property(x => x.ModelVersion).HasColumnName("model_version").HasMaxLength(50).IsRequired();
        b.Property(x => x.PromptVersion).HasColumnName("prompt_version").HasMaxLength(50).IsRequired();
        b.Property(x => x.Evidence).HasColumnName("evidence").HasColumnType("jsonb").IsRequired();
        b.Property(x => x.EvidenceDigest).HasColumnName("evidence_digest").HasMaxLength(64).IsFixedLength().IsRequired();
        b.Property(x => x.Content).HasColumnName("content").HasColumnType("jsonb").IsRequired();
        b.Property(x => x.InputTokens).HasColumnName("input_tokens");
        b.Property(x => x.OutputTokens).HasColumnName("output_tokens");
        b.Property(x => x.RequestedByUserId).HasColumnName("requested_by_user_id");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");

        // One draft per alert, evidence, model and prompt: concurrent requests store it once.
        b.HasIndex(x => new { x.AlertId, x.EvidenceDigest, x.ModelName, x.ModelVersion, x.PromptVersion })
            .IsUnique().HasDatabaseName("ux_alert_explanations_source");
        // Drafts of an alert newest first; also serves the composite foreign key.
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.AlertId, x.CreatedAt })
            .HasDatabaseName("ix_alert_explanations_alert_created_at");
        // The daily token budget per organization.
        b.HasIndex(x => new { x.OrganizationId, x.CreatedAt }).HasDatabaseName("ix_alert_explanations_organization_created_at");
        b.HasIndex(x => x.RequestedByUserId).HasDatabaseName("ix_alert_explanations_requested_by_user_id");

        // The alert must belong to the same meter and organization.
        b.HasOne(x => x.Alert)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId, x.AlertId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasConstraintName("fk_alert_explanations_alerts")
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.RequestedBy)
            .WithMany()
            .HasForeignKey(x => x.RequestedByUserId)
            .HasConstraintName("fk_alert_explanations_users_requested_by")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
