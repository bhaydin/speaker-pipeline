using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class CommunityDaysSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Enumerates_open_directory_calls_and_preserves_source_authority(bool sse)
    {
        var server = new DirectoryHandler((_, _) => Page(false, Edition("a")), sse);
        var diagnostics = new DiscoveryDiagnostics();
        var candidate = Assert.Single(await Source(server, diagnostics).FetchAsync());
        var arguments = Assert.Single(server.Windows);
        Assert.Equal(("2026-12-04", "2027-12-31"), arguments);
        Assert.Equal(SourceSeenOn.CommunityDays, candidate.Source);
        Assert.Null(candidate.Page);
        Assert.Equal("https://www.communitydays.org/event/2027-02-20/example-a", candidate.Url);
        var facts = Assert.IsType<ExtractedEvent>(candidate.Extracted);
        Assert.Equal(EventFormat.Virtual, facts.Format);
        Assert.Equal(new DateTimeOffset(2027, 2, 20, 0, 0, 0, TimeSpan.Zero), facts.EventStartDate);
        Assert.Equal(new DateTimeOffset(2027, 1, 22, 3, 0, 0, TimeSpan.Zero), facts.CfpDeadline);
        Assert.Equal(CfpDeadlinePrecision.ZonedTime, facts.DeadlinePrecision);
        Assert.Equal("https://cfps.example.test/proposal?a=1", facts.CfpUrl);
        Assert.False(facts.IsOrganizerPage);
        var record = DiscoveryAgent.Reconcile(null, facts, "example", candidate.Source, Now, "test",
            sourceUrl: candidate.Url, listingUrl: candidate.ListingUrl).Upsert!;
        Assert.NotNull(record.CfpEvidence);
        Assert.False(record.CfpEvidence.IsOrganizerSource);
        Assert.Equal("2027-01-21T21:00 America/Chicago", record.CfpEvidence.DeadlineText);
        Assert.False(CfpAvailability.IsConfirmedOpen(record, Now));
        Assert.Empty(diagnostics.Snapshot());
    }

    [Fact]
    public async Task Splits_truncated_ranges_without_duplicate_candidates_and_flags_unfinished_windows()
    {
        var first = Edition("a");
        var second = Edition("b");
        var server = new DirectoryHandler((from, to) =>
            to == "2027-12-31" && from == "2026-12-04" ? Page(true, first) : Page(false, first, second));
        var diagnostics = new DiscoveryDiagnostics();
        var results = await Source(server, diagnostics, budget: 2).FetchAsync();
        Assert.Equal(2, results.Count);
        Assert.Equal(2, server.Windows.Count);
        Assert.NotEqual(server.Windows[0], server.Windows[1]);
        Assert.Equal("truncated", Assert.Single(diagnostics.Snapshot()).Code);
    }

    [Fact]
    public async Task Preserves_calendar_dates_and_leaves_unresolvable_times_unknown()
    {
        var dateOnly = Edition("date") with { speaker_call_end_date = "2027-01-21", timezone = null };
        var missing = Edition("missing") with { timezone = "Not/A_Zone", call_for_speakers_link = "http://127.0.0.1/private" };
        var ambiguous = Edition("ambiguous") with { speaker_call_end_date = "2027-11-07T01:30" };
        var elapsed = Edition("elapsed") with { speaker_call_end_date = "2026-12-04T16:00:00Z" };
        var spoofed = Edition("spoofed") with { slug = "//tracker.internal", website = "javascript:alert(1)" };
        var native = Edition("native") with { call_for_speakers_link = null, apply_through_community_days = true };
        var server = new DirectoryHandler((_, _) => Page(false, dateOnly, missing, ambiguous, elapsed, spoofed, native));
        var rows = (await Source(server, new()).FetchAsync()).ToDictionary(c => c.Extracted!.EventName);
        Assert.Equal(4, rows.Count);
        Assert.Equal(CfpDeadlinePrecision.DateOnly, rows["Example date"].Extracted!.DeadlinePrecision);
        Assert.Equal("2027-01-21", rows["Example date"].Extracted!.DeadlineText);
        Assert.Null(rows["Example missing"].Extracted!.CfpDeadline);
        Assert.Null(rows["Example missing"].Extracted!.CfpUrl);
        Assert.Null(rows["Example ambiguous"].Extracted!.CfpDeadline);
        Assert.Equal(rows["Example native"].Url, rows["Example native"].Extracted!.CfpUrl);
    }

    [Fact]
    public async Task Failed_child_keeps_previous_results_and_only_records_stable_code()
    {
        var server = new DirectoryHandler((from, to) => from == "2026-12-04" && to == "2027-12-31"
            ? Page(true, Edition("a")) : throw new HttpRequestException("sensitive-provider-text", null, HttpStatusCode.TooManyRequests));
        var diagnostics = new DiscoveryDiagnostics();
        Assert.Single(await Source(server, diagnostics).FetchAsync());
        var issue = Assert.Single(diagnostics.Snapshot());
        Assert.Equal("http_429", issue.Code);
        Assert.Equal("community-days", issue.Source);
    }

    [Fact]
    public async Task Malformed_results_are_reported_and_disabled_source_never_connects()
    {
        var diagnostics = new DiscoveryDiagnostics();
        var server = new DirectoryHandler((_, _) => new { events = "wrong shape", more = false });
        Assert.Empty(await Source(server, diagnostics, enabled: false).FetchAsync());
        Assert.Equal(0, server.RequestCount);
        Assert.Empty(await Source(server, diagnostics).FetchAsync());
        Assert.Equal("invalid_payload", Assert.Single(diagnostics.Snapshot()).Code);
    }

    private static CommunityDaysSource Source(DirectoryHandler server, DiscoveryDiagnostics diagnostics, int budget = 6, bool enabled = true) =>
        new(new HttpClient(server), Options.Create(new CommunityDaysOptions { Enabled = enabled, MaxQueriesPerRun = budget }),
            new FixedTime(), diagnostics);

    private sealed class FixedTime : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private sealed record Row(string title, string slug, string start_date, string end_date, string event_type,
        string? website, string? call_for_speakers_link, string? speaker_call_end_date, string? timezone, bool apply_through_community_days);
    private static Row Edition(string id) => new($"Example {id}", $"2027-02-20/example-{id}", "2027-02-20T20:00", "2027-02-20T22:00",
        "online", "https://example.test/event", "https://cfps.example.test/proposal?a=1", "2027-01-21T21:00", "America/Chicago", false);
    private static object Page(bool more, params Row[] rows) => new { events = rows, more };

    private sealed class DirectoryHandler(Func<string, string, object> respond, bool sse = true) : HttpMessageHandler
    {
        public List<(string From, string To)> Windows { get; } = [];
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            Assert.Equal("https://mcp.communitydays.org/runtime/webhooks/mcp", request.RequestUri?.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var rpc = body.RootElement;
            var method = rpc.GetProperty("method").GetString();
            if (method == "initialize")
            {
                var initialized = Response(rpc, new { protocolVersion = "2025-03-26" });
                initialized.Headers.Add("Mcp-Session-Id", "synthetic-session");
                return initialized;
            }
            Assert.Equal("synthetic-session", Assert.Single(request.Headers.GetValues("Mcp-Session-Id")));
            Assert.Equal("2025-03-26", Assert.Single(request.Headers.GetValues("MCP-Protocol-Version")));
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            Assert.Equal("tools/call", method);
            var tool = rpc.GetProperty("params");
            Assert.Equal("list_events", tool.GetProperty("name").GetString());
            var args = tool.GetProperty("arguments");
            Assert.Equal("true", args.GetProperty("call_for_speakers").GetString());
            Assert.Equal("community_days", args.GetProperty("source").GetString());
            Assert.Equal("range", args.GetProperty("when").GetString());
            Assert.Equal("50", args.GetProperty("limit").GetString());
            var from = args.GetProperty("from").GetString()!;
            var to = args.GetProperty("to").GetString()!;
            Windows.Add((from, to));
            return Response(rpc, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(respond(from, to)) } } });
        }

        private HttpResponseMessage Response(JsonElement rpc, object result)
        {
            var envelope = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = rpc.GetProperty("id").GetInt32(), result });
            return new(HttpStatusCode.OK)
            {
                Content = sse ? new StringContent($"event: message\ndata: {envelope}\n\n", Encoding.UTF8, "text/event-stream")
                    : new StringContent(envelope, Encoding.UTF8, "application/json")
            };
        }
    }
}
