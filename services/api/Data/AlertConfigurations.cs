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
            t.HasCheckConstraint("ck_alerts_version", "version >= 1");
            t.HasCheckConstraint("ck_alerts_resolution_note",
                $"resolution_note IS NULL OR (char_length(resolution_note) BETWEEN 1 AND {AlertRules.NoteMaxLength})");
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
        b.Property(x => x.AcknowledgedAt).HasColumnName("acknowledged_at");
        b.Property(x => x.AcknowledgedByUserId).HasColumnName("acknowledged_by_user_id");
        b.Property(x => x.ResolvedByUserId).HasColumnName("resolved_by_user_id");
        b.Property(x => x.ResolutionNote).HasColumnName("resolution_note").HasMaxLength(AlertRules.NoteMaxLength);
        // Checked on every update, so a change made from a stale read (another
        // operator, or the worker superseding the alert) fails instead of
        // overwriting it.
        b.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1).IsConcurrencyToken();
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
        b.HasIndex(x => x.AcknowledgedByUserId).HasDatabaseName("ix_alerts_acknowledged_by_user_id");
        b.HasIndex(x => x.ResolvedByUserId).HasDatabaseName("ix_alerts_resolved_by_user_id");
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
        // Users who worked an alert stay on record.
        b.HasOne(x => x.AcknowledgedBy)
            .WithMany()
            .HasForeignKey(x => x.AcknowledgedByUserId)
            .HasConstraintName("fk_alerts_users_acknowledged_by")
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.ResolvedBy)
            .WithMany()
            .HasForeignKey(x => x.ResolvedByUserId)
            .HasConstraintName("fk_alerts_users_resolved_by")
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class AlertEventConfiguration : IEntityTypeConfiguration<AlertEvent>
{
    public void Configure(EntityTypeBuilder<AlertEvent> b)
    {
        var types = string.Join(", ", AlertRules.EventTypes.Select(s => $"'{s}'"));
        var resolutions = string.Join(", ", AlertRules.Resolutions.Select(r => $"'{r}'"));
        b.ToTable("alert_events", t =>
        {
            t.HasCheckConstraint("ck_alert_events_type", $"type IN ({types})");
            t.HasCheckConstraint("ck_alert_events_resolution", $"resolution IS NULL OR resolution IN ({resolutions})");
            t.HasCheckConstraint("ck_alert_events_shape", AlertRules.EventCheck);
            // Version 1 is the raise itself, recorded on the alert.
            t.HasCheckConstraint("ck_alert_events_version", "version >= 2");
            t.HasCheckConstraint("ck_alert_events_note",
                $"note IS NULL OR (char_length(note) BETWEEN 1 AND {AlertRules.NoteMaxLength})");
        });
        b.HasKey(x => x.Id).HasName("pk_alert_events");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.MeterId).HasColumnName("meter_id");
        b.Property(x => x.AlertId).HasColumnName("alert_id");
        b.Property(x => x.Version).HasColumnName("version");
        b.Property(x => x.Type).HasColumnName("type").HasMaxLength(16).IsRequired();
        b.Property(x => x.Resolution).HasColumnName("resolution").HasMaxLength(16);
        b.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
        b.Property(x => x.Note).HasColumnName("note").HasMaxLength(AlertRules.NoteMaxLength);
        b.Property(x => x.OccurredAt).HasColumnName("occurred_at");

        // One change per alert version: two writers from the same version cannot both record one.
        b.HasIndex(x => new { x.AlertId, x.Version }).IsUnique().HasDatabaseName("ux_alert_events_alert_version");
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.AlertId })
            .HasDatabaseName("ix_alert_events_organization_meter_alert");
        b.HasIndex(x => x.ActorUserId).HasDatabaseName("ix_alert_events_actor_user_id");

        // The alert must belong to the same meter and organization.
        b.HasOne<Alert>()
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId, x.AlertId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasConstraintName("fk_alert_events_alerts")
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.Actor)
            .WithMany()
            .HasForeignKey(x => x.ActorUserId)
            .HasConstraintName("fk_alert_events_users_actor")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
