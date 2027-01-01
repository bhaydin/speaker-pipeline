namespace SpeakerPipeline.Core;

public sealed record PlanningLeadRequest(string Url, string? Note, IngestSelection? Selection)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RequiredNewSlug { get; init; }
}
public sealed record PlanningLeadResult(IngestResult Ingest, string? ETag);

public sealed class PlanningLeadKeyConflictException() : Exception("The request key already identifies a different lead command.");

public interface IPlanningLeadService
{
    Task<PlanningLeadResult> RecordLeadAsync(PlanningLeadRequest request, string key, string actor,
        Func<CancellationToken, Task<PreparedIngest>> prepare, CancellationToken ct = default);
}
