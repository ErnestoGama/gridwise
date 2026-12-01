using GridWise.Api.Identity;
using GridWise.Api.Sites;

namespace GridWise.Api.Tariffs;

/// <summary>
/// A time-of-use electricity tariff owned by one organization: a currency and a
/// set of weekly periods, each with a price per kWh. Tariffs are immutable once
/// created so costs calculated with them can always be reproduced; a price
/// change is a new tariff assigned to the building from a later date.
/// </summary>
public sealed class Tariff : ITimestamped
{
    public const int NameMaxLength = 120;
    public const int MaxPeriods = 48;

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public required string Name { get; set; }

    /// <summary>ISO 4217 code from <see cref="TariffRules.Currencies"/>.</summary>
    public required string Currency { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Organization Organization { get; set; } = null!;
    public List<TariffPeriod> Periods { get; } = [];
}

/// <summary>
/// One price band of a tariff: the days of the week it applies to and a
/// building-local time range <c>[StartMinute, EndMinute)</c>. Bands that run
/// past midnight are stored as two periods.
/// </summary>
public sealed class TariffPeriod
{
    public const int NameMaxLength = 40;

    public Guid TariffId { get; set; }

    /// <summary>Order the periods were given in; part of the key.</summary>
    public int Position { get; set; }

    public required string Name { get; set; }

    /// <summary>Bit 0 = Monday … bit 6 = Sunday (see <see cref="TariffDays"/>).</summary>
    public int DaysMask { get; set; }

    /// <summary>Minutes after local midnight, a multiple of <see cref="TariffRules.SlotMinutes"/>.</summary>
    public int StartMinute { get; set; }

    /// <summary>Exclusive end in minutes after local midnight; 1440 means midnight at the end of the day.</summary>
    public int EndMinute { get; set; }

    /// <summary>Price per kWh in the tariff currency, up to six decimal places.</summary>
    public decimal RatePerKwh { get; set; }

    public Tariff Tariff { get; set; } = null!;
}

/// <summary>
/// The tariff a building uses from a local date onwards, until the next
/// assignment's date. Earlier assignments are kept so past costs stay
/// explainable.
/// </summary>
public sealed class BuildingTariff : ITimestamped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>Same organization as the building and the tariff; enforced by composite foreign keys.</summary>
    public Guid OrganizationId { get; set; }

    public Guid BuildingId { get; set; }
    public Guid TariffId { get; set; }

    /// <summary>First day (in the building's time zone) the tariff applies.</summary>
    public DateOnly EffectiveFrom { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Building Building { get; set; } = null!;
    public Tariff Tariff { get; set; } = null!;
}
