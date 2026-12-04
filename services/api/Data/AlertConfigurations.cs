using GridWise.Api.Alerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GridWise.Api.Data;

internal sealed class AlertConfiguration : IEntityTypeConfiguration<Alert>
{
    public void Configure(EntityTypeBuilder<Alert> b)
    {
        var statuses = string.Join(", ", AlertRules.Statuses.Select(s => $"'{s}'"));
        var resolutions = string.Join(", ", AlertRules.Resolutions.Select(r => $"'{r}'"));
        b.ToTable("alerts", t =>
        {
            t.HasCheckConstraint("ck_alerts_status", $"status IN ({statuses})");
            t.HasCheckConstraint("ck_alerts_resolution", $"resolution IS NULL OR resolution IN ({resolutions})");
            t.HasCheckConstraint("ck_alerts_state", AlertRules.StateCheck);
            t.HasCheckConstraint("ck_alerts_replaces_alert_id", "replaces_alert_id IS NULL OR replaces_alert_id <> id");
        });
        b.HasKey(x => x.Id).HasName("pk_alerts");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.MeterId).HasColumnName("meter_id");
        b.Property(x => x.AnomalyId).HasColumnName("anomaly_id");
        b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        b.Property(x => x.Resolution).HasColumnName("resolution").HasMaxLength(16);
        b.Property(x => x.RaisedAt).HasColumnName("raised_at");
        b.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
        b.Property(x => x.ReplacesAlertId).HasColumnName("replaces_alert_id");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        // One alert per anomaly; concurrent workers cannot raise it twice.
        b.HasIndex(x => x.AnomalyId).IsUnique().HasDatabaseName("ux_alerts_anomaly_id");
        // An alert is replaced at most once (PostgreSQL unique indexes allow many NULLs).
        b.HasIndex(x => x.ReplacesAlertId).IsUnique().HasDatabaseName("ux_alerts_replaces_alert_id");
        // The inbox: alerts of an organization by status, newest first.
        b.HasIndex(x => new { x.OrganizationId, x.Status, x.RaisedAt, x.Id })
            .HasDatabaseName("ix_alerts_organization_status_raised_at");
        b.HasIndex(x => new { x.OrganizationId, x.RaisedAt, x.Id })
            .HasDatabaseName("ix_alerts_organization_raised_at");
        // Serve the composite foreign keys.
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.AnomalyId })
            .HasDatabaseName("ix_alerts_organization_meter_anomaly");
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.ReplacesAlertId })
            .HasDatabaseName("ix_alerts_organization_meter_replaces_alert");
        // Target of the replacement's foreign key: an alert of the same meter and organization.
        b.HasAlternateKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasName("ak_alerts_organization_id_meter_id_id");

        b.HasOne(x => x.Meter)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.Id })
            .HasConstraintName("fk_alerts_meters_organization_id_meter_id")
            .OnDelete(DeleteBehavior.Restrict);
        // The anomaly must belong to the same meter and organization.
        b.HasOne(x => x.Anomaly)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId, x.AnomalyId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasConstraintName("fk_alerts_meter_anomalies_anomaly")
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Alert>()
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId, x.ReplacesAlertId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasConstraintName("fk_alerts_alerts_replaces")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
