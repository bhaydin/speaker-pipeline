using Microsoft.Extensions.Options;
using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Hosting.Functions.Functions;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public sealed class DiscoverySearchCheckTests
{
    [Theory]
    [InlineData(false, 1, "disabled", 0)]
    [InlineData(true, 0, "disabled", 0)]
    [InlineData(true, 10, "http_403", 1)]
    public async Task Check_respects_source_settings_and_only_uses_one_configured_query(
        bool enabled, int budget, string outcome, int expectedCount)
    {
        var diagnostics = new DiscoveryDiagnostics();
        var search = new Denied(diagnostics);
        var options = Options.Create(new SearchOptions { Enabled = enabled, MaxQueriesPerRun = budget, Queries = ["", "first", "second"] });

        Assert.Equal(outcome, await new DiscoverySearchCheck(search, options, diagnostics).CheckAsync(default));
        Assert.Equal(expectedCount, search.Calls);
    }

    private sealed class Denied(DiscoveryDiagnostics diagnostics) : ISearchAdapter
    {
        public int Calls { get; private set; }
        public Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int maxResults, CancellationToken ct = default)
        {
            Calls++;
            Assert.Equal("first", query);
            Assert.Equal(1, maxResults);
            diagnostics.Add("search", "http_403");
            return Task.FromResult<IReadOnlyList<SearchHit>>([]);
        }
    }
}
