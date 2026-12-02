using GridWise.Api.Tariffs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GridWise.Api.Data;

internal sealed class TariffConfiguration : IEntityTypeConfiguration<Tariff>
{
    public void Configure(EntityTypeBuilder<Tariff> b)
    {
        var currencies = string.Join(", ", TariffRules.Currencies.Keys.Order(StringComparer.Ordinal).Select(c => $"'{c}'"));
        b.ToTable("tariffs", t =>
        {
            t.HasCheckConstraint("ck_tariffs_name", "length(btrim(name)) > 0");
            t.HasCheckConstraint("ck_tariffs_currency", $"currency IN ({currencies})");
        });
        b.HasKey(x => x.Id).HasName("pk_tariffs");
        // Target of the building assignments' composite foreign key: a building can only use its own organization's tariffs.
        b.HasAlternateKey(x => new { x.OrganizationId, x.Id }).HasName("ak_tariffs_organization_id_id");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(Tariff.NameMaxLength).IsRequired();
        b.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3).IsFixedLength().IsRequired();
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        b.HasIndex(x => new { x.OrganizationId, x.Name }).IsUnique().HasDatabaseName("ux_tariffs_organization_name");

        b.HasOne(x => x.Organization)
            .WithMany()
            .HasForeignKey(x => x.OrganizationId)
            .HasConstraintName("fk_tariffs_organizations_organization_id")
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class TariffPeriodConfiguration : IEntityTypeConfiguration<TariffPeriod>
{
    public void Configure(EntityTypeBuilder<TariffPeriod> b)
    {
        b.ToTable("tariff_periods", t =>
        {
            t.HasCheckConstraint("ck_tariff_periods_name", "length(btrim(name)) > 0");
            t.HasCheckConstraint("ck_tariff_periods_position", $"position >= 0 AND position < {Tariff.MaxPeriods}");
            t.HasCheckConstraint("ck_tariff_periods_days_mask", $"days_mask BETWEEN 1 AND {TariffDays.AllDays}");
            t.HasCheckConstraint("ck_tariff_periods_minutes",
                $"start_minute >= 0 AND end_minute <= {TariffRules.MinutesPerDay} AND start_minute < end_minute "
                + $"AND start_minute % {TariffRules.SlotMinutes} = 0 AND end_minute % {TariffRules.SlotMinutes} = 0");
            t.HasCheckConstraint("ck_tariff_periods_rate",
                $"rate_per_kwh >= 0 AND rate_per_kwh <= {TariffRules.MaxRatePerKwh}");
        });
        b.HasKey(x => new { x.TariffId, x.Position }).HasName("pk_tariff_periods");
        b.Property(x => x.TariffId).HasColumnName("tariff_id");
        b.Property(x => x.Position).HasColumnName("position");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(TariffPeriod.NameMaxLength).IsRequired();
        b.Property(x => x.DaysMask).HasColumnName("days_mask");
        b.Property(x => x.StartMinute).HasColumnName("start_minute");
        b.Property(x => x.EndMinute).HasColumnName("end_minute");
        b.Property(x => x.RatePerKwh).HasColumnName("rate_per_kwh").HasPrecision(12, TariffRules.RateScale);

        // Periods live and die with their tariff (tariffs themselves are never deleted through the API).
        b.HasOne(x => x.Tariff)
            .WithMany(x => x.Periods)
            .HasForeignKey(x => x.TariffId)
            .HasConstraintName("fk_tariff_periods_tariffs_tariff_id")
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class BuildingTariffConfiguration : IEntityTypeConfiguration<BuildingTariff>
{
    public void Configure(EntityTypeBuilder<BuildingTariff> b)
    {
        b.ToTable("building_tariffs", t =>
            t.HasCheckConstraint("ck_building_tariffs_effective_from",
                "effective_from BETWEEN DATE '2000-01-01' AND DATE '2100-12-31'"));
        b.HasKey(x => x.Id).HasName("pk_building_tariffs");
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.OrganizationId).HasColumnName("organization_id");
        b.Property(x => x.BuildingId).HasColumnName("building_id");
        b.Property(x => x.TariffId).HasColumnName("tariff_id");
        b.Property(x => x.EffectiveFrom).HasColumnName("effective_from");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        b.HasIndex(x => new { x.BuildingId, x.EffectiveFrom }).IsUnique().HasDatabaseName("ux_building_tariffs_building_effective_from");
        b.HasIndex(x => new { x.OrganizationId, x.BuildingId }).HasDatabaseName("ix_building_tariffs_organization_building");
        b.HasIndex(x => new { x.OrganizationId, x.TariffId }).HasDatabaseName("ix_building_tariffs_organization_tariff");

        b.HasOne(x => x.Building)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.BuildingId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.Id })
            .HasConstraintName("fk_building_tariffs_buildings_organization_id_building_id")
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.Tariff)
            .WithMany()
            .HasForeignKey(x => new { x.OrganizationId, x.TariffId })
            .HasPrincipalKey(x => new { x.OrganizationId, x.Id })
            .HasConstraintName("fk_building_tariffs_tariffs_organization_id_tariff_id")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
