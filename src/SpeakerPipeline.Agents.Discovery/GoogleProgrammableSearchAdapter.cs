using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// Google Programmable Search (Custom Search JSON API) adapter — the first
/// concrete <see cref="ISearchAdapter"/>. Returns candidate URLs only; the
/// discovery pipeline re-fetches and re-verifies each one. Swap for another
/// provider by registering a different ISearchAdapter — nothing else changes.
/// </summary>
public sealed class GoogleProgrammableSearchAdapter(
    HttpClient http,
    IOptions<SearchOptions> options,
    ILogger<GoogleProgrammableSearchAdapter> logger, DiscoveryDiagnostics? diagnostics = null) : ISearchAdapter
{
    private readonly SearchOptions _options = options.Value;

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int maxResults, CancellationToken ct = default)
    {
        if (!string.Equals(_options.Provider, "GoogleProgrammableSearch", StringComparison.OrdinalIgnoreCase))
        {
            diagnostics?.Add("search", "unsupported_provider");
            logger.LogWarning(
                "Search skipped: provider '{Provider}' is not supported by GoogleProgrammableSearchAdapter.",
                _options.Provider);
            return [];
        }

        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.Cx))
        {
            diagnostics?.Add("search", "not_configured");
            logger.LogWarning("Search skipped: Google ApiKey/Cx not configured.");
            return [];
        }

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
                diagnostics?.Add("search", $"http_{(int)resp.StatusCode}");
                var reason = await ReadProviderReasonAsync(resp.Content, timeout.Token);
                logger.LogWarning("Search query degraded. Google returned HTTP {Status}. Provider reason: {ProviderReason}.",
                    (int)resp.StatusCode, reason ?? "unavailable");
                return [];
            }

            await resp.Content.LoadIntoBufferAsync(http.MaxResponseContentBufferSize, timeout.Token);
            var json = await resp.Content.ReadAsStringAsync(timeout.Token);
            return ReadHits(json, query);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            diagnostics?.Add("search", ex is JsonException ? "invalid_payload" : "request_failed");
            logger.LogWarning("Search query failed ({Type}).", ex.GetType().Name);
            return [];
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
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException)
        {
            // Oversized, malformed and unreadable bodies still have a usable HTTP status.
            return null;
        }
    }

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
    /// Normalizes a Custom Search JSON payload into hits. Tolerant of a missing
    /// or empty <c>items</c> array (a valid "no results" response).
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

    private static IReadOnlyList<SearchHit> ReadHits(string json, string query)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
            throw new JsonException("Expected a Google search result.");
        if (!root.TryGetProperty("items", out var items)) return [];
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid Google search items.");
        var hits = new List<SearchHit>();
        foreach (var item in items.EnumerateArray())
        {
            var hit = item.Deserialize<GoogleItem>();
            if (string.IsNullOrWhiteSpace(hit?.Link)) throw new JsonException("Missing Google search result link.");
            hits.Add(new SearchHit(hit.Link, hit.Title, hit.Snippet, query));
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
