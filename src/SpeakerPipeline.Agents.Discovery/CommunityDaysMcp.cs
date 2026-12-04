using System.Net.Http.Json;
using System.Text.Json;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>One read-only Streamable HTTP session with the Community Days public directory.</summary>
internal sealed class CommunityDaysMcp(HttpClient http)
{
    private const string Endpoint = "https://mcp.communitydays.org/runtime/webhooks/mcp";
    private const string Protocol = "2025-03-26";
    private int _id;
    private string? _session;

    internal async Task InitializeAsync(CancellationToken ct)
    {
        var result = await RequestAsync("initialize", new
        {
            protocolVersion = Protocol, capabilities = new { }, clientInfo = new { name = "SpeakerPipeline", version = "1" }
        }, ct);
        if (result.GetProperty("protocolVersion").GetString() != Protocol)
            throw new JsonException("Unsupported Community Days protocol.");
        using var initialized = Request(new { jsonrpc = "2.0", method = "notifications/initialized" });
        using var response = await http.SendAsync(initialized, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
    }

    internal async Task<JsonElement> ListAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var result = await RequestAsync("tools/call", new
        {
            name = "list_events",
            arguments = new
            {
                when = "range", from = from.ToString("O"), to = to.ToString("O"),
                source = "community_days", call_for_speakers = "true", limit = "50"
            }
        }, ct);
        if (result.TryGetProperty("isError", out var error) && error.GetBoolean())
            throw new JsonException("Community Days tool failed.");
        foreach (var part in result.GetProperty("content").EnumerateArray())
        {
            if (part.GetProperty("type").GetString() != "text") continue;
            using var page = JsonDocument.Parse(part.GetProperty("text").GetString() ?? "");
            return page.RootElement.Clone();
        }
        throw new JsonException("Missing Community Days result.");
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        var id = ++_id;
        using var request = Request(new { jsonrpc = "2.0", id, method, @params = parameters }, method == "initialize");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
            _session = sessions.Single();
        await response.Content.LoadIntoBufferAsync(PublicEventPage.MaxBytes, ct);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await foreach (var message in System.Net.ServerSentEvents.SseParser.Create(stream).EnumerateAsync(ct))
            {
                if (message.EventType != "message" || string.IsNullOrWhiteSpace(message.Data)) continue;
                using var frame = JsonDocument.Parse(message.Data);
                if (ReadResult(frame.RootElement, id) is { } result) return result;
            }
            throw new JsonException("Missing Community Days response.");
        }
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ReadResult(json.RootElement, id) ?? throw new JsonException("Unknown Community Days response.");
    }

    private static JsonElement? ReadResult(JsonElement frame, int id)
    {
        if (!frame.TryGetProperty("id", out var received) || !received.TryGetInt32(out var value) || value != id) return null;
        if (frame.GetProperty("jsonrpc").GetString() != "2.0" || !frame.TryGetProperty("result", out var result))
            throw new JsonException("Invalid Community Days response.");
        return result.Clone();
    }

    private HttpRequestMessage Request(object body, bool initializing = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        if (!initializing) request.Headers.Add("MCP-Protocol-Version", Protocol);
        if (_session is not null) request.Headers.Add("Mcp-Session-Id", _session);
        return request;
    }
}
