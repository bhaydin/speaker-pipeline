using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// Fetches the configured watchlist pages and normalizes each to text.
/// Fragility is accepted by design (BUILD_PLAN §9): a page that fails to fetch
/// is logged and skipped — never a hard dependency. One attempt, no retry loop.
/// </summary>
public sealed partial class WatchlistSource(
    HttpClient http,
    IOptions<DiscoveryOptions> options,
    ILogger<WatchlistSource> logger, DiscoveryDiagnostics? diagnostics = null) : ISourceAdapter
{
    private readonly DiscoveryOptions _options = options.Value;

    public async Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
    {
        var candidates = new List<DiscoveryCandidate>();

        foreach (var target in _options.Watchlist.Take(_options.MaxTargetsPerRun))
        {
            if (string.IsNullOrWhiteSpace(target.Url))
            {
                continue;
            }

            try
            {
                diagnostics?.CountReadAttempt("watchlist");
                var (url, html) = await PublicEventPage.FetchAsync(http, new Uri(target.Url), ct);
                candidates.Add(DiscoveryCandidate.ForPage(new SourcePage(url.AbsoluteUri, target.Source, Normalize(html))));
                diagnostics?.CountSuccessfulRead("watchlist");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var code = ex is HttpRequestException { StatusCode: { } status } ? $"http_{(int)status}" : "fetch_failed";
                diagnostics?.Add("watchlist", code);
                logger.LogWarning("Discovery watchlist page unavailable ({Code}).", code);
            }
        }

        if (_options.Watchlist.Take(_options.MaxTargetsPerRun).Any(t => !string.IsNullOrWhiteSpace(t.Url)) && candidates.Count == 0)
            diagnostics?.Add("watchlist", "empty_source");
        return candidates;
    }

    /// <summary>
    /// Strips a page to readable text so extraction spends tokens on content,
    /// not markup: prefer the main/article region when a page marks one (nav,
    /// footers, and cookie banners never carry CFP facts), then drop
    /// script/style, remove tags, decode entities, collapse whitespace, and cap
    /// length. The cap is generous on a nano-class model so long CFP pages keep
    /// their deadline/venue detail instead of being truncated mid-page.
    /// </summary>
    internal static string Normalize(string html)
    {
        var body = ScriptStyle().Replace(html, " ");
        var region = MainRegion(body) ?? body;
        var withoutTags = Tags().Replace(region, " ");
        var decoded = WebUtility.HtmlDecode(withoutTags);
        var collapsed = Whitespace().Replace(decoded, " ").Trim();

        const int maxChars = 24_000; // token budget for a small extraction model
        return collapsed.Length > maxChars ? collapsed[..maxChars] : collapsed;
    }

    /// <summary>
    /// Prefer the main region, then a single article. A page with several articles
    /// may publish the event title, dates and submission instructions outside the individual cards.
    /// </summary>
    private static string? MainRegion(string html)
    {
        var main = Main().Match(html);
        if (main.Success) return main.Groups[1].Value;
        var article = Article().Match(html);
        return article.Success && !article.NextMatch().Success ? article.Groups[1].Value : null;
    }

    [GeneratedRegex("<(script|style)[^>]*>.*?</\\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptStyle();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("<main\\b[^>]*>(.*?)</main\\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Main();

    [GeneratedRegex("<article\\b[^>]*>(.*?)</article\\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Article();
}
