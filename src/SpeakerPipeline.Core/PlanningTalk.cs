namespace SpeakerPipeline.Core;

public enum PlanningTalkOperation { Create, Map }

public sealed record PlanningTalkRequest
{
    public required string IdempotencyKey { get; init; }
    public required PlanningTalkOperation Operation { get; init; }
    public required string TalkSlug { get; init; }
    public string? CanonicalTitle { get; init; }
    public Lane? Lane { get; init; }
    public string? CatalogTalkId { get; init; }
    public string? ExpectedGenerationId { get; init; }
    public bool ConfirmDistinct { get; init; }
}

public sealed record PlanningTalkResult(string TalkSlug, string CanonicalTitle, Lane Lane, string? CatalogTalkId,
    PlanningTalkOperation Operation, DateTimeOffset RecordedAtUtc);

public interface IPlanningTalkService
{
    Task<PlanningTalkResult> RegisterAsync(PlanningTalkRequest request, string? expectedETag, string actor, CancellationToken ct);
}

public sealed class PlanningTalkMatchException(IReadOnlyList<string> slugs, IReadOnlyList<string> catalogIds)
    : Exception("Resolve the matching identities with the owner before registering a distinct talk.")
{
    public IReadOnlyList<string> Slugs { get; } = slugs;
    public IReadOnlyList<string> CatalogIds { get; } = catalogIds;
}
