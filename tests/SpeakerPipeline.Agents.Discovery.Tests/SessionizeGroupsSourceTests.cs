using System.Net;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class SessionizeGroupsSourceTests
{
    private static readonly DateTimeOffset Today = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Follows_only_public_open_group_links_and_keeps_directory_separate()
    {
        var html = Card("/sample", "Illinois developer circle") + Card("/sample", "Illinois duplicate")
            + Card("/login", "Illinois sign-in") + Card("//untrusted.example/group", "Illinois spoof")
            + Card("/closed", "Illinois old group", "CFP closed") + Card("/watched", "Illinois known group")
            + Card("/unrelated", "Local art club", type: "In-person");
        var handler = new Handler(uri => Html(uri.AbsolutePath == "/user-groups/" ? html : "<main>Organizer page</main>"));
        var diagnostics = new DiscoveryDiagnostics();
        var source = Source(handler, diagnostics, watch: [new WatchTarget { Url = "https://sessionize.com/watched" }]);
        var row = Assert.Single(await source.FetchAsync());
        Assert.Equal("https://sessionize.com/sample", row.Url);
        Assert.Equal("Illinois developer circle", row.GroupName);
        Assert.Equal(SessionizeGroupsSource.DirectoryUrl, row.ListingUrl);
        Assert.Equal("Organizer page", row.Page?.Content);
        Assert.Equal(SourceSeenOn.Sessionize, row.Source);
        Assert.Equal(2, handler.Requested.Count);
        Assert.Empty(diagnostics.Snapshot());
    }

    [Fact]
    public async Task Bounds_page_and_detail_work_and_preserves_results_when_one_detail_fails()
    {
        var html = "<strong>1&ndash;30 </strong> of <strong>380</strong>" +
            string.Concat(Enumerable.Range(0, 30).Select(i => Card($"/group-{i}", $"Virtual software group {i}")));
        var counter = 0;
        var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath == "/user-groups/") return Html(html);
            return ++counter == 1 ? new(HttpStatusCode.ServiceUnavailable) : Html("<main>Real CFP</main>");
        });
        var diagnostics = new DiscoveryDiagnostics();
        var rows = await Source(handler, diagnostics, limit: 3).FetchAsync();
        Assert.Equal(2, rows.Count);
        Assert.InRange(handler.Requested.Count(u => u.AbsolutePath == "/user-groups/"), 1, 3);
        Assert.Equal(3, handler.Requested.Count(u => u.AbsolutePath != "/user-groups/"));
        Assert.Equal("http_503", Assert.Single(diagnostics.Snapshot()).Code);
        Assert.Equal(27, diagnostics.ShortlistSkips["sessionize-groups"]);
    }

    [Fact]
    public async Task Rejects_redirect_to_account_route_before_requesting_it()
    {
        var handler = new Handler(uri => uri.AbsolutePath == "/user-groups/" ? Html(Card("/group", "Ohio developers")) :
            new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://sessionize.com/login") } });
        var diagnostics = new DiscoveryDiagnostics();
        Assert.Empty(await Source(handler, diagnostics).FetchAsync());
        Assert.DoesNotContain(handler.Requested, u => u.AbsolutePath == "/login");
        Assert.Equal("fetch_failed", Assert.Single(diagnostics.Snapshot()).Code);
    }

    [Fact]
    public async Task Reports_invalid_directory_and_disabled_source_performs_no_reads()
    {
        var handler = new Handler(_ => Html("<main>Directory has moved</main>"));
        var diagnostics = new DiscoveryDiagnostics();
        Assert.Empty(await Source(handler, diagnostics, enabled: false).FetchAsync());
        Assert.Empty(handler.Requested);
        Assert.Empty(await Source(handler, diagnostics).FetchAsync());
        Assert.Equal("invalid_directory", Assert.Single(diagnostics.Snapshot()).Code);
    }

    [Fact]
    public async Task Daily_window_rotates_across_all_result_pages()
    {
        var handler = new Handler(uri => Html(uri.AbsolutePath == "/user-groups/" ?
            "<strong>1&ndash;30 </strong> of <strong>310</strong>" + Card("/group", "Ohio developers") : "<main>CFP</main>"));
        for (var i = 0; i < 6; i++)
            await Source(handler, new DiscoveryDiagnostics(), now: Today.AddDays(i)).FetchAsync();
        Assert.Equal(11, handler.Requested.Where(u => u.AbsolutePath == "/user-groups/").Distinct().Count());
    }

    [Fact]
    public void Keeps_tentative_meetings_separate_from_the_series_cutoff()
    {
        var page = new SourcePage("https://sessionize.com/sample", SourceSeenOn.Sessionize,
            "planned future dates 20 Nov 2026, 16 Dec 2026, 14 Jan 2027 location Virtual. " +
            "Call closes 30 Oct 2027. The dates are tentative.");
        Assert.Equal(new CfpSeriesSchedule(new DateOnly(2026, 12, 16), true), SessionizeGroupsSource.DescribeSchedule(page, Today));
        Assert.Equal(new CfpSeriesSchedule(new DateOnly(2027, 1, 14), true), SessionizeGroupsSource.DescribeSchedule(page, Today.AddDays(15)));
        Assert.Equal(new CfpSeriesSchedule(null, true), SessionizeGroupsSource.DescribeSchedule(page, Today.AddYears(1)));
        Assert.Null(SessionizeGroupsSource.DescribeSchedule(page with { Content = "CFP closes 14 Jan 2027." }, Today));
    }

    private static SessionizeGroupsSource Source(Handler handler, DiscoveryDiagnostics diagnostics, int limit = 25,
        bool enabled = true, List<WatchTarget>? watch = null, DateTimeOffset? now = null) =>
        new(new HttpClient(handler), Options.Create(new SessionizeGroupsOptions { Enabled = enabled }),
            Options.Create(new DiscoveryOptions { MaxTargetsPerRun = limit, Watchlist = watch ?? [] }),
            new Clock(now ?? Today), diagnostics);

    private static string Card(string href, string title, string status = "CFP open", string type = "Virtual") =>
        $"""<h3 class="c-entry__title"><a href="{href}">{title}</a></h3><span>{type}</span><a href="{href}" class="c-entry__meta-value">{status}</a>""";

    private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }
}
