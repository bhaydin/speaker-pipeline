using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// Google Programmable Search (Custom Search JSON API). Discovery verifies each candidate page.
/// </summary>
public sealed class GoogleProgrammableSearchAdapter(
    HttpClient http,
    IOptions<SearchOptions> options,
    ILogger<GoogleProgrammableSearchAdapter> logger) : ISearchAdapter
{
    private readonly SearchOptions _options = options.Value;

    public async Task<SearchQueryResult> SearchAsync(string query, int maxResults, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.Cx))
            return new([], "not_configured", Attempted: false, StopRun: true);
        if (!Uri.TryCreate(_options.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
            return new([], "invalid_endpoint", Attempted: false, StopRun: true);

        // The Custom Search API caps a single request at 10 results.
        var num = Math.Clamp(maxResults, 1, 10);
        var separator = _options.Endpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var url = $"{_options.Endpoint}{separator}key={Uri.EscapeDataString(_options.ApiKey)}" +
                  $"&cx={Uri.EscapeDataString(_options.Cx)}" +
                  $"&q={Uri.EscapeDataString(query)}&num={num}";

        if (!string.IsNullOrWhiteSpace(_options.DateRestrict))
        {
            url += $"&dateRestrict={Uri.EscapeDataString(_options.DateRestrict)}";
        }

        try
        {
            // ResponseHeadersRead lets us limit error bodies independently of successful search results.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(http.Timeout);
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!resp.IsSuccessStatusCode)
            {
                var reason = await ReadProviderReasonAsync(resp.Content, timeout.Token);
                ct.ThrowIfCancellationRequested();
                var status = (int)resp.StatusCode;
                logger.LogWarning("Search query degraded. Google returned HTTP {Status}. Provider reason: {ProviderReason}.",
                    status, reason ?? "unavailable");
                return new([], $"http_{status}", StopRun: status is 401 or 403 || IsPermanentDenial(reason));
            }

            await resp.Content.LoadIntoBufferAsync(http.MaxResponseContentBufferSize, timeout.Token);
            var json = await resp.Content.ReadAsStringAsync(timeout.Token);
            return new(ReadHits(json, query, num));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            var code = ex switch
            {
                JsonException => "invalid_payload",
                OperationCanceledException => "timeout",
                _ => "request_failed",
            };
            return new([], code);
        }
    }

    private static async Task<string?> ReadProviderReasonAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            await content.LoadIntoBufferAsync(16 * 1024, ct);
            using var body = await content.ReadAsStreamAsync(ct);
            var envelope = await JsonSerializer.DeserializeAsync<ErrorEnvelope>(body, JsonSerializerOptions.Web, ct);
            if (envelope?.Error is not { } error) return null;

            // Google can send a precise ErrorInfo alongside a generic legacy "forbidden" reason.
            var details = error.Details?.OfType<ErrorReason>()
                .Where(d => d.Type == "type.googleapis.com/google.rpc.ErrorInfo" && d.Domain == "googleapis.com");
            return details?.Select(d => d.Reason).FirstOrDefault(IsKnownReason)
                ?? (error.Message is "This project does not have the access to Custom Search JSON API."
                    or "This project does not have access to Custom Search JSON API." ? "PROJECT_ACCESS_DENIED" : null)
                ?? error.Errors?.Select(e => e?.Reason).FirstOrDefault(IsKnownReason)
                ?? (error.Status is "PERMISSION_DENIED" or "RESOURCE_EXHAUSTED" or "UNAUTHENTICATED" or "INVALID_ARGUMENT"
                    ? error.Status : null);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException or OperationCanceledException)
        {
            // The status is authoritative even if reading an optional provider reason times out.
            return null;
        }
    }

    // A 400 or 429 can carry a permanent credential or quota failure too.
    private static bool IsPermanentDenial(string? reason) => reason is not null && reason is not
        ("RATE_LIMIT_EXCEEDED" or "rateLimitExceeded" or "userRateLimitExceeded" or "INVALID_ARGUMENT");

    private static bool IsKnownReason(string? reason) => reason is
        "API_KEY_INVALID" or "API_KEY_NOT_FOUND" or "API_KEY_EXPIRED" or "API_KEY_SERVICE_BLOCKED" or
        "API_KEY_HTTP_REFERRER_BLOCKED" or "API_KEY_IP_ADDRESS_BLOCKED" or "API_KEY_ANDROID_APP_BLOCKED" or
        "API_KEY_IOS_APP_BLOCKED" or "SERVICE_DISABLED" or "CONSUMER_INVALID" or "BILLING_DISABLED" or
        "RATE_LIMIT_EXCEEDED" or "QUOTA_EXCEEDED" or "accessNotConfigured" or "billingNotEnabled" or
        "dailyLimitExceeded" or "dailyLimitExceededUnreg" or "rateLimitExceeded" or "userRateLimitExceeded" or
        "quotaExceeded" or "ipRefererBlocked" or "keyInvalid" or "insufficientPermissions" or "forbidden";

    private sealed record ErrorEnvelope(GoogleError? Error);
    private sealed record GoogleError(string? Status, string? Message, ErrorReason?[]? Errors, ErrorReason?[]? Details);
    private sealed record ErrorReason(string? Reason, string? Domain, [property: JsonPropertyName("@type")] string? Type);

    /// <summary>
    /// Normalizes a Custom Search JSON payload into hits.
    /// </summary>
    internal static IReadOnlyList<SearchHit> ParseResponse(string json, string query)
    {
        try
        {
            return ReadHits(json, query);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<SearchHit> ReadHits(string json, string query, int limit = 10)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
            throw new JsonException("Expected a Google search result.");
        if (!root.TryGetProperty("items", out var items))
        {
            if (root.TryGetProperty("searchInformation", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("totalResults", out var total) && total.ToString() == "0") return [];
            throw new JsonException("Missing Google search results.");
        }
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid Google search items.");
        var hits = new List<SearchHit>();
        foreach (var item in items.EnumerateArray().Take(limit))
        {
            var hit = item.Deserialize<GoogleItem>();
            if (hit?.Link is not { } link || !Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new JsonException("Invalid Google search result link.");
            hits.Add(new SearchHit(link, hit.Title, hit.Snippet, query));
        }
        return hits;
    }

    private sealed record GoogleItem
    {
        [JsonPropertyName("link")]
        public string? Link { get; init; }

        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("snippet")]
        public string? Snippet { get; init; }
    }
}
