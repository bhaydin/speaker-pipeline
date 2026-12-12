namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// One result returned by a search provider. Title/snippet/URL are candidate
/// signals ONLY — never authoritative. Every hit must be fetched and re-verified
/// against the live page before anything is trusted.
/// </summary>
public sealed record SearchHit(string Url, string? Title, string? Snippet, string Query);

/// <summary>
/// One query outcome. FailureCode is safe for run diagnostics. StopRun applies
/// only to the current batch of queries. Caller cancellation propagates.
/// </summary>
public sealed record SearchQueryResult(IReadOnlyList<SearchHit> Hits, string? FailureCode = null,
    bool Attempted = true, bool StopRun = false);

public interface ISearchAdapter
{
    Task<SearchQueryResult> SearchAsync(string query, int maxResults, CancellationToken ct = default);
}
