using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class GoogleSearchDiagnosticsTests
{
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

    private static async Task AssertForbiddenResponseAsync(string body, string expectedReason)
    {
        var logger = new CapturedWarnings();
        var diagnostics = new DiscoveryDiagnostics();
        using var client = new HttpClient(new ForbiddenResponse(new StringContent(body)));
        var adapter = new GoogleProgrammableSearchAdapter(client,
            Options.Create(new SearchOptions { ApiKey = "PRIVATE_KEY", Cx = "PRIVATE_CX" }), logger, diagnostics);

        Assert.Empty(await adapter.SearchAsync("PRIVATE_QUERY", 3));

        Assert.Equal("http_403", Assert.Single(diagnostics.Snapshot()).Code);
        var warning = Assert.Single(logger.Messages);
        Assert.Contains("HTTP 403", warning);
        Assert.Contains("Provider reason: " + expectedReason + ".", warning);
        Assert.DoesNotContain("PRIVATE", warning);
        Assert.DoesNotContain("https://", warning);
    }

    private sealed class ForbiddenResponse(HttpContent body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = body });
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
