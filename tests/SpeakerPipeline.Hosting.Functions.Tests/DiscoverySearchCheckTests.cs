using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Hosting.Functions.Functions;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public sealed class DiscoverySearchCheckTests
{
    private const string Key = "synthetic-tavily-key";
    private const string Unresolved = " @microsoft.keyvault(SecretUri=https://fixture.example.test/secrets/example)";

    [Theory]
    [InlineData("Tavily", true, Key, 1, false, "successful_hit", 1)]
    [InlineData("Tavily", true, Key, 1, true, "successful_hit", 1)]
    [InlineData("Tavily", false, Key, 1, true, "disabled", 0)]
    [InlineData(null, true, Key, 1, false, "successful_empty", 1)] // Existing Google configuration
    [InlineData("GoogleProgrammableSearch", false, Key, 1, false, "disabled", 0)]
    [InlineData("Tavily", false, Key, 1, false, "disabled", 0)]
    [InlineData("Tavily", true, Key, 0, false, "disabled", 0)]
    [InlineData("Tavily", true, null, 1, false, "not_configured", 0)] // Google credentials are still present
    [InlineData("Tavily", true, null, 1, true, "not_configured", 0)]
    [InlineData("Tavily", true, Unresolved, 1, false, "not_configured", 0)]
    [InlineData("Tavily", true, Unresolved, 1, true, "not_configured", 0)]
    [InlineData("unknown", true, Key, 1, false, "unsupported_provider", 0)]
    public async Task Check_and_discovery_source_use_the_same_configured_provider(
        string? provider, bool enabled, string? tavilyKey, int budget, bool checkOnly, string expected, int expectedCalls)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Search:Enabled"] = enabled.ToString(),
            ["Search:Cx"] = "synthetic-cx",
            ["Search:ApiKey"] = "synthetic-google-key",
            ["Search:MaxQueriesPerRun"] = budget.ToString(),
            ["Search:Queries:0"] = " ",
            ["Search:Queries:1"] = "public conference proposals",
            ["Search:Queries:2"] = "additional public conference proposals",
        };
        if (provider is not null) settings["Search:Provider"] = provider;
        if (checkOnly) settings["Search:CheckOnly"] = "true";
        if (tavilyKey is not null) settings["Search:TavilyApiKey"] = tavilyKey;
        var services = new ServiceCollection();
        services.AddDiscoveryAgent(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var google = new Reply("""{"searchInformation":{"totalResults":"0"}}""");
        var tavily = new Reply("""{"results":[{"url":"https://fictional.example/call","content":"Index text"}]}""");
        var pages = new Reply("<main>Organizer page</main>");
        services.AddHttpClient(nameof(GoogleProgrammableSearchAdapter)).ConfigurePrimaryHttpMessageHandler(() => google);
        services.AddHttpClient(nameof(TavilySearchAdapter)).ConfigurePrimaryHttpMessageHandler(() => tavily);
        services.AddHttpClient(nameof(SearchSource)).ConfigurePrimaryHttpMessageHandler(() => pages);
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var check = ActivatorUtilities.CreateInstance<DiscoverySearchCheck>(scope.ServiceProvider);

        Assert.Equal(expected, await check.CheckAsync(default));
        Assert.Equal(expectedCalls, google.Calls + tavily.Calls);
        Assert.Equal(0, pages.Calls);

        var candidates = await scope.ServiceProvider.GetRequiredService<SearchSource>().FetchAsync();
        var diagnostics = scope.ServiceProvider.GetRequiredService<DiscoveryDiagnostics>();
        if (checkOnly)
        {
            Assert.Empty(candidates);
            Assert.Empty(diagnostics.Snapshot());
            Assert.Equal(0, diagnostics.SearchAttempts);
            Assert.Equal(0, google.Calls);
            Assert.Equal(expectedCalls, tavily.Calls);
            Assert.Equal(0, pages.Calls);
            return;
        }
        Assert.Equal(expectedCalls, diagnostics.SearchAttempts);
        Assert.Equal(provider is null ? expectedCalls * 2 : 0, google.Calls);
        Assert.Equal(provider == "Tavily" ? expectedCalls * 2 : 0, tavily.Calls);
        Assert.Equal(expected == "successful_hit" ? 1 : 0, pages.Calls);
        if (expected == "successful_hit")
        {
            var page = Assert.Single(candidates).Page!;
            Assert.Equal("Organizer page", page.Content);
            Assert.Equal("search", page.DiscoveredVia);
        }
        else Assert.Empty(candidates);
        if (expected is "not_configured" or "unsupported_provider") Assert.Equal(expected, Assert.Single(diagnostics.Snapshot()).Code);
        else Assert.Empty(diagnostics.Snapshot());
    }

    [Theory]
    [InlineData(200, """{"results":[]}""", "successful_empty")]
    [InlineData(200, """{"query":"fixture-query"}""", "invalid_payload")]
    [InlineData(401, "fixture-body", "http_401")]
    [InlineData(403, "fixture-body", "http_403")]
    [InlineData(429, "fixture-body", "http_429")]
    [InlineData(432, "fixture-body", "http_432")]
    [InlineData(433, "fixture-body", "http_433")]
    [InlineData(503, "fixture-body", "http_503")]
    public async Task Health_reports_one_sanitized_query_outcome(int status, string body, string expected)
    {
        var handler = new Reply(body, (HttpStatusCode)status);
        using var client = new HttpClient(handler);
        var config = Options.Create(new SearchOptions { Enabled = true, Provider = "Tavily", TavilyApiKey = "fixture-key",
            Queries = ["fixture-query", "another"] });
        var check = new DiscoverySearchCheck(new TavilySearchAdapter(client, config, TimeProvider.System), config);
        Assert.Equal(expected, await check.CheckAsync(default));
        Assert.Equal(1, handler.Calls);
        using var json = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("fixture-query", json.RootElement.GetProperty("query").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("max_results").GetInt32());
    }

    private sealed class Reply(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? LastBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            if (request.RequestUri!.Host == "fictional.example") Assert.Null(request.Headers.Authorization);
            return new(status) { Content = new StringContent(body) };
        }
    }
}
