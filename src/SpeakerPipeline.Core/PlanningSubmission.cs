namespace SpeakerPipeline.Core;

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
}

public sealed record PlanningSubmissionResult(SubmissionRecord Submission, OpportunityRecord Opportunity);

public interface IPlanningSubmissionService
{
    Task<PlanningSubmissionResult> RecordAsync(string eventSlug, PlanningSubmissionRequest request, string expectedETag,
        string actor, CancellationToken ct = default);
}
