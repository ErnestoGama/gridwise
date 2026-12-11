using GridWise.Api.Alerts;
using GridWise.Api.Analytics;
using GridWise.Api.Explanations;
using GridWise.Api.Identity;
using GridWise.Api.Scenarios;
using GridWise.Api.Sites;
using GridWise.Api.Tariffs;
using GridWise.Api.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace GridWise.Api.Data;

public sealed class GridWiseDbContext(DbContextOptions<GridWiseDbContext> options, TimeProvider clock)
    : DbContext(options)
{
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Building> Buildings => Set<Building>();
    public DbSet<Meter> Meters => Set<Meter>();
    public DbSet<MeterReading> MeterReadings => Set<MeterReading>();
    public DbSet<TelemetryBatch> TelemetryBatches => Set<TelemetryBatch>();
    public DbSet<TelemetryBatchConflict> TelemetryBatchConflicts => Set<TelemetryBatchConflict>();
    public DbSet<ReadingQualityFlag> ReadingQualityFlags => Set<ReadingQualityFlag>();
    public DbSet<Tariff> Tariffs => Set<Tariff>();
    public DbSet<TariffPeriod> TariffPeriods => Set<TariffPeriod>();
    public DbSet<BuildingTariff> BuildingTariffs => Set<BuildingTariff>();
    public DbSet<MeterBaseline> MeterBaselines => Set<MeterBaseline>();
    public DbSet<MeterBaselineSlot> MeterBaselineSlots => Set<MeterBaselineSlot>();
    public DbSet<AnomalyEvaluation> AnomalyEvaluations => Set<AnomalyEvaluation>();
    public DbSet<MeterAnomaly> MeterAnomalies => Set<MeterAnomaly>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();
    public DbSet<AlertExplanation> AlertExplanations => Set<AlertExplanation>();
    public DbSet<Scenario> Scenarios => Set<Scenario>();
    public DbSet<ScenarioVersion> ScenarioVersions => Set<ScenarioVersion>();
    public DbSet<ScenarioChange> ScenarioChanges => Set<ScenarioChange>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(GridWiseDbContext).Assembly);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTimestamps();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampTimestamps();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void StampTimestamps()
    {
        var now = clock.GetUtcNow();
        foreach (var entry in ChangeTracker.Entries<ITimestamped>())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Entity.CreatedAt = now;
                entry.Entity.UpdatedAt = now;
            }
            else if (entry.State == EntityState.Modified)
            {
                entry.Property(e => e.CreatedAt).IsModified = false;
                entry.Entity.UpdatedAt = now;
            }
        }
    }
}
