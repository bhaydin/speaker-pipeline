using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Searches Tavily Basic for candidate URLs. Only the public page can supply CFP evidence.</summary>
public sealed partial class TavilySearchAdapter(HttpClient http, IOptions<SearchOptions> options, TimeProvider clock) : ISearchAdapter
{
    private const string Endpoint = "https://api.tavily.com/search";
    private const int MaxResponseBytes = 1024 * 1024;

    public async Task<SearchQueryResult> SearchAsync(string query, int maxResults, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = options.Value.TavilyApiKey;
        // When reference resolution fails, the host can supply the literal vault reference.
        if (string.IsNullOrWhiteSpace(key) ||
            key.TrimStart().StartsWith("@Microsoft.KeyVault", StringComparison.OrdinalIgnoreCase) ||
            !AuthenticationHeaderValue.TryParse($"Bearer {key}", out var authorization))
            return new([], "not_configured", Attempted: false, StopRun: true);

        var limit = Math.Clamp(maxResults, 1, 10);
        var body = new Dictionary<string, object>
        {
            ["topic"] = "general",
            ["search_depth"] = "basic",
            ["auto_parameters"] = false,
            ["include_answer"] = false,
            ["include_raw_content"] = false,
            ["max_results"] = limit,
        };
        if (!AddQuery(body, query))
            return new([], "invalid_query", Attempted: false);
        if (!AddDateWindow(body, options.Value.DateRestrict, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime)))
            return new([], "invalid_date_restrict", Attempted: false, StopRun: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = authorization;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(http.Timeout);
        ct.ThrowIfCancellationRequested();
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                return new([], $"http_{status}", StopRun: status is 401 or 403 or 432 or 433);
            }

            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var data = await JsonSerializer.DeserializeAsync<TavilyResponse>(stream, JsonSerializerOptions.Web, timeout.Token);
            if (data?.Results is null || data.Error.HasValue || data.Detail.HasValue) return new([], "invalid_payload");
            var hits = new List<SearchHit>();
            foreach (var item in data.Results.Take(limit))
            {
                if (item?.Url is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    return new([], "invalid_payload");
                hits.Add(new SearchHit(url, item.Title, item.Content, query));
            }
            return new(hits);
        }
        catch (JsonException)
        {
            return new([], "invalid_payload");
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            if (ct.IsCancellationRequested) throw new SearchRequestCanceledException(ex, ct);
            return new([], ex is OperationCanceledException ? "timeout" : "request_failed");
        }
    }

    // Recognize standalone Google site: and -site: operands while preserving quoted search phrases.
    private static bool AddQuery(Dictionary<string, object> body, string query)
    {
        var include = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>();
        foreach (Match match in QueryTerms().Matches(query))
        {
            var term = match.Value;
            var negative = term.StartsWith("-site:", StringComparison.OrdinalIgnoreCase);
            if (!negative && !term.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
            {
                // An embedded operator such as "(site:...)" cannot safely become a global domain filter.
                if (!term.StartsWith('"') && EmbeddedSiteOperator().IsMatch(term)) return false;
                terms.Add(term);
                continue;
            }
            var domain = term[(negative ? 6 : 5)..];
            if (Uri.CheckHostName(domain) != UriHostNameType.Dns || !domain.Contains('.')) return false;
            (negative ? exclude : include).Add(domain);
        }
        if (terms.Count == 0) return false;
        if ((include.Count > 0 || exclude.Count > 0) && terms.Any(term =>
            !term.StartsWith('"') && (term.Contains('(') || term.Contains(')')))) return false;
        body["query"] = string.Join(' ', terms);
        if (include.Count > 0)
        {
            body["include_domains"] = include;
            body["include_domains_mode"] = "restrict";
        }
        if (exclude.Count > 0) body["exclude_domains"] = exclude;
        return true;
    }

    [GeneratedRegex("\"[^\"]*\"|\\S+")]
    private static partial Regex QueryTerms();

    [GeneratedRegex(@"(?:^|\W)site:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedSiteOperator();

    private static bool AddDateWindow(Dictionary<string, object> body, string? restriction, DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(restriction)) return true;
        restriction = restriction.Trim();
        if (!int.TryParse(restriction.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count < 1)
            return false;
        DateOnly start;
        try
        {
            start = char.ToLowerInvariant(restriction[0]) switch
            {
                'd' => today.AddDays(-count),
                'w' => today.AddDays(checked(-7 * count)),
                'm' => today.AddMonths(-count),
                'y' => today.AddYears(-count),
                _ => throw new ArgumentOutOfRangeException(nameof(restriction)),
            };
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return false;
        }
        body["start_date"] = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        body["end_date"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Keep undated CFP pages eligible. The provider's estimated publication date is never an event deadline.
        body["include_published_date"] = true;
        body["filter_by_published_date"] = false;
        return true;
    }

    private sealed record TavilyResponse(TavilyHit?[]? Results, JsonElement? Error, JsonElement? Detail);
    private sealed record TavilyHit(string? Url, string? Title, string? Content);
}
