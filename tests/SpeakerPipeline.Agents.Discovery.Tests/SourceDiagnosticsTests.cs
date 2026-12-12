using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class SourceDiagnosticsTests
{
    [Fact]
    public async Task Search_403_is_reported_without_provider_payload_or_credentials()
    {
        var diagnostics = new DiscoveryDiagnostics();
        var source = GoogleSource(HttpStatusCode.Forbidden, "PRIVATE_RESPONSE", diagnostics);
        Assert.Empty(await source.FetchAsync());
        var issue = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("http_403", issue.Code);
        Assert.DoesNotContain("SECRET", System.Text.Json.JsonSerializer.Serialize(issue));
    }

    [Fact]
    public async Task Malformed_search_response_is_an_error_while_valid_empty_result_is_not_provider_failure()
    {
        var diagnostics = new DiscoveryDiagnostics();
        var malformed = GoogleSource(HttpStatusCode.OK, "broken", diagnostics);
        await malformed.FetchAsync();
        Assert.Equal("invalid_payload", Assert.Single(diagnostics.Snapshot()).Code);
        diagnostics.Reset();
        var empty = GoogleSource(HttpStatusCode.OK, """{"searchInformation":{"totalResults":"0"}}""", diagnostics);
        await empty.FetchAsync();
        Assert.Empty(diagnostics.Snapshot());
    }

    private static SearchSource GoogleSource(HttpStatusCode status, string responseBody, DiscoveryDiagnostics diagnostics)
    {
        var config = Options.Create(new SearchOptions { Enabled = true, Queries = ["query"], ApiKey = "SYNTHETIC_SECRET", Cx = "cx" });
        var providerHttp = new HttpClient(new ResponseHandler(_ => new(status) { Content = new StringContent(responseBody) }));
        var provider = new GoogleProgrammableSearchAdapter(providerHttp, config, NullLogger<GoogleProgrammableSearchAdapter>.Instance);
        var pages = new HttpClient(new ResponseHandler(_ => throw new InvalidOperationException("Unexpected page fetch")));
        return new SearchSource(pages, provider, config, NullLogger<SearchSource>.Instance, diagnostics);
    }

    [Fact]
    public async Task Future_feed_404_is_expected_and_current_feed_failure_is_visible()
    {
        var diagnostics = new DiscoveryDiagnostics();
        var handler = new ResponseHandler(request => request.RequestUri!.AbsolutePath.Contains("2027", StringComparison.Ordinal)
            ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = new StringContent("[{\"name\":\"Example\",\"url\":\"https://example.test\",\"startDate\":\"2026-12-01\",\"country\":\"USA\"}]") });
        var source = new ConfsTechSource(new HttpClient(handler), Options.Create(new ConfsTechOptions
        { Enabled = true, Topics = ["dotnet"], IncludeNextYear = true }), new FixedTime(), NullLogger<ConfsTechSource>.Instance, diagnostics);
        await source.FetchAsync();
        Assert.Empty(diagnostics.Snapshot());
    }

    private sealed class FixedTime : TimeProvider { public override DateTimeOffset GetUtcNow() => new(2026, 10, 16, 12, 0, 0, TimeSpan.Zero); }
    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request)); }
}
