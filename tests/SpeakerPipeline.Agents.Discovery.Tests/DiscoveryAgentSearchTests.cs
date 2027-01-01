using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public partial class DiscoveryAgentTests
{
    private const string Organizer = "https://pine.example.test/call";
    private const string OpenQuote = "We are accepting proposals.";
    private const string ClosedQuote = "Submissions have closed.";
    private const string Snippet = "Search index says submissions are open!";
    private static readonly TimeProvider ReplayClock = new FixedClock(new(2032, 12, 5, 12, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData(false, 0, 0, 3)]
    [InlineData(true, 10, 100, 25)]
    public async Task Search_preserves_baseline_organizer_coverage_within_the_global_budget(
        bool enabled, int expectedQueries, int expectedSearchPages, int expectedExtractions)
    {
        const string watch = "https://cedar.example.test/call";
        const string directory = "https://spruce.example.test/call";
        const string feed = "https://fir.example.test/call";
        var tracked = Event("historical-key", EventCategory.Monitor) with { Name = "Pine Forum 2033", CfpUrl = Organizer };
        var api = new RecordingApiClient(tracked);
        var opportunity = new OpportunityFixture(new OpportunityRecord { Event = tracked });
        var provider = new MockHttp((_, call) => SearchResults(Enumerable.Range((call - 1) * 10, 10)
            .Select(i => i == 0 ? Organizer : $"https://search.example.test/{i}").ToArray()));
        using var providerClient = new HttpClient(provider);
        var pages = new MockHttp((_, _) => Html(OpenQuote));
        using var pageClient = new HttpClient(pages);
        var options = Options.Create(new DiscoveryOptions { Watchlist = [new() { Url = watch, Source = SourceSeenOn.Direct }] });
        var search = SearchSettings(enabled);
        var diagnostics = new DiscoveryDiagnostics();
        var directoryAndFeed = new StubSourceAdapter(
            DiscoveryCandidate.ForPage(new(directory, SourceSeenOn.Direct, OpenQuote)),
            DiscoveryCandidate.ForExtracted(feed, SourceSeenOn.ConfsTech, OfficialEvent("Fir Forum 2033", feed)));
        var chat = new ExtractionChatClient(respond: prompt =>
        {
            foreach (var (url, name) in new[] { (Organizer, tracked.Name), (watch, "Cedar Forum 2033"), (directory, "Spruce Forum 2033") })
                if (prompt.Contains(url, StringComparison.Ordinal)) return JsonSerializer.Serialize(OfficialEvent(name, url));
            return """{"isEvent":false}""";
        });
        var agent = new DiscoveryAgent(chat, api, [
            SearchLane(providerClient, pageClient, search, diagnostics),
            new WatchlistSource(pageClient, options, NullLogger<WatchlistSource>.Instance), directoryAndFeed],
            options, search, NullLogger<DiscoveryAgent>.Instance, diagnostics, new(pageClient, opportunity), ReplayClock);

        var report = await agent.RunAsync();

        Assert.Equal(expectedQueries, provider.Calls);
        Assert.Equal(expectedExtractions, chat.Calls);
        Assert.Equal(expectedSearchPages, report.SourceCoverage![nameof(SearchSource)]);
        Assert.Equal(1, report.SourceCoverage[nameof(TrackedCfpRechecks)]); // Also returned as the first search hit.
        Assert.Equal(1, report.SourceCoverage[nameof(WatchlistSource)]);
        Assert.False(pages.SawAuthorization);
        var board = await api.GetEventsAsync();
        Assert.Equal(4, board.Count);
        Assert.Equal(new[] { Organizer, watch, directory }.Order(),
            board.Where(row => CfpAvailability.IsConfirmedOpen(row, ReplayClock.GetUtcNow()))
                .Select(row => row.CfpEvidence!.SourceUrl).Order());
        Assert.Contains(board, row => row.SourceSeenOn == SourceSeenOn.ConfsTech);
        if (enabled)
        {
            Assert.Equal(1, report.Funnel.Dropped["duplicate_page"]);
            Assert.Equal(77, report.Funnel.Dropped["extraction_budget"]);
        }
    }

    [Theory]
    [InlineData("Tavily")]
    [InlineData("GoogleProgrammableSearch")]
    public async Task Four_denied_runs_preserve_baseline_sources_and_the_fifth_can_discover_a_new_organizer(string providerName)
    {
        const string watched = "https://cedar.example.test/call";
        var provider = new MockHttp((_, call) => call <= 4
            ? new(HttpStatusCode.Forbidden) { Content = new StringContent("synthetic denied body") }
            : providerName == "Tavily" ? SearchResults(Organizer) : new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { items = new[] { new { link = Organizer } } }) });
        using var providerClient = new HttpClient(provider);
        var pages = new MockHttp((_, _) => Html(OpenQuote));
        using var pageClient = new HttpClient(pages);
        using var feedClient = new HttpClient(new MockHttp((_, _) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new[] { new { name = "Fir Forum 2033", url = "https://fir.example.test/",
                startDate = "2033-05-10", online = true } }),
        }));
        var api = new RecordingApiClient();
        var search = SearchSettings(provider: providerName);
        var discovery = Options.Create(new DiscoveryOptions { Watchlist = [new() { Url = watched, Source = SourceSeenOn.Direct }] });
        var diagnostics = new DiscoveryDiagnostics();
        var feed = new ConfsTechSource(feedClient, Options.Create(new ConfsTechOptions
        {
            Enabled = true, RawBaseUrl = "https://feed.example.test", Topics = ["data"], IncludeNextYear = false,
        }), ReplayClock, NullLogger<ConfsTechSource>.Instance, diagnostics);
        var chat = new ExtractionChatClient(respond: prompt => JsonSerializer.Serialize(prompt.Contains(watched, StringComparison.Ordinal)
            ? OfficialEvent("Cedar Forum 2033", watched) : OfficialEvent("Pine Forum 2033", Organizer)));
        var agent = new DiscoveryAgent(chat, api, [SearchLane(providerClient, pageClient, search, diagnostics),
            new WatchlistSource(pageClient, discovery, NullLogger<WatchlistSource>.Instance), feed],
            discovery, search, NullLogger<DiscoveryAgent>.Instance, diagnostics, timeProvider: ReplayClock);

        for (int run = 1; run <= 4; run++)
        {
            var report = await agent.RunAsync();
            Assert.Equal(run, provider.Calls);
            Assert.Equal(1, report.Funnel.SearchQueries);
            Assert.Equal(10, report.Funnel.ConfiguredSearchQueries);
            Assert.Equal(1, report.SourceCoverage![nameof(WatchlistSource)]);
            Assert.Equal(1, report.SourceCoverage[nameof(ConfsTechSource)]);
            Assert.Equal(0, report.SourceCoverage[nameof(SearchSource)]);
            Assert.Equal(1, Assert.Single(report.Issues!, i => i.Code == "http_403").Count);
            Assert.DoesNotContain(report.Issues!, i => i.Source == "search" && i.Code == "empty_source");
            var board = await api.GetEventsAsync();
            Assert.Equal(2, board.Count);
            Assert.True(CfpAvailability.IsConfirmedOpen(Assert.Single(board, row => row.CfpUrl == watched), ReplayClock.GetUtcNow()));
        }
        var recovered = await agent.RunAsync();
        Assert.Equal(14, provider.Calls);
        Assert.Equal(10, recovered.Funnel.SearchQueries);
        Assert.Equal(10, recovered.Funnel.ConfiguredSearchQueries);
        Assert.Equal(1, recovered.SourceCoverage![nameof(SearchSource)]);
        Assert.Equal(1, recovered.SourceCoverage[nameof(WatchlistSource)]);
        Assert.Equal(1, recovered.SourceCoverage[nameof(ConfsTechSource)]);
        Assert.Empty(recovered.Issues!);
        var added = Assert.Single(recovered.Changed);
        var found = await api.GetEventAsync(added.Slug);
        Assert.NotNull(found);
        Assert.True(CfpAvailability.IsConfirmedOpen(found, ReplayClock.GetUtcNow()));
        Assert.Equal("Discovered via search", found.StatusDetail);
        Assert.Equal("Search", found.DiscoverySource);
        Assert.Equal(ReplayClock.GetUtcNow(), found.DiscoveryFirstSeenUtc);
        Assert.Equal(Organizer, found.DiscoveryListingUrl);
        Assert.Equal(1, recovered.Funnel.SourceMetrics["new from Search"]);
        Assert.False(pages.SawAuthorization);
    }

    [Fact]
    public async Task Stale_open_snippet_and_publication_date_never_enter_extraction_or_the_board()
    {
        var provider = new MockHttp((_, _) => SearchResults(Organizer));
        using var providerClient = new HttpClient(provider);
        var pages = new MockHttp((_, _) => Html($"Pine Forum 2033. {ClosedQuote}"));
        using var pageClient = new HttpClient(pages);
        var chatPrompt = "";
        var chat = new ExtractionChatClient(respond: prompt =>
        {
            chatPrompt = prompt;
            return JsonSerializer.Serialize(OfficialEvent("Pine Forum 2033", Organizer) with
            {
                CfpStatus = prompt.Contains(ClosedQuote, StringComparison.Ordinal) ? CfpStatus.Closed : CfpStatus.Open,
                CfpEvidenceText = ClosedQuote,
            });
        });
        var api = new RecordingApiClient();
        var search = SearchSettings();
        var diagnostics = new DiscoveryDiagnostics();
        var agent = new DiscoveryAgent(chat, api, [SearchLane(providerClient, pageClient, search, diagnostics)],
            Options.Create(new DiscoveryOptions()), search, NullLogger<DiscoveryAgent>.Instance, diagnostics);

        var report = await agent.RunAsync();

        Assert.Equal(1, report.Funnel.Dropped["cfp_closed"]);
        Assert.Empty(await api.GetEventsAsync());
        Assert.DoesNotContain(Snippet, chatPrompt);
        Assert.DoesNotContain("2029-01-01", chatPrompt);
        Assert.DoesNotContain(search.Value.Queries[0], chatPrompt);
        Assert.Contains(ClosedQuote, chatPrompt);
        Assert.Equal(1, pages.Calls); // Duplicate hits across all queries collapse to one live check.
        Assert.False(pages.SawAuthorization);
    }

    [Theory]
    [InlineData(CfpDeadlinePrecision.DateOnly, "March 8", "2033-03-08T17:00:00-06:00", "2033-03-08T00:00:00+00:00")]
    [InlineData(CfpDeadlinePrecision.ZonedTime, "March 8 at 17:00 UTC-06:00", "2033-03-08T17:00:00-06:00", "2033-03-08T17:00:00-06:00")]
    [InlineData(CfpDeadlinePrecision.Rolling, "Submissions are rolling", "2033-03-08T17:00:00-06:00", null)]
    [InlineData(CfpDeadlinePrecision.Unknown, null, "2033-03-08T17:00:00-06:00", null)]
    public async Task Search_updates_only_the_matching_edition_and_preserves_the_published_cutoff(
        CfpDeadlinePrecision precision, string? deadlineQuote, string extractedDeadline, string? expectedDeadline)
    {
        var prior = Event("previous-key", EventCategory.Pass) with
            { Name = "Pine Forum 2032", CfpUrl = Organizer, DoNotResurface = true };
        var current = Event("current-key", EventCategory.SubmitNow) with
        {
            Name = "Pine Forum 2033", CfpUrl = Organizer, Notes = "Keep my private note",
            NextAction = "Ask about the track", StatusDetail = "Owner decision", Priority = Priority.High,
            CfpDeadline = ReplayClock.GetUtcNow().AddDays(3),
            CfpEvidence = new("https://listing.example.test/calls", ReplayClock.GetUtcNow(), CfpStatus.Open,
                ReplayClock.GetUtcNow().AddDays(3), CfpDeadlinePrecision.ZonedTime, "Listed cutoff", false),
        };
        var api = new RecordingApiClient(prior, current);
        using var providerClient = new HttpClient(new MockHttp((_, _) => SearchResults(Organizer)));
        using var pageClient = new HttpClient(new MockHttp((_, _) => Html($"{current.Name}. {OpenQuote} {deadlineQuote}")));
        var extracted = OfficialEvent(current.Name, Organizer) with
        {
            DeadlinePrecision = precision, DeadlineText = deadlineQuote, CfpDeadline = DateTimeOffset.Parse(extractedDeadline),
        };
        var search = SearchSettings();
        var diagnostics = new DiscoveryDiagnostics();
        var agent = new DiscoveryAgent(new ExtractionChatClient(JsonSerializer.Serialize(extracted)), api,
            [SearchLane(providerClient, pageClient, search, diagnostics)], Options.Create(new DiscoveryOptions()), search,
            NullLogger<DiscoveryAgent>.Instance, diagnostics, timeProvider: ReplayClock);

        var report = await agent.RunAsync();

        Assert.Equal(current.Slug, Assert.Single(report.Changed).Slug);
        Assert.Equal(prior, await api.GetEventAsync(prior.Slug));
        var updated = Assert.Single(api.UpsertedEvents);
        Assert.Equal((current.Notes, current.Priority, current.NextAction, current.Category, current.StatusDetail),
            (updated.Notes, updated.Priority, updated.NextAction, updated.Category, updated.StatusDetail));
        Assert.True(CfpAvailability.IsConfirmedOpen(updated, ReplayClock.GetUtcNow()));
        Assert.Equal(precision, updated.CfpEvidence!.DeadlinePrecision);
        Assert.Equal(deadlineQuote, updated.CfpEvidence.DeadlineText);
        Assert.Equal(expectedDeadline is null ? null : DateTimeOffset.Parse(expectedDeadline), updated.CfpEvidence.Deadline);
        Assert.Equal(updated.CfpEvidence.Deadline, updated.CfpDeadline);
    }

    private static IOptions<SearchOptions> SearchSettings(bool enabled = true, string provider = "Tavily") => Options.Create(new SearchOptions
    {
        Provider = provider, TavilyApiKey = "fictional-key", ApiKey = "fictional-key", Cx = "fictional-cx", Enabled = enabled,
        Queries = Enumerable.Range(1, 10).Select(i => $"public developer conference call for speakers {i}").ToList(),
    });

    private static SearchSource SearchLane(HttpClient provider, HttpClient pages, IOptions<SearchOptions> search, DiscoveryDiagnostics diagnostics) =>
        new(pages, search.Value.Provider == "Tavily" ? new TavilySearchAdapter(provider, search, ReplayClock)
            : new GoogleProgrammableSearchAdapter(provider, search, NullLogger<GoogleProgrammableSearchAdapter>.Instance),
            search, NullLogger<SearchSource>.Instance, diagnostics);

    private static ExtractedEvent OfficialEvent(string name, string url) => new()
    {
        IsEvent = true, EventName = name, CfpStatus = CfpStatus.Open, CfpUrl = url, CfpEvidenceText = OpenQuote,
        IsOrganizerPage = true, Confidence = 9,
    };

    private static HttpResponseMessage SearchResults(params string[] urls) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { results = urls.Select(url => new { url, title = Snippet, content = Snippet, published_date = "2029-01-01" }) }),
    };

    private static HttpResponseMessage Html(string content) => new(HttpStatusCode.OK)
        { Content = new StringContent($"<main>{content}</main>") };

    private sealed class MockHttp(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool SawAuthorization { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SawAuthorization |= request.Headers.Authorization is not null;
            return Task.FromResult(respond(request, ++Calls));
        }
    }

    private sealed class FixedClock(DateTimeOffset utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utc;
    }
}
