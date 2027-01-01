using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class CallingAllPapersSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }

    [Fact]
    public async Task Uses_one_directory_request_and_preserves_advisory_provenance_dates_and_edition_identity()
    {
        var baseline = Edition("example-cfp", "Example Azure Conference");
        var duplicate = baseline with { uri = baseline.uri + "?utm_source=other" };
        var later = baseline with { dateEventStart = "2027-03-02", dateEventEnd = "2027-03-03" };
        var server = new FeedHandler(() => Feed(baseline, duplicate, later));
        var diagnostics = new DiscoveryDiagnostics();
        var results = await Source(server, diagnostics).FetchAsync();
        Assert.Equal(1, server.Calls);
        Assert.Equal(2, results.Count);
        var candidate = results[0];
        Assert.Equal(SourceSeenOn.CallingAllPapers, candidate.Source);
        Assert.Null(candidate.Page);
        Assert.Equal("https://sessionize.com/example-cfp", candidate.Url);
        Assert.Equal("https://api.callingallpapers.com/v1/cfp/0123456789012345678901234567890123456789", candidate.ListingUrl);
        var facts = candidate.Extracted!;
        Assert.Equal("https://organizer.example.test/conference", facts.EventUrl);
        Assert.Equal(new DateTimeOffset(2027, 2, 20, 0, 0, 0, TimeSpan.Zero), facts.EventStartDate);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 5, 59, 0, TimeSpan.Zero), facts.CfpDeadline);
        Assert.Equal(CfpDeadlinePrecision.ZonedTime, facts.DeadlinePrecision);
        var record = DiscoveryAgent.Reconcile(null, facts, "example", candidate.Source, Now, "test",
            sourceUrl: candidate.Url, listingUrl: candidate.ListingUrl).Upsert!;
        Assert.False(CfpAvailability.IsConfirmedOpen(record, Now));
        Assert.Equal(candidate.ListingUrl, record.CfpEvidence!.SourceUrl);
        Assert.Empty(diagnostics.Snapshot());
    }

    [Fact]
    public async Task Confs_tech_generated_timestamps_keep_only_the_upstream_calendar_date()
    {
        var dateOnly = Edition("community-cfp", "Community AI") with
        {
            sources = ["confs.tech"], dateCfpEnd = "2026-12-04T00:00:00+09:00",
            eventUri = "http://127.0.0.1/private", _rel = new("//different.example.test/link")
        };
        var result = Assert.Single(await Source(new(() => Feed(dateOnly)), new()).FetchAsync());
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero), result.Extracted!.CfpDeadline);
        Assert.Equal(CfpDeadlinePrecision.DateOnly, result.Extracted.DeadlinePrecision);
        Assert.Equal("2026-12-04", result.Extracted.DeadlineText);
        Assert.Equal(result.Url, result.Extracted.EventUrl);
        Assert.Equal("https://api.callingallpapers.com/v1/cfp", result.ListingUrl);
    }

    [Fact]
    public async Task Bounded_selection_favors_relevance_then_breaks_ties_by_geography_without_degrading_source_health()
    {
        var overseas = Edition("topic-only", "Azure Conference");
        var nearby = Edition("nearby", "Software Showcase") with { location = "Example, WI, US" };
        var remote = Edition("remote-topic", "Platform Conference") with { tags = ["observability"], location = "Online" };
        var unrelated = Edition("other", "Platform Conference");
        var server = new FeedHandler(() => Feed(overseas, nearby, remote, unrelated));
        var diagnostics = new DiscoveryDiagnostics();
        var results = await Source(server, diagnostics, limit: 2).FetchAsync();
        Assert.Collection(results, first => Assert.Equal(remote.uri, first.Url), second => Assert.Equal(overseas.uri, second.Url));
        Assert.Empty(diagnostics.Snapshot());
        Assert.Equal(1, diagnostics.ShortlistSkips["calling-all-papers"]);
    }

    [Fact]
    public async Task Distinct_whole_topics_precede_earlier_weaker_matches_and_ignore_substrings()
    {
        var strong = Edition("strong", "AI Engineering") with { tags = ["Azure", "Copilot"] };
        var repeated = Edition("repeated", "Azure Azure") with { tags = ["Azure", "AZURE"], dateCfpEnd = "2026-12-05T21:00:00Z" };
        var single = Edition("single", "AI Summit");
        var unrelated = Edition("unrelated", "Chair Maintenance") with { tags = ["agentless", "fabrics"] };
        var server = new FeedHandler(() => Feed(single, unrelated, repeated, strong));
        var results = await Source(server, new(), limit: 3).FetchAsync();
        Assert.Equal([strong.uri, repeated.uri, single.uri], results.Select(c => c.Url));
    }

    [Fact]
    public async Task Reserves_one_in_five_for_imminent_us_calls_with_sparse_metadata()
    {
        var primary = Enumerable.Range(1, 6).Select(i => Edition($"topic-{i}", $"Example Azure {i}")).ToList();
        var imminent = Edition("regional", "Regional Gathering") with { location = "Example, California, United States" };
        var later = imminent with { uri = "https://sessionize.com/later", dateCfpEnd = "2027-01-27T03:00:00Z" };
        var irrelevant = imminent with { uri = "https://sessionize.com/cooking", tags = ["cooking"], dateCfpEnd = "2026-12-05T00:00:00Z" };
        var nonUs = imminent with { uri = "https://sessionize.com/overseas", location = "Example, France", dateCfpEnd = "2026-12-06T00:00:00Z" };
        var server = new FeedHandler(() => Feed([.. primary, imminent, later, irrelevant, nonUs]));
        var result = await Source(server, new(), limit: 5).FetchAsync();
        Assert.Equal(5, result.Count);
        Assert.All(result.Take(4), x => Assert.StartsWith("Example Azure", x.Extracted!.EventName));
        Assert.Equal(imminent.uri, result[4].Url);
    }

    [Fact]
    public async Task Unused_imminent_places_return_to_primary_selection()
    {
        var rows = Enumerable.Range(1, 6).Select(i => Edition($"topic-{i}", $"Example Azure {i}")).ToArray();
        Assert.Equal(5, (await Source(new(() => Feed(rows)), new(), limit: 5).FetchAsync()).Count);
    }

    [Fact]
    public async Task Valid_filtered_feed_records_a_successful_read_but_disabled_adapter_does_not()
    {
        var past = Edition("past", "Example AI") with { dateCfpEnd = "2026-12-04T17:00:00Z" };
        var diagnostics = new DiscoveryDiagnostics();
        var handler = new FeedHandler(() => Feed(past));
        Assert.Empty(await Source(handler, diagnostics).FetchAsync());
        Assert.Empty(diagnostics.Snapshot());
        Assert.Equal(1, diagnostics.SuccessfulReads["successful reads calling-all-papers"]);
        diagnostics.Reset();
        Assert.Empty(await Source(handler, diagnostics, enabled: false).FetchAsync());
        Assert.Empty(diagnostics.SuccessfulReads);
    }

    [Fact]
    public async Task Rejects_closed_unopened_past_unsafe_or_malformed_calls_and_preserves_valid_rows()
    {
        var valid = Edition("one", "Example AI");
        var badLink = valid with { uri = "file:///etc/passwd" };
        var pastCutoff = valid with { dateCfpEnd = "2026-12-04T17:00:00Z" };
        var notOpen = valid with { dateCfpStart = "2026-12-04T21:00:00Z" };
        var pastEvent = valid with { dateEventStart = "2026-10-01" };
        var badDate = valid with { dateEventStart = "2027-03-02Tbogus" };
        var nextNext = valid with { dateEventStart = "2028-01-01", dateEventEnd = "2028-01-02" };
        var server = new FeedHandler(() => Feed(badLink, pastCutoff, notOpen, pastEvent, badDate, nextNext, valid));
        var diagnostics = new DiscoveryDiagnostics();
        Assert.Single(await Source(server, diagnostics).FetchAsync());
        Assert.Equal(2, Assert.Single(diagnostics.Snapshot()).Count);
    }

    [Fact]
    public async Task Disabled_does_not_fetch_and_malformed_counts_and_failed_requests_are_diagnosed()
    {
        var server = new FeedHandler(() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { cfps = Array.Empty<Row>() }) });
        var diagnostics = new DiscoveryDiagnostics();
        Assert.Empty(await Source(server, diagnostics, enabled: false).FetchAsync());
        Assert.Equal(0, server.Calls);
        Assert.Empty(await Source(server, diagnostics).FetchAsync());
        Assert.Equal("invalid_payload", Assert.Single(diagnostics.Snapshot()).Code);
        diagnostics.Reset();
        Assert.Empty(await Source(new(() => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("private-response") }), diagnostics).FetchAsync());
        Assert.Equal("http_503", Assert.Single(diagnostics.Snapshot()).Code);
    }

    [Fact]
    public async Task Incomplete_directory_keeps_existing_results_and_oversized_response_is_bounded()
    {
        var one = Edition("example", "Example AI");
        var server = new FeedHandler(() => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { cfps = new[] { one }, meta = new { count = 3 } })
        });
        var diagnostics = new DiscoveryDiagnostics();
        Assert.Single(await Source(server, diagnostics).FetchAsync());
        Assert.Equal("truncated", Assert.Single(diagnostics.Snapshot()).Code);
        Assert.Empty(diagnostics.ShortlistSkips);
        diagnostics.Reset();
        var huge = new FeedHandler(() => new(HttpStatusCode.OK) { Content = new StringContent(new string('X', 1024 * 1024 + 1)) });
        Assert.Empty(await Source(huge, diagnostics).FetchAsync());
        Assert.Equal("fetch_failed", Assert.Single(diagnostics.Snapshot()).Code);
    }

    private sealed record Relation(string cfp_uri);
    private sealed record Row(string name, string uri, string eventUri, string dateCfpStart, string dateCfpEnd,
        string dateEventStart, string dateEventEnd, string location, string[] tags, string[] sources, Relation _rel);

    private static Row Edition(string slug, string name) => new(name, $"https://sessionize.com/{slug}", "https://organizer.example.test/conference",
        "2026-12-01T00:00:00-06:00", "2026-12-10T23:59:00-06:00", "2027-02-20T23:30:00-06:00", "2027-02-20T23:59:00-06:00",
        "Example, Spain", [], ["Sessionize"], new("v1/cfp/0123456789012345678901234567890123456789"));

    private static HttpResponseMessage Feed(params Row[] rows) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(new { cfps = rows, meta = new { count = rows.Length } }) };

    private static CallingAllPapersSource Source(FeedHandler handler, DiscoveryDiagnostics diagnostics, bool enabled = true, int limit = 25) =>
        new(new HttpClient(handler), Options.Create(new CallingAllPapersOptions { Enabled = enabled, MaxEventsPerRun = limit }), new Clock(), diagnostics);

    private sealed class FeedHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.callingallpapers.com/v1/cfp", request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Calls++;
            return Task.FromResult(respond());
        }
    }
}
