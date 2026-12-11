using GridWise.Api.Alerts;
using GridWise.Api.Identity;

namespace GridWise.Api.Explanations;

/// <summary>
/// A model-written explanation of an alert, stored as a draft for a person to
/// read next to the evidence it cites. It is advice, never an action: nothing
/// in the domain changes because of it. The evidence the model saw is stored
/// with it (and its SHA-256), together with the model, its version and the
/// prompt version, so the same question over the same facts is answered from
/// the stored draft instead of calling the model again. Rows are append-only.
/// </summary>
public sealed class AlertExplanation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid MeterId { get; set; }
    public Guid AlertId { get; set; }

    /// <summary>One of <see cref="ExplanationRules.Statuses"/>.</summary>
    public required string Status { get; set; }

    public required string ModelName { get; set; }
    public required string ModelVersion { get; set; }
    public required string PromptVersion { get; set; }

    /// <summary>The evidence items sent to the model, as canonical JSON.</summary>
    public required string Evidence { get; set; }

    /// <summary>SHA-256 (hex) of <see cref="Evidence"/>.</summary>
    public required string EvidenceDigest { get; set; }

    /// <summary>The checked explanation (summary and cited points), as JSON.</summary>
    public required string Content { get; set; }

    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }

    public Guid RequestedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public Alert Alert { get; set; } = null!;
    public AppUser RequestedBy { get; set; } = null!;
}

/// <summary>Limits shared by the checker, the endpoints and the database checks.</summary>
public static class ExplanationRules
{
    public const string Draft = "draft";

    /// <summary>Same list as <c>ck_alert_explanations_status</c>; review comes later.</summary>
    public static readonly IReadOnlyList<string> Statuses = [Draft];

    public const int SummaryMaxLength = 400;
    public const int PointMaxLength = 300;
    public const int MaxPoints = 6;
    public const int MaxCitationsPerPoint = 5;

    /// <summary>Raw model output longer than this is refused before parsing.</summary>
    public const int MaxOutputLength = 8_000;

    /// <summary>Readings sent as evidence; longer anomalies keep the first ones and say so.</summary>
    public const int MaxReadingEvidence = 96;

    public const string PromptVersion = "alert-explanation.v1";
}
