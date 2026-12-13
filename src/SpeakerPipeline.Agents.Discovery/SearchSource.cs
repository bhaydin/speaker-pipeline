using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// Targeted search-discovery as an <see cref="ISourceAdapter"/>: run the
/// configured queries, dedupe the candidate URLs canonically, fetch each live
/// page, and hand it to the same extract → reconcile pipeline the watchlist
/// uses. Search titles/snippets are never trusted — only the re-fetched page is.
///
/// RespectRobots is not currently enforced via robots.txt parsing; this source
/// performs single-page fetches with an identifying User-Agent and avoids crawling.
/// Full robots.txt parsing is a noted follow-up.
/// </summary>
public sealed class SearchSource(
    HttpClient http,
    ISearchAdapter search,
    IOptions<SearchOptions> options,
    ILogger<SearchSource> logger, DiscoveryDiagnostics? diagnostics = null,
    TimeProvider? timeProvider = null) : ISourceAdapter
{
    private static readonly TimeSpan TavilyBudget = TimeSpan.FromMinutes(5);
    private readonly SearchOptions _options = options.Value;

    public async Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
    {
        if (!_options.RunDuringDiscovery || _options.Queries.Count == 0)
        {
            return [];
        }

        // One deadline for all requests in this invocation. Never cancel the rest of discovery.
        using var budget = string.Equals(_options.Provider?.Trim(), "Tavily", StringComparison.OrdinalIgnoreCase)
            ? new CancellationTokenSource(TavilyBudget, timeProvider ?? TimeProvider.System)
            : null;
        using var linked = budget is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var candidates = new List<DiscoveryCandidate>();
        try
        {
            var token = linked?.Token ?? ct;
            var hits = await QueryAsync(token);
            await FetchPagesAsync(hits, candidates, token);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (budget?.IsCancellationRequested == true && !ct.IsCancellationRequested)
        {
            diagnostics?.Add("search", "budget_exhausted");
            logger.LogWarning("Search time limit reached. Retained {Count} pages for verification.", candidates.Count);
        }
        ct.ThrowIfCancellationRequested();
        return candidates;
    }

    private async Task<IReadOnlyList<SearchHit>> QueryAsync(CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        int emptyQueries = 0;
        foreach (var query in _options.QueriesForRun())
        {
            ct.ThrowIfCancellationRequested();
            SearchQueryResult result;
            try
            {
                result = await search.SearchAsync(query, _options.MaxResultsPerQuery, ct);
            }
            catch (SearchRequestCanceledException)
            {
                diagnostics?.CountSearchAttempt();
                throw;
            }
            if (result.Attempted) diagnostics?.CountSearchAttempt();
            if (result.FailureCode is { } failure)
            {
                diagnostics?.Add("search", failure);
                logger.LogWarning("Search query unavailable ({Code}).", failure);
                if (result.StopRun) break;
                continue;
            }
            diagnostics?.CountSearchSuccess(result.Hits.Count);
            if (result.Hits.Count == 0) emptyQueries++;
            hits.AddRange(result.Hits);
        }

        var deduped = Dedupe(hits);
        logger.LogInformation("Search returned {Hits} hits and {Unique} unique candidate URLs. {EmptyQueries} queries returned no hits.",
            hits.Count, deduped.Count, emptyQueries);

        return deduped;
    }

    private async Task FetchPagesAsync(IReadOnlyList<SearchHit> hits, List<DiscoveryCandidate> candidates, CancellationToken ct)
    {
        foreach (var hit in hits)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var (url, html) = await PublicEventPage.FetchAsync(http, new Uri(hit.Url), ct);
                ct.ThrowIfCancellationRequested();
                candidates.Add(DiscoveryCandidate.ForPage(new SourcePage(
                    url.AbsoluteUri,
                    UrlCanonicalizer.InferSource(url.AbsoluteUri),
                    WatchlistSource.Normalize(html),
                    DiscoveredVia: "search",
                    MinConfidence: _options.MinConfidenceScore)));
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                var code = ex is HttpRequestException { StatusCode: { } status } ? $"http_{(int)status}" : "fetch_failed";
                diagnostics?.Add("search-pages", code);
                logger.LogWarning("Search candidate page unavailable ({Code}).", code);
            }
        }
    }

    /// <summary>
    /// Collapses hits to one per canonical URL, keeping the first query that
    /// surfaced it (traceability) and normalizing the URL to its canonical form.
    /// </summary>
    internal static IReadOnlyList<SearchHit> Dedupe(IEnumerable<SearchHit> hits)
    {
        var seen = new Dictionary<string, SearchHit>(StringComparer.Ordinal);

        foreach (var hit in hits)
        {
            var canonical = UrlCanonicalizer.Canonicalize(hit.Url);
            if (canonical.Length > 0 && !seen.ContainsKey(canonical))
            {
                seen[canonical] = hit with { Url = canonical };
            }
        }

        return [.. seen.Values];
    }
}
