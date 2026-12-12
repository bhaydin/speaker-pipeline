using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class GoogleSearchDiagnosticsTests
{
    [Theory]
    [InlineData("""{"items":"broken"}""")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":[{"title":"missing URL"}]}""")]
    [InlineData("""{"items":[{"link":"not-a-url"}]}""")]
    [InlineData("""{"error":{"status":"unavailable"}}""")]
    [InlineData("""{}""")]
    [InlineData("""{"searchInformation":{"totalResults":"2"}}""")]
    [InlineData("""[]""")]
    public async Task Invalid_success_envelope_cannot_be_reported_as_a_successful_empty_search(string body)
    {
        var logger = new CapturedWarnings();
        using var client = new HttpClient(new Reply(new StringContent(body), HttpStatusCode.OK));
        var adapter = new GoogleProgrammableSearchAdapter(client, Options.Create(new SearchOptions { ApiKey = "key", Cx = "cx" }),
            logger);
        var result = await adapter.SearchAsync("query", 1);
        Assert.Empty(result.Hits);
        Assert.True(result.Attempted);
        Assert.Equal("invalid_payload", result.FailureCode);
    }

    [Theory]
    [InlineData("""{"error":{"status":"PERMISSION_DENIED","errors":[{"reason":"forbidden"}],"message":"This project does not have the access to Custom Search JSON API."}}""", "PROJECT_ACCESS_DENIED")]
    [InlineData("""{"error":{"status":"PERMISSION_DENIED","errors":[{"reason":"forbidden"}],"details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","domain":"googleapis.com","reason":"API_KEY_SERVICE_BLOCKED","metadata":{"consumer":"PRIVATE_PROJECT"}}]}}""", "API_KEY_SERVICE_BLOCKED")]
    [InlineData("""{"error":{"errors":[{"reason":"dailyLimitExceeded","message":"PRIVATE_RESPONSE"}]}}""", "dailyLimitExceeded")]
    [InlineData("""{"error":{"status":"PERMISSION_DENIED","details":[{"@type":"unrelated","domain":"googleapis.com","reason":"SERVICE_DISABLED"}]}}""", "PERMISSION_DENIED")]
    [InlineData("""{"error":{"status":"PRIVATE_STATUS","errors":[{"reason":"PRIVATE_REASON"}],"details":[null],"message":"PRIVATE_RESPONSE"}}""", "unavailable")]
    [InlineData("PRIVATE_NON_JSON", "unavailable")]
    public Task Forbidden_response_exposes_only_allowlisted_reason(string body, string expectedReason)
        => AssertForbiddenResponseAsync(body, expectedReason);

    [Fact]
    public Task Oversized_error_body_preserves_status_without_reading_a_trailing_reason()
    {
        var body = System.Text.Json.JsonSerializer.Serialize(new
        {
            error = new { message = new string('x', 65_536), errors = new[] { new { reason = "dailyLimitExceeded" } } }
        });
        return AssertForbiddenResponseAsync(body, "unavailable");
    }

    [Fact]
    public async Task Error_body_timeout_does_not_erase_a_permanent_denial()
    {
        using var client = new HttpClient(new Reply(new PendingBody(), HttpStatusCode.Forbidden)) { Timeout = TimeSpan.FromMilliseconds(100) };
        var adapter = new GoogleProgrammableSearchAdapter(client, Options.Create(new SearchOptions { ApiKey = "key", Cx = "cx" }),
            new CapturedWarnings());
        var result = await adapter.SearchAsync("conference proposals", 1);
        Assert.Equal("http_403", result.FailureCode);
        Assert.True(result.StopRun);
    }

    [Theory]
    [InlineData(400, "API_KEY_INVALID", true)]
    [InlineData(429, "QUOTA_EXCEEDED", true)]
    [InlineData(429, "RATE_LIMIT_EXCEEDED", false)]
    [InlineData(500, "unrecognized", false)]
    public async Task Allowlisted_error_reasons_distinguish_permanent_failures(int status, string reason, bool stop)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { error = new { errors = new[] { new { reason } } } });
        using var client = new HttpClient(new Reply(new StringContent(json), (HttpStatusCode)status));
        var adapter = new GoogleProgrammableSearchAdapter(client, Options.Create(new SearchOptions { ApiKey = "key", Cx = "cx" }),
            new CapturedWarnings());
        var result = await adapter.SearchAsync("conference proposals", 1);
        Assert.Equal($"http_{status}", result.FailureCode);
        Assert.Equal(stop, result.StopRun);
    }

    private static async Task AssertForbiddenResponseAsync(string body, string expectedReason)
    {
        var logger = new CapturedWarnings();
        using var client = new HttpClient(new Reply(new StringContent(body), HttpStatusCode.Forbidden));
        var adapter = new GoogleProgrammableSearchAdapter(client,
            Options.Create(new SearchOptions { ApiKey = "PRIVATE_KEY", Cx = "PRIVATE_CX" }), logger);

        var result = await adapter.SearchAsync("PRIVATE_QUERY", 3);

        Assert.Empty(result.Hits);
        Assert.True(result.Attempted);
        Assert.True(result.StopRun);
        Assert.Equal("http_403", result.FailureCode);
        var warning = Assert.Single(logger.Messages);
        Assert.Contains("HTTP 403", warning);
        Assert.Contains("Provider reason: " + expectedReason + ".", warning);
        Assert.DoesNotContain("PRIVATE", warning);
        Assert.DoesNotContain("https://", warning);
    }

    private sealed class Reply(HttpContent body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status) { Content = body });
    }

    private sealed class PendingBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
            => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new InvalidOperationException("Expected a cancellable body read");
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CapturedWarnings : ILogger<GoogleProgrammableSearchAdapter>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
