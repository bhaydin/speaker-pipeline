using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public partial class DiscoveryAgentTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Check_only_and_disabled_discovery_preserve_baseline_without_search_calls(bool enabled, bool checkOnly)
    {
        var provider = new MockHttp((_, _) => SearchResults(Organizer));
        var pages = new MockHttp((_, _) => Html(OpenQuote));
        using var services = SearchServices(new BudgetClock(), provider, pages, enabled, checkOnly);

        var report = await services.GetRequiredService<DiscoveryAgent>().RunAsync();

        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, pages.Calls);
        Assert.Equal(0, report.Funnel.ConfiguredSearchQueries);
        Assert.Equal(0, report.Funnel.SearchQueries);
        Assert.Equal(0, report.SourceCoverage![nameof(SearchSource)]);
        AssertBaseline(report);
        Assert.Empty(report.Issues!);
    }

    [Fact]
    public async Task Queries_and_live_pages_share_five_minutes_then_the_next_run_can_fetch_all_100()
    {
        var clock = new BudgetClock();
        var provider = new MockHttp((_, query) =>
        {
            clock.Advance(10);
            return SearchResults(Enumerable.Range(0, 10)
                .Select(i => $"https://calls.example.test/{query}/{i}").ToArray());
        });
        var secondsPerPage = 10;
        var pages = new TimedHandler(() => clock.Advance(secondsPerPage), () => Html(OpenQuote));
        using var services = SearchServices(clock, provider, pages);
        var agent = services.GetRequiredService<DiscoveryAgent>();

        var partial = await agent.RunAsync();

        // Ten queries spend 100 seconds. Page 20 is in flight at the five-minute boundary.
        Assert.Equal(10, provider.Calls);
        Assert.Equal(10, partial.Funnel.SearchQueries);
        Assert.Equal(10, partial.Funnel.SearchHitQueries);
        Assert.Equal(20, pages.Calls);
        Assert.Equal(1, pages.Canceled);
        Assert.Equal(19, partial.SourceCoverage![nameof(SearchSource)]);
        Assert.Equal(21, partial.Funnel.Dropped["not_event"]); // 19 search pages plus watchlist and recheck.
        AssertBudgetExpired(partial);
        AssertBaseline(partial);

        secondsPerPage = 1;
        var recovered = await agent.RunAsync();

        Assert.Equal(20, provider.Calls);
        Assert.Equal(120, pages.Calls);
        Assert.Equal(10, recovered.Funnel.SearchQueries);
        Assert.Equal(10, recovered.Funnel.SearchHitQueries);
        Assert.Equal(100, recovered.SourceCoverage![nameof(SearchSource)]);
        Assert.Equal(25, recovered.Funnel.Dropped["not_event"]);
        Assert.Equal(77, recovered.Funnel.Dropped["extraction_budget"]);
        Assert.Empty(recovered.Issues!);
        AssertBaseline(recovered);
    }

    [Fact]
    public async Task Budget_expiring_during_a_provider_request_counts_the_attempt_and_stops_only_search()
    {
        var clock = new BudgetClock();
        var provider = new TimedHandler(() => clock.Advance(150), () => SearchResults());
        var pages = new MockHttp((_, _) => Html(OpenQuote));
        using var services = SearchServices(clock, provider, pages);

        var report = await services.GetRequiredService<DiscoveryAgent>().RunAsync();

        Assert.Equal(2, provider.Calls);
        Assert.Equal(1, provider.Canceled);
        Assert.Equal(2, report.Funnel.SearchQueries);
        Assert.Equal(10, report.Funnel.ConfiguredSearchQueries);
        Assert.Equal(1, report.Funnel.SearchEmptyQueries);
        Assert.Equal(0, report.Funnel.SearchHitQueries);
        Assert.Equal(0, pages.Calls);
        AssertBudgetExpired(report);
        AssertBaseline(report);
    }

    [Fact]
    public async Task Expiry_during_query_preparation_does_not_count_an_http_attempt()
    {
        var clock = new BudgetClock();
        var provider = new MockHttp((_, _) => SearchResults());
        var pages = new MockHttp((_, _) => Html(OpenQuote));
        using var services = SearchServices(clock, provider, pages);
        var search = services.GetRequiredService<SearchSource>();
        var diagnostics = services.GetRequiredService<DiscoveryDiagnostics>();

        // Reading today's date to prepare the publication filter occurs before SendAsync.
        clock.ExpireOnDateRead = true;
        Assert.Empty(await search.FetchAsync());

        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, diagnostics.SearchAttempts);
        Assert.Equal("budget_exhausted", Assert.Single(diagnostics.Snapshot()).Code);
    }

    [Fact]
    public async Task Existing_Google_search_does_not_inherit_the_Tavily_budget()
    {
        var clock = new BudgetClock();
        var provider = new TimedHandler(() => clock.Advance(60), () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"items":[]}"""),
        });
        using var services = SearchServices(clock, provider, new MockHttp((_, _) => Html(OpenQuote)),
            providerName: "GoogleProgrammableSearch");

        var report = await services.GetRequiredService<DiscoveryAgent>().RunAsync();

        Assert.Equal(10, provider.Calls);
        Assert.Equal(10, report.Funnel.SearchEmptyQueries);
        Assert.Empty(report.Issues!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caller_cancellation_wins_when_the_budget_expires_in_flight(bool duringQuery)
    {
        var clock = new BudgetClock();
        using var caller = new CancellationTokenSource();
        void ExpireAndCancel()
        {
            clock.Advance(300);
            caller.Cancel();
        }
        var provider = new TimedHandler(() => { if (duringQuery) ExpireAndCancel(); }, () => SearchResults(Organizer));
        var pages = new TimedHandler(ExpireAndCancel, () => Html(OpenQuote));
        using var services = SearchServices(clock, provider, pages);
        var source = services.GetRequiredService<SearchSource>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.FetchAsync(caller.Token));

        Assert.True(caller.IsCancellationRequested);
        Assert.Equal(1, duringQuery ? provider.Canceled : pages.Canceled);
    }

    private static void AssertBudgetExpired(DiscoveryRunReport report)
    {
        var issue = Assert.Single(report.Issues!);
        Assert.Equal(("search", "budget_exhausted", 1), (issue.Source, issue.Code, issue.Count));
    }

    private static void AssertBaseline(DiscoveryRunReport report)
    {
        Assert.Equal(1, report.SourceCoverage![nameof(WatchlistSource)]);
        Assert.Equal(1, report.SourceCoverage[nameof(TrackedCfpRechecks)]);
        Assert.Equal(1, report.SourceCoverage[nameof(StubSourceAdapter)]);
    }

    private static ServiceProvider SearchServices(TimeProvider clock, HttpMessageHandler provider, HttpMessageHandler pages,
        bool enabled = true, bool checkOnly = false, string providerName = "Tavily")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Search:Provider"] = providerName, ["Search:TavilyApiKey"] = "fictional-key",
            ["Search:ApiKey"] = "fictional-key", ["Search:Cx"] = "fictional-cx",
            ["Search:Enabled"] = enabled.ToString(), ["Search:CheckOnly"] = checkOnly.ToString(),
            ["Discovery:Watchlist:0:Url"] = "https://cedar.example.test/call",
        }).Build();
        var services = new ServiceCollection().AddSingleton(clock).AddDiscoveryAgent(config);
        services.Configure<SearchOptions>(options => options.Queries = SearchSettings().Value.Queries);
        services.AddHttpClient(nameof(TavilySearchAdapter)).ConfigurePrimaryHttpMessageHandler(() => provider);
        services.AddHttpClient(nameof(GoogleProgrammableSearchAdapter)).ConfigurePrimaryHttpMessageHandler(() => provider);
        services.AddHttpClient(nameof(SearchSource)).ConfigurePrimaryHttpMessageHandler(() => pages);
        foreach (var name in new[] { nameof(WatchlistSource), nameof(TrackedCfpRechecks) })
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new MockHttp((_, _) => Html(OpenQuote)));
        var tracked = Event("pine-forum-2033", EventCategory.Monitor) with { Name = "Pine Forum 2033", CfpUrl = Organizer };
        services.AddSingleton<IOpportunityApiClient>(new OpportunityFixture(new OpportunityRecord { Event = tracked }));
        services.AddSingleton<ISpeakerPipelineApiClient>(new RecordingApiClient(tracked));
        services.AddKeyedSingleton<IChatClient>(DiscoveryChatClientExtensions.DiscoveryClientKey,
            new ExtractionChatClient("""{"isEvent":false}"""));
        const string feed = "https://fir.example.test/call";
        services.AddSingleton<ISourceAdapter>(new StubSourceAdapter(
            DiscoveryCandidate.ForExtracted(feed, SourceSeenOn.ConfsTech, OfficialEvent("Fir Forum 2033", feed))));
        return services.BuildServiceProvider();
    }

    private sealed class TimedHandler(Action advance, Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int Canceled { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            advance();
            if (cancellationToken.IsCancellationRequested) Canceled++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(response());
        }
    }

    // Only the search budget uses this clock. Advance it synchronously inside the mock transport.
    private sealed class BudgetClock : TimeProvider
    {
        private TimeSpan _elapsed;
        private readonly List<OneShot> _timers = [];
        public bool ExpireOnDateRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            if (ExpireOnDateRead) Advance(300);
            return ReplayClock.GetUtcNow() + _elapsed;
        }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new OneShot(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(int seconds)
        {
            _elapsed += TimeSpan.FromSeconds(seconds);
            foreach (var timer in _timers.ToArray())
                if (timer.Due <= _elapsed) timer.Fire();
        }

        private sealed class OneShot(BudgetClock clock, TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan Due { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException();
                Due = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : clock._elapsed + dueTime;
                return true;
            }
            public void Fire() { Dispose(); callback(state); }
            public void Dispose() => clock._timers.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
