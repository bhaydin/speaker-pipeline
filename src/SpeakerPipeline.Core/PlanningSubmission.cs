using System.Text.Json.Serialization;

namespace SpeakerPipeline.Core;

public sealed record SubmissionLineage(string? CatalogTalkId = null, string? CatalogVersionId = null,
    string? CatalogGenerationId = null, string? ProposalRevision = null, string? FormSelections = null,
    string? SubmittedPrecision = null, string? ConfirmationSource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PrivateFormSelections = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ProvisionalCandidate = null);

public interface IPlanningProposalValidator
{
    Task ValidateAsync(string eventSlug, PlanningSubmissionRequest request, string resolvedSlug,
        string? mappedCatalogId, CancellationToken ct);
}

public sealed record PlanningSubmissionRequest
{
    public required string IdempotencyKey { get; init; }
    public required string TalkSlug { get; init; }
    public required SubmissionStatus Status { get; init; }
    public string? SubmissionId { get; init; }
    public string? ExpectedSubmissionETag { get; init; }
    public string? TalkTitleUsed { get; init; }
    public string? AbstractUsed { get; init; }
    public DateTimeOffset? SubmittedOnUtc { get; init; }
    public DateTimeOffset? DecisionReceivedUtc { get; init; }
    // Absent fields must not change the fingerprint for receipts from older clients.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SubmissionLineage? Lineage { get; init; }
}

public sealed record PlanningSubmissionResult(SubmissionRecord Submission, OpportunityRecord Opportunity);
public sealed record SubmissionReconciliation(IReadOnlyList<string> Recorded, IReadOnlyList<string> Missing,
    string? Pending, string ETag);

public interface IPlanningSubmissionService
{
    Task<PlanningSubmissionResult> RecordAsync(string eventSlug, PlanningSubmissionRequest request, string expectedETag,
        string actor, CancellationToken ct = default);
    Task<SubmissionReconciliation> ReconcileAsync(string eventSlug, string[] expectedIds, CancellationToken ct);
}
