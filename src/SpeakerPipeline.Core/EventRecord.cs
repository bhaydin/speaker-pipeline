using System.Text.Json.Serialization;

namespace SpeakerPipeline.Core;

public enum OpportunityKind { Conference, IndustryConference, ExecutiveStage, PodcastOrShow, CommunityCall, Workshop }
public enum EngagementRoute { OpenCall, StandingApplication, OrganizerInquiry, Invitation, SponsorOnly }

/// <summary>
/// A speaking opportunity tracked by the pipeline. Mirrors the Events table
/// defined in docs/architecture-table-storage.md.
/// </summary>
public sealed record EventRecord
{
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public required EventType EventType { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public OpportunityKind? Kind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public EngagementRoute? Route { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateOnly? ReviewBy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ReviewCadenceDays { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Audience { get; init; }
    [JsonIgnore] public bool IsStanding => Route is not (null or EngagementRoute.OpenCall);
    public bool HasValidRoute() => (Kind is null || Enum.IsDefined(Kind.Value)) && (Route is null || Enum.IsDefined(Route.Value))
        && (IsStanding ? ReviewBy is not null && ReviewCadenceDays is >= 1 and <= 730 && CfpDeadline is null
                       : ReviewBy is null && ReviewCadenceDays is null);
    public required EventCategory Category { get; init; }
    public required Priority Priority { get; init; }

    public IReadOnlyList<Lane> FocusFit { get; init; } = [];
    public string? StatusDetail { get; init; }
    public DateTimeOffset? EventDateStart { get; init; }
    public DateTimeOffset? EventDateEnd { get; init; }
    public DateTimeOffset? CfpDeadline { get; init; }
    public string? CfpUrl { get; init; }

    /// <summary>
    /// Observed state of the call for speakers. Set by the discovery agent from
    /// the fetched page; <c>RevalidateLive</c> when sources conflict.
    /// </summary>
    public CfpStatus? CfpStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CfpEvidenceRecord? CfpEvidence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? EditionNameAliases { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? EditionSourceUrls { get; init; }

    public string? EventUrl { get; init; }
    public string? Location { get; init; }
    public EventFormat? Format { get; init; }
    public TravelBurden? TravelBurden { get; init; }
    public string? NextAction { get; init; }
    public string? Notes { get; init; }
    public SourceSeenOn? SourceSeenOn { get; init; }
    /// <summary>First discovery directory, including publishers introduced after the original source enum.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiscoveryDirectory { get; init; }
    /// <summary>First discovery attribution, kept separate from later organizer checks and legacy source enums.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiscoverySource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DiscoveryFirstSeenUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiscoveryListingUrl { get; init; }
    public DateTimeOffset? LastVerifiedUtc { get; init; }
    public bool DoNotResurface { get; init; }

    /// <summary>
    /// Set by the conflict engine when the event's dates overlap a hard blackout
    /// (family/personal). Deterministically recomputed each tracker-maintenance
    /// run; consumed by the scoring context so the scorer sees a known conflict.
    /// </summary>
    public bool FamilyConflictFlag { get; init; }

    /// <summary>
    /// Set by the conflict engine when enough committed engagements crowd the
    /// weeks around the event (prep congestion). Recomputed each run.
    /// </summary>
    public bool PrepConflictFlag { get; init; }
    public string? DiscoveredByAgent { get; init; }
    public string? DecidedByAgent { get; init; }
    public int SchemaVersion { get; init; } = 1;
    /// <summary>Read token for a conditional write; absent on new records.</summary>
    public string? ETag { get; init; }
    public long ScoringInputRevision { get; init; }
    public bool RepeatTalkOverride { get; init; }
    public SubmissionStatus? RecordedSubmissionStatus { get; init; }
}
