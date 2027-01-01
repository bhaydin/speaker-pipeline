using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public class ConfsTechSourceTests
{
    [Fact]
    public async Task A_valid_topic_with_only_expired_calls_is_a_successful_read_without_a_failure()
    {
        using var client = new HttpClient(new TopicHandler(_ => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""[{"name":"Expired","url":"https://example.test/","startDate":"2026-05-10","cfpEndDate":"2026-02-10"}]""")
        }));
        var diagnostics = new DiscoveryDiagnostics();
        var source = new ConfsTechSource(client, Microsoft.Extensions.Options.Options.Create(new ConfsTechOptions
        {
            Enabled = true, IncludeNextYear = false, Topics = ["data"], RawBaseUrl = "https://feed.example",
        }), new TestTime(DateTimeOffset.Parse("2033-01-01T05:00:00Z")), NullLogger<ConfsTechSource>.Instance, diagnostics);
        Assert.Empty(await source.FetchAsync());
        Assert.Empty(diagnostics.Snapshot());
        Assert.Equal(1, diagnostics.AttemptedReads["attempted reads confs.tech"]);
        Assert.Equal(1, diagnostics.SuccessfulReads["successful reads confs.tech"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("""{"online":"yes"}""")]
    public async Task A_malformed_row_does_not_turn_a_successful_feed_into_a_failed_request(string malformed)
    {
        using var http = new HttpClient(new TopicHandler(_ => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent($$"""[{{malformed}},{"name":"Northwoods Cloud","url":"https://cloud.example/","startDate":"2033-05-10","cfpEndDate":"2033-02-10"}]""")
        }));
        var diagnostics = new DiscoveryDiagnostics();
        var source = new ConfsTechSource(http, Microsoft.Extensions.Options.Options.Create(new ConfsTechOptions
        {
            Enabled = true, UsOnly = false, IncludeNextYear = false, Topics = ["cloud"], RawBaseUrl = "https://feed.example",
        }), new TestTime(DateTimeOffset.Parse("2033-01-01T05:00:00Z")), NullLogger<ConfsTechSource>.Instance, diagnostics);
        Assert.Single(await source.FetchAsync());
        Assert.Equal("invalid_row", Assert.Single(diagnostics.Snapshot()).Code);
        Assert.Equal(1, diagnostics.SuccessfulReads["successful reads confs.tech"]);
    }

    [Fact]
    public async Task Failed_topic_and_empty_topic_count_as_two_attempts_with_one_success()
    {
        using var client = new HttpClient(new TopicHandler(request => request.RequestUri!.AbsolutePath.EndsWith("data.json")
            ? new(System.Net.HttpStatusCode.ServiceUnavailable)
            : new(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") }));
        var diagnostics = new DiscoveryDiagnostics();
        var source = new ConfsTechSource(client, Microsoft.Extensions.Options.Options.Create(new ConfsTechOptions
        {
            Enabled = true, IncludeNextYear = false, Topics = ["data", "cloud"], RawBaseUrl = "https://feed.example",
        }), new TestTime(DateTimeOffset.Parse("2033-01-01T05:00:00Z")), NullLogger<ConfsTechSource>.Instance, diagnostics);
        Assert.Empty(await source.FetchAsync());
        Assert.Equal(2, diagnostics.AttemptedReads["attempted reads confs.tech"]);
        Assert.Equal(1, diagnostics.SuccessfulReads["successful reads confs.tech"]);
        diagnostics.Reset();
        Assert.Empty(diagnostics.AttemptedReads);
        Assert.Empty(diagnostics.SuccessfulReads);
    }

    [Fact]
    public void Explicit_topics_replace_defaults_and_watch_targets_are_bound_once()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConfsTech:Topics:0"] = "data",
            ["Discovery:Watchlist:0:Url"] = "https://organizer.example/call",
        }).Build();
        using var services = new ServiceCollection().AddDiscoveryAgent(config).BuildServiceProvider();
        Assert.Equal(["data"], services.GetRequiredService<IOptions<ConfsTechOptions>>().Value.Topics);
        Assert.Single(services.GetRequiredService<IOptions<DiscoveryOptions>>().Value.Watchlist);
    }

    [Theory]
    [InlineData(2026, 12, 31)]
    [InlineData(2027, 1, 1)]
    public async Task Reads_current_and_next_year_once_per_topic_and_retains_partial_results(int year, int month, int day)
    {
        var now = new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero);
        var requests = new List<string>();
        using var client = new HttpClient(new TopicHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            if (path.EndsWith("data.json")) throw new TaskCanceledException("Feed timed out.");
            var json = $$"""[{"name":"Northwoods Cloud","url":"https://cloud.example/","startDate":"{{year + 1}}-05-10","cfpEndDate":"{{year + 1}}-02-10"}]""";
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) };
        }));
        var diagnostics = new DiscoveryDiagnostics();
        var source = new ConfsTechSource(client, Microsoft.Extensions.Options.Options.Create(new ConfsTechOptions
        {
            Enabled = true, UsOnly = false, RawBaseUrl = "https://feed.example", Topics = ["data", "dotnet", " dotnet "],
        }), new TestTime(now), NullLogger<ConfsTechSource>.Instance, diagnostics);

        var surviving = await source.FetchAsync();

        Assert.Equal([$"/{year}/data.json", $"/{year}/dotnet.json", $"/{year + 1}/data.json", $"/{year + 1}/dotnet.json"], requests);
        Assert.NotEmpty(surviving);
        Assert.All(surviving, c => Assert.Equal(CfpDeadlinePrecision.DateOnly, c.Extracted!.DeadlinePrecision));
        Assert.Equal(2, Assert.Single(diagnostics.Snapshot()).Count);
    }

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class TopicHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    // A fixed "now" so date filters are deterministic.
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 0, 0, 0, TimeSpan.Zero);

    private static ConfsTechOptions Options() => new() { Enabled = true };

    private static ConfsTechEntry Entry(
        string name = "Great Lakes Cloud Conf 2026",
        string url = "https://greatlakescloud.example/2026",
        string? start = "2026-10-01",
        string? end = "2026-10-03",
        string? city = "Milwaukee, WI",
        string? country = "U.S.A.",
        bool? online = false,
        string? cfpUrl = null,
        string? cfpEnd = null) => new()
        {
            Name = name,
            Url = url,
            StartDate = start,
            EndDate = end,
            City = city,
            Country = country,
            Online = online,
            CfpUrl = cfpUrl,
            CfpEndDate = cfpEnd,
        };

    // --- Mapping -------------------------------------------------------------

    [Fact]
    public void Maps_structured_entry_to_pre_extracted_candidate()
    {
        var entry = Entry(cfpUrl: "https://greatlakescloud.example/cfp", cfpEnd: "2026-08-15");

        var candidates = ConfsTechSource.BuildCandidates([entry], Now, Options());

        var c = Assert.Single(candidates);
        Assert.Equal(SourceSeenOn.ConfsTech, c.Source);
        Assert.Null(c.Page);                       // structured: no page needing extraction
        Assert.NotNull(c.Extracted);
        Assert.Equal("https://greatlakescloud.example/cfp", c.Url); // provenance points at the CFP

        var e = c.Extracted!;
        Assert.True(e.IsEvent);
        Assert.Equal("Great Lakes Cloud Conf 2026", e.EventName);
        Assert.Equal(ConfsTechSource.StructuredConfidence, e.Confidence);
        Assert.Equal(EventFormat.InPerson, e.Format);
        Assert.Equal(CfpStatus.Open, e.CfpStatus);
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero), e.CfpDeadline);
        Assert.Equal("Milwaukee, WI, U.S.A.", e.Location);
    }

    [Fact]
    public void Cfp_without_deadline_stays_unknown()
    {
        var entry = Entry(cfpUrl: "https://x.example/cfp", cfpEnd: null);

        var e = Assert.Single(ConfsTechSource.BuildCandidates([entry], Now, Options())).Extracted!;

        Assert.Equal(CfpStatus.Unknown, e.CfpStatus);
        Assert.Equal("https://x.example/cfp", e.CfpUrl);
    }

    [Theory]
    [InlineData(true, "Austin, TX", EventFormat.Hybrid)]   // has a physical city + online option
    [InlineData(true, null, EventFormat.Virtual)]           // online only
    [InlineData(false, "Austin, TX", EventFormat.InPerson)]
    public void Derives_format_from_online_and_city(bool online, string? city, EventFormat expected)
    {
        var entry = Entry(city: city, country: "U.S.A.", online: online);

        var e = Assert.Single(ConfsTechSource.BuildCandidates([entry], Now, Options())).Extracted!;

        Assert.Equal(expected, e.Format);
    }

    // --- Date filters --------------------------------------------------------

    [Fact]
    public void Drops_events_that_already_started()
    {
        var past = Entry(start: "2026-01-10", end: "2026-01-12");

        Assert.Empty(ConfsTechSource.BuildCandidates([past], Now, Options()));
    }

    [Fact]
    public void Drops_events_whose_cfp_already_closed()
    {
        var closed = Entry(cfpUrl: "https://x/cfp", cfpEnd: "2026-05-01"); // before Now

        Assert.Empty(ConfsTechSource.BuildCandidates([closed], Now, Options()));
    }

    [Fact]
    public void Drops_entries_missing_name_or_url()
    {
        var noName = Entry(name: "");
        var noUrl = Entry(url: "");

        Assert.Empty(ConfsTechSource.BuildCandidates([noName, noUrl], Now, Options()));
    }

    // --- Geo filter ----------------------------------------------------------

    [Fact]
    public void Drops_non_us_events_without_an_online_option()
    {
        var foreign = Entry(city: "Frankfurt am Main", country: "Germany", online: false);

        Assert.Empty(ConfsTechSource.BuildCandidates([foreign], Now, Options()));
    }

    [Fact]
    public void Keeps_non_us_events_that_offer_an_online_option()
    {
        var foreignOnline = Entry(city: "Frankfurt am Main", country: "Germany", online: true);

        Assert.Single(ConfsTechSource.BuildCandidates([foreignOnline], Now, Options()));
    }

    [Fact]
    public void Us_only_can_be_disabled()
    {
        var foreign = Entry(city: "Frankfurt am Main", country: "Germany", online: false);
        var options = Options();
        options.UsOnly = false;

        Assert.Single(ConfsTechSource.BuildCandidates([foreign], Now, options));
    }

    // --- Ordering ------------------------------------------------------------

    [Fact]
    public void Surfaces_midwest_events_before_others()
    {
        var coast = Entry(name: "Coastal Conf 2026", url: "https://coastal/2026",
            start: "2026-08-01", city: "Seattle, WA", country: "U.S.A.");
        var midwest = Entry(name: "Driftless AI Days 2026", url: "https://driftless/2026",
            start: "2026-11-01", city: "Madison, WI", country: "U.S.A.");

        var ordered = ConfsTechSource.BuildCandidates([coast, midwest], Now, Options());

        Assert.Equal(2, ordered.Count);
        Assert.Equal("Driftless AI Days 2026", ordered[0].Extracted!.EventName); // Midwest leads despite later date
    }

    [Fact]
    public void Respects_max_events_per_run()
    {
        var many = Enumerable.Range(0, 5)
            .Select(i => Entry(name: $"Conf {i}", url: $"https://c/{i}", city: "Austin, TX"))
            .ToArray();
        var options = Options();
        options.MaxEventsPerRun = 2;

        Assert.Equal(2, ConfsTechSource.BuildCandidates(many, Now, options).Count);
    }
}
