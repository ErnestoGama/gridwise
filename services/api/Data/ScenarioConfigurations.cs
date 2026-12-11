using GridWise.Api.Scenarios;
using GridWise.Api.Sites;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GridWise.Api.Data;

internal sealed class ScenarioConfiguration : IEntityTypeConfiguration<Scenario>
{
    public void Configure(EntityTypeBuilder<Scenario> b)
    {
        b.ToTable("scenarios", t =>
        {
            t.HasCheckConstraint("ck_scenarios_name",
                $"char_length(name) BETWEEN 1 AND {ScenarioRules.NameMaxLength} AND name = btrim(name)");
            t.HasCheckConstraint("ck_scenarios_latest_version", "latest_version >= 1");
        });
        b.HasKey(x => x.Id).HasName("pk_scenarios");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.BuildingId).HasColumnName("building_id");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(ScenarioRules.NameMaxLength).IsRequired();
        b.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
        // Checked on every update, so two writers who both saw version N
        // cannot both add version N + 1.
        b.Property(x => x.LatestVersion).HasColumnName("latest_version").HasDefaultValue(1).IsConcurrencyToken();
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        b.HasIndex(x => new { x.OrganizationId, x.BuildingId, x.Name }).IsUnique()
            .HasDatabaseName("ux_scenarios_organization_building_name");
        // The list: newest first.
        b.HasIndex(x => new { x.OrganizationId, x.CreatedAt, x.Id }).HasDatabaseName("ix_scenarios_organization_created_at");
        b.HasIndex(x => x.CreatedByUserId).HasDatabaseName("ix_scenarios_created_by_user_id");
        // Target of the versions' foreign key: a scenario of the same organization.
        b.HasAlternateKey(x => new { x.OrganizationId, x.Id }).HasName("ak_scenarios_organization_id_id");

        b.HasOne(x => x.Building)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.BuildingId })
            .HasPrincipalKey(nameof(Building.OrganizationId), nameof(Building.Id))
            .HasConstraintName("fk_scenarios_buildings_organization_id_building_id")
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.CreatedBy)
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .HasConstraintName("fk_scenarios_users_created_by")
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ScenarioVersionConfiguration : IEntityTypeConfiguration<ScenarioVersion>
{
    public void Configure(EntityTypeBuilder<ScenarioVersion> b)
    {
        b.ToTable("scenario_versions", t =>
        {
            t.HasCheckConstraint("ck_scenario_versions_version", "version >= 1");
            t.HasCheckConstraint("ck_scenario_versions_period",
                $"period_to >= period_from AND period_to - period_from < {ScenarioRules.MaxDays}");
            t.HasCheckConstraint("ck_scenario_versions_digest", "content_digest ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_scenario_versions_note",
                $"note IS NULL OR (char_length(note) BETWEEN 1 AND {ScenarioRules.NoteMaxLength})");
        });
        b.HasKey(x => x.Id).HasName("pk_scenario_versions");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.ScenarioId).HasColumnName("scenario_id");
        b.Property(x => x.Version).HasColumnName("version");
        b.Property(x => x.PeriodFrom).HasColumnName("period_from");
        b.Property(x => x.PeriodTo).HasColumnName("period_to");
        b.Property(x => x.Note).HasColumnName("note").HasMaxLength(ScenarioRules.NoteMaxLength);
        b.Property(x => x.ContentDigest).HasColumnName("content_digest").HasMaxLength(64).IsFixedLength().IsRequired();
        b.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");

        // One row per version number: concurrent writers cannot both store version N.
        b.HasIndex(x => new { x.ScenarioId, x.Version }).IsUnique().HasDatabaseName("ux_scenario_versions_scenario_version");
        b.HasIndex(x => new { x.OrganizationId, x.ScenarioId }).HasDatabaseName("ix_scenario_versions_organization_scenario");
        b.HasIndex(x => x.CreatedByUserId).HasDatabaseName("ix_scenario_versions_created_by_user_id");

        b.HasOne<Scenario>()
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.ScenarioId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.Id })
            .HasConstraintName("fk_scenario_versions_scenarios")
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.CreatedBy)
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .HasConstraintName("fk_scenario_versions_users_created_by")
            .OnDelete(DeleteBehavior.Restrict);
        b.HasMany(x => x.Changes)
            .WithOne()
            .HasForeignKey(x => x.ScenarioVersionId)
            .HasConstraintName("fk_scenario_changes_scenario_versions")
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ScenarioChangeConfiguration : IEntityTypeConfiguration<ScenarioChange>
{
    public void Configure(EntityTypeBuilder<ScenarioChange> b)
    {
        var kinds = string.Join(", ", ScenarioRules.Kinds.Select(k => $"'{k}'"));
        b.ToTable("scenario_changes", t =>
        {
            t.HasCheckConstraint("ck_scenario_changes_kind", $"kind IN ({kinds})");
            t.HasCheckConstraint("ck_scenario_changes_position", $"position BETWEEN 0 AND {ScenarioRules.MaxChanges - 1}");
            t.HasCheckConstraint("ck_scenario_changes_days_mask", "days_mask BETWEEN 1 AND 127");
            t.HasCheckConstraint("ck_scenario_changes_window",
                "start_minute >= 0 AND end_minute <= 1440 AND start_minute < end_minute "
                + "AND start_minute % 15 = 0 AND end_minute % 15 = 0");
            t.HasCheckConstraint("ck_scenario_changes_percent", "percent BETWEEN 1 AND 100");
            t.HasCheckConstraint("ck_scenario_changes_shape", ScenarioRules.ChangeShapeCheck);
        });
        b.HasKey(x => new { x.ScenarioVersionId, x.Position }).HasName("pk_scenario_changes");
        b.Property(x => x.ScenarioVersionId).HasColumnName("scenario_version_id");
        b.Property(x => x.Position).HasColumnName("position");
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired();
        b.Property(x => x.DaysMask).HasColumnName("days_mask");
        b.Property(x => x.StartMinute).HasColumnName("start_minute");
        b.Property(x => x.EndMinute).HasColumnName("end_minute");
        b.Property(x => x.Percent).HasColumnName("percent");
        b.Property(x => x.ShiftMinutes).HasColumnName("shift_minutes");
    }
}
