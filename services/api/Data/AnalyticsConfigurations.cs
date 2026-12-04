using GridWise.Api.Analytics;
using GridWise.Api.Sites;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GridWise.Api.Data;

internal sealed class MeterBaselineConfiguration : IEntityTypeConfiguration<MeterBaseline>
{
    public void Configure(EntityTypeBuilder<MeterBaseline> b)
    {
        var intervals = string.Join(", ", MeterRules.IntervalMinutes);
        b.ToTable("meter_baselines", t =>
        {
            t.HasCheckConstraint("ck_meter_baselines_window", "window_end > window_start");
            t.HasCheckConstraint("ck_meter_baselines_interval_minutes", $"interval_minutes IN ({intervals})");
            t.HasCheckConstraint("ck_meter_baselines_rule_version", "rule_version > 0");
            t.HasCheckConstraint("ck_meter_baselines_counts",
                "expected_readings > 0 AND used_readings >= 0 AND excluded_readings >= 0 "
                + "AND used_readings + excluded_readings <= expected_readings");
            t.HasCheckConstraint("ck_meter_baselines_source_digest", "source_digest ~ '^[0-9a-f]{64}$'");
        });
        b.HasKey(x => x.Id).HasName("pk_meter_baselines");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.MeterId).HasColumnName("meter_id");
        b.Property(x => x.TimeZone).HasColumnName("time_zone").HasMaxLength(Building.TimeZoneMaxLength).IsRequired();
        b.Property(x => x.IntervalMinutes).HasColumnName("interval_minutes");
        b.Property(x => x.WindowStart).HasColumnName("window_start");
        b.Property(x => x.WindowEnd).HasColumnName("window_end");
        b.Property(x => x.RuleVersion).HasColumnName("rule_version");
        b.Property(x => x.ExpectedReadings).HasColumnName("expected_readings");
        b.Property(x => x.UsedReadings).HasColumnName("used_readings");
        b.Property(x => x.ExcludedReadings).HasColumnName("excluded_readings");
        b.Property(x => x.SourceDigest).HasColumnName("source_digest").HasMaxLength(64).IsFixedLength().IsRequired();
        b.Property(x => x.ComputedAt).HasColumnName("computed_at");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        // One baseline per meter, window end and rule version; concurrent workers meet here.
        b.HasIndex(x => new { x.MeterId, x.WindowEnd, x.RuleVersion })
            .IsUnique()
            .HasDatabaseName("ux_meter_baselines_meter_window_end_rule_version");
        // Latest baseline of a meter within an organization; also serves the composite foreign key.
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.WindowEnd })
            .HasDatabaseName("ix_meter_baselines_organization_meter_window_end");
        // Target of the anomaly evaluations' foreign key: a baseline of the same meter and organization.
        b.HasAlternateKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasName("ak_meter_baselines_organization_id_meter_id_id");

        b.HasOne(x => x.Meter)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.Id })
            .HasConstraintName("fk_meter_baselines_meters_organization_id_meter_id")
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MeterBaselineSlotConfiguration : IEntityTypeConfiguration<MeterBaselineSlot>
{
    /// <summary>
    /// Either no statistics, or all three with at least one sample and
    /// p10 ≤ median ≤ p90. Each column is tested with <c>IS NOT NULL</c>
    /// because a check that evaluates to NULL passes.
    /// </summary>
    public const string StatisticsCheck =
        "(median_kwh IS NULL AND p10_kwh IS NULL AND p90_kwh IS NULL) OR "
        + "(median_kwh IS NOT NULL AND p10_kwh IS NOT NULL AND p90_kwh IS NOT NULL AND sample_count > 0 "
        + "AND p10_kwh >= 0 AND p10_kwh <= median_kwh AND median_kwh <= p90_kwh)";

    public void Configure(EntityTypeBuilder<MeterBaselineSlot> b)
    {
        var dayTypes = string.Join(", ", BaselineRules.DayTypes.Select(d => $"'{d}'"));
        b.ToTable("meter_baseline_slots", t =>
        {
            t.HasCheckConstraint("ck_meter_baseline_slots_day_type", $"day_type IN ({dayTypes})");
            t.HasCheckConstraint("ck_meter_baseline_slots_slot_minute",
                $"slot_minute >= 0 AND slot_minute < {BaselineRules.MinutesPerDay} AND slot_minute % 5 = 0");
            t.HasCheckConstraint("ck_meter_baseline_slots_sample_count", "sample_count >= 0");
            t.HasCheckConstraint("ck_meter_baseline_slots_statistics", StatisticsCheck);
        });
        b.HasKey(x => new { x.BaselineId, x.DayType, x.SlotMinute }).HasName("pk_meter_baseline_slots");
        b.Property(x => x.BaselineId).HasColumnName("baseline_id");
        b.Property(x => x.DayType).HasColumnName("day_type").HasMaxLength(8).IsRequired();
        b.Property(x => x.SlotMinute).HasColumnName("slot_minute");
        b.Property(x => x.SampleCount).HasColumnName("sample_count");
        // Median of two three-decimal readings can need a fourth decimal.
        b.Property(x => x.MedianKwh).HasColumnName("median_kwh").HasPrecision(13, 4);
        b.Property(x => x.P10Kwh).HasColumnName("p10_kwh").HasPrecision(13, 4);
        b.Property(x => x.P90Kwh).HasColumnName("p90_kwh").HasPrecision(13, 4);

        b.HasOne(x => x.Baseline)
            .WithMany(x => x.Slots)
            .HasForeignKey(x => x.BaselineId)
            .HasConstraintName("fk_meter_baseline_slots_meter_baselines_baseline_id")
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AnomalyEvaluationConfiguration : IEntityTypeConfiguration<AnomalyEvaluation>
{
    public void Configure(EntityTypeBuilder<AnomalyEvaluation> b)
    {
        b.ToTable("anomaly_evaluations", t =>
        {
            t.HasCheckConstraint("ck_anomaly_evaluations_day", "day_end > day_start");
            t.HasCheckConstraint("ck_anomaly_evaluations_rule_version", "rule_version > 0");
            t.HasCheckConstraint("ck_anomaly_evaluations_counts",
                "expected_readings > 0 AND compared_readings >= 0 AND unknown_readings >= 0 "
                + "AND excluded_readings >= 0 AND anomaly_count >= 0 "
                + "AND compared_readings + unknown_readings + excluded_readings <= expected_readings");
            t.HasCheckConstraint("ck_anomaly_evaluations_source_digest", "source_digest ~ '^[0-9a-f]{64}$'");
        });
        b.HasKey(x => x.Id).HasName("pk_anomaly_evaluations");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.MeterId).HasColumnName("meter_id");
        b.Property(x => x.LocalDate).HasColumnName("local_date");
        b.Property(x => x.RuleVersion).HasColumnName("rule_version");
        b.Property(x => x.BaselineId).HasColumnName("baseline_id");
        b.Property(x => x.TimeZone).HasColumnName("time_zone").HasMaxLength(Building.TimeZoneMaxLength).IsRequired();
        b.Property(x => x.DayStart).HasColumnName("day_start");
        b.Property(x => x.DayEnd).HasColumnName("day_end");
        b.Property(x => x.ExpectedReadings).HasColumnName("expected_readings");
        b.Property(x => x.ComparedReadings).HasColumnName("compared_readings");
        b.Property(x => x.UnknownReadings).HasColumnName("unknown_readings");
        b.Property(x => x.ExcludedReadings).HasColumnName("excluded_readings");
        b.Property(x => x.AnomalyCount).HasColumnName("anomaly_count");
        b.Property(x => x.SourceDigest).HasColumnName("source_digest").HasMaxLength(64).IsFixedLength().IsRequired();
        b.Property(x => x.EvaluatedAt).HasColumnName("evaluated_at");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        // One evaluation per meter, local day and rule version; concurrent workers meet here.
        b.HasIndex(x => new { x.MeterId, x.LocalDate, x.RuleVersion })
            .IsUnique()
            .HasDatabaseName("ux_anomaly_evaluations_meter_local_date_rule_version");
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.LocalDate })
            .HasDatabaseName("ix_anomaly_evaluations_organization_meter_local_date");
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.BaselineId })
            .HasDatabaseName("ix_anomaly_evaluations_organization_meter_baseline");
        // Target of the anomalies' composite foreign key.
        b.HasAlternateKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasName("ak_anomaly_evaluations_organization_id_meter_id_id");

        b.HasOne(x => x.Meter)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.Id })
            .HasConstraintName("fk_anomaly_evaluations_meters_organization_id_meter_id")
            .OnDelete(DeleteBehavior.Restrict);
        // The baseline must belong to the same meter and organization.
        b.HasOne(x => x.Baseline)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId, x.BaselineId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasConstraintName("fk_anomaly_evaluations_meter_baselines_baseline")
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MeterAnomalyConfiguration : IEntityTypeConfiguration<MeterAnomaly>
{
    public void Configure(EntityTypeBuilder<MeterAnomaly> b)
    {
        var kinds = string.Join(", ", AnomalyRules.Kinds.Select(k => $"'{k}'"));
        var severities = string.Join(", ", AnomalyRules.Severities.Select(s => $"'{s}'"));
        b.ToTable("meter_anomalies", t =>
        {
            t.HasCheckConstraint("ck_meter_anomalies_kind", $"kind IN ({kinds})");
            t.HasCheckConstraint("ck_meter_anomalies_severity", $"severity IN ({severities})");
            t.HasCheckConstraint("ck_meter_anomalies_rule_version", "rule_version > 0");
            t.HasCheckConstraint("ck_meter_anomalies_period", "ends_at > starts_at");
            t.HasCheckConstraint("ck_meter_anomalies_reading_count", $"reading_count >= {AnomalyRules.MinReadings}");
            // Every reading is above its slot's median, and p90 is never below the median.
            t.HasCheckConstraint("ck_meter_anomalies_energy",
                "expected_kwh >= 0 AND upper_kwh >= expected_kwh AND observed_kwh > expected_kwh");
            t.HasCheckConstraint("ck_meter_anomalies_superseded_at",
                "superseded_at IS NULL OR superseded_at >= detected_at");
        });
        b.HasKey(x => x.Id).HasName("pk_meter_anomalies");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.MeterId).HasColumnName("meter_id");
        b.Property(x => x.EvaluationId).HasColumnName("evaluation_id");
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
        b.Property(x => x.Severity).HasColumnName("severity").HasMaxLength(8).IsRequired();
        b.Property(x => x.RuleVersion).HasColumnName("rule_version");
        b.Property(x => x.LocalDate).HasColumnName("local_date");
        b.Property(x => x.StartsAt).HasColumnName("starts_at");
        b.Property(x => x.EndsAt).HasColumnName("ends_at");
        b.Property(x => x.ReadingCount).HasColumnName("reading_count");
        // Sums of up to 288 readings (numeric(12,3)) and of medians/p90s (numeric(13,4)).
        b.Property(x => x.ObservedKwh).HasColumnName("observed_kwh").HasPrecision(15, 3);
        b.Property(x => x.ExpectedKwh).HasColumnName("expected_kwh").HasPrecision(17, 4);
        b.Property(x => x.UpperKwh).HasColumnName("upper_kwh").HasPrecision(17, 4);
        b.Property(x => x.DetectedAt).HasColumnName("detected_at");
        b.Property(x => x.SupersededAt).HasColumnName("superseded_at");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        // At most one current anomaly per meter, rule version and start.
        b.HasIndex(x => new { x.MeterId, x.RuleVersion, x.StartsAt })
            .IsUnique()
            .HasFilter("superseded_at IS NULL")
            .HasDatabaseName("ux_meter_anomalies_current_meter_rule_version_starts_at");
        // Current anomalies of an organization, newest first (alerts and the inbox read this).
        b.HasIndex(x => new { x.OrganizationId, x.StartsAt })
            .HasFilter("superseded_at IS NULL")
            .HasDatabaseName("ix_meter_anomalies_current_organization_starts_at");
        b.HasIndex(x => new { x.OrganizationId, x.MeterId, x.EvaluationId })
            .HasDatabaseName("ix_meter_anomalies_organization_meter_evaluation");
        // Target of the alerts' foreign key: an anomaly of the same meter and organization.
        b.HasAlternateKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasName("ak_meter_anomalies_organization_id_meter_id_id");

        b.HasOne(x => x.Evaluation)
            .WithMany(x => x.Anomalies)
            .HasForeignKey(x => new { x.OrganizationId, x.MeterId, x.EvaluationId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.MeterId, x.Id })
            .HasConstraintName("fk_meter_anomalies_anomaly_evaluations_evaluation")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
