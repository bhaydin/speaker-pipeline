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
    ILogger<SearchSource> logger, DiscoveryDiagnostics? diagnostics = null) : ISourceAdapter
{
    private readonly SearchOptions _options = options.Value;

    public async Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled || _options.Queries.Count == 0)
        {
            return [];
        }

        var hits = new List<SearchHit>();
        int emptyQueries = 0;
        foreach (var query in _options.QueriesForRun())
        {
            ct.ThrowIfCancellationRequested();
            var result = await search.SearchAsync(query, _options.MaxResultsPerQuery, ct);
            if (result.Attempted) diagnostics?.CountSearchAttempt();
            if (result.FailureCode is { } failure)
            {
                diagnostics?.Add("search", failure);
                logger.LogWarning("Search query unavailable ({Code}).", failure);
                if (result.StopRun) break;
                continue;
            }
            if (result.Hits.Count == 0) emptyQueries++;
            hits.AddRange(result.Hits);
        }

        var deduped = Dedupe(hits);
        logger.LogInformation("Search returned {Hits} hits and {Unique} unique candidate URLs. {EmptyQueries} queries returned no hits.",
            hits.Count, deduped.Count, emptyQueries);

        var candidates = new List<DiscoveryCandidate>();
        foreach (var hit in deduped)
        {
            try
            {
                var (url, html) = await PublicEventPage.FetchAsync(http, new Uri(hit.Url), ct);
                candidates.Add(DiscoveryCandidate.ForPage(new SourcePage(
                    url.AbsoluteUri,
                    UrlCanonicalizer.InferSource(url.AbsoluteUri),
                    WatchlistSource.Normalize(html),
                    DiscoveredVia: "search",
                    MinConfidence: _options.MinConfidenceScore)));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var code = ex is HttpRequestException { StatusCode: { } status } ? $"http_{(int)status}" : "fetch_failed";
                diagnostics?.Add("search-pages", code);
                logger.LogWarning("Search candidate page unavailable ({Code}).", code);
            }
        }

        return candidates;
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
