using System.Net;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class EditionIntakeTests
{
    private static readonly DateTimeOffset Now = new(2028, 1, 5, 12, 0, 0, TimeSpan.Zero);
    private const string Url = "https://example.test/summit/cfp";
    private static EventRecord Edition => new()
    {
        Name = "Pine Summit", Slug = "keep-this-historical-key", CfpUrl = Url, EventDateStart = Now.AddMonths(5),
        EventType = EventType.Conference, Category = EventCategory.Monitor, Priority = Priority.NA,
    };

    [Fact]
    public void Reused_url_creates_next_edition_and_preserves_the_old_slug_on_retry()
    {
        var prior = Edition;
        var candidate = new EditionCandidate("Pine Summit", prior.EventDateStart!.Value.AddYears(1), CfpUrl: Url);
        var result = EditionResolver.Resolve(candidate, [prior]);
        Assert.Equal(EditionMatchKind.New, result.Kind);
        Assert.Equal("pine-summit-2029", result.Slug);
        var next = prior with { Slug = result.Slug!, EventDateStart = candidate.StartDate };
        var retry = EditionResolver.Resolve(candidate, [prior, next]);
        Assert.Equal(EditionMatchKind.Matched, retry.Kind);
        Assert.Equal(next.Slug, retry.Slug);
        var old = EditionResolver.Resolve(candidate with { StartDate = prior.EventDateStart }, [next, prior]);
        Assert.Equal(prior.Slug, old.Slug);
    }

    [Fact]
    public void Exact_match_preserves_the_existing_slug_and_ambiguity_never_auto_selects()
    {
        var row = Edition;
        var alias = new EditionCandidate("PS 2028", row.EventDateStart, SourceUrl: Url + "?utm_source=test#sessions");
        Assert.Equal(row.Slug, EditionResolver.Resolve(alias, [row]).Slug);
        var second = row with { Slug = "other-record" };
        var ambiguous = EditionResolver.Resolve(alias, [second, row]);
        Assert.Equal(EditionMatchKind.NeedsReview, ambiguous.Kind);
        Assert.Equal(2, ambiguous.Candidates.Count);
        Assert.Null(ambiguous.Slug);
        Assert.Equal(EditionMatchKind.NeedsReview,
            EditionResolver.Resolve(alias with { Name = "PS", StartDate = null }, [row]).Kind);
        Assert.Equal(EditionMatchKind.NeedsReview,
            EditionResolver.Resolve(alias with { Name = "PS 2031" }, [row]).Kind);
    }

    [Fact]
    public void Verified_alias_is_reused_without_a_url_and_query_identity_is_preserved()
    {
        var row = Edition with { EditionNameAliases = ["Pine Systems Summit"] };
        Assert.Equal(row.Slug, EditionResolver.Resolve(new("Pine Systems Summit 2028"), [row]).Slug);
        Assert.True(EditionResolver.SameSeries(row, Edition with { Name = "Pine Systems Summit 2030" }));
        Assert.NotEqual(EditionResolver.PageKey(Url + "?id=1"), EditionResolver.PageKey(Url + "?id=2"));
    }

    [Fact]
    public void Only_observed_official_open_status_qualifies_and_reverification_retains_precision()
    {
        var extracted = new ExtractedEvent
        {
            EventName = "Pine Summit", CfpStatus = CfpStatus.Open, EventUrl = Url, IsOrganizerPage = true,
            CfpEvidenceText = "Accepting proposals", DeadlineText = "January 15", DeadlinePrecision = CfpDeadlinePrecision.DateOnly,
            CfpDeadline = Now.AddDays(10),
        };
        var page = new SourcePage(Url, SourceSeenOn.Manual, "Accepting proposals until January 15");
        var (added, _, _) = DiscoveryAgent.Reconcile(null, extracted, "pine-summit", SourceSeenOn.Manual, Now, "discovery", page: page);
        Assert.True(CfpAvailability.IsConfirmedOpen(added!, Now));
        Assert.False(CfpAvailability.IsConfirmedOpen(added!, Now.AddDays(8)));
        var (refreshed, _, _) = DiscoveryAgent.Reconcile(added, extracted, "pine-summit", SourceSeenOn.Manual, Now.AddDays(8), "discovery", page: page);
        Assert.True(CfpAvailability.IsConfirmedOpen(refreshed!, Now.AddDays(8)));
        Assert.False(CfpAvailability.IsConfirmedOpen(refreshed!, Now.AddDays(10).AddHours(-1)));
        Assert.Equal(CfpDeadlinePrecision.DateOnly, refreshed!.CfpEvidence!.DeadlinePrecision);
        var rerun = DiscoveryAgent.Reconcile(refreshed, extracted, "pine-summit", SourceSeenOn.Manual, Now.AddDays(8), "discovery", page: page);
        Assert.Null(rerun.Upsert);
        var unsubstantiated = DiscoveryAgent.Reconcile(null, extracted, "pine", SourceSeenOn.Manual, Now, "discovery",
            page: page with { Content = "No call details here" });
        Assert.False(CfpAvailability.IsConfirmedOpen(unsubstantiated.Upsert!, Now));
        var (different, _, _) = DiscoveryAgent.Reconcile(added, extracted with { CfpStatus = CfpStatus.Closed },
            "pine-summit", SourceSeenOn.ConfsTech, Now.AddDays(1), "discovery");
        Assert.Equal(CfpStatus.RevalidateLive, different!.CfpStatus);
        Assert.Equal(Url, different.CfpEvidence!.SourceUrl);
        Assert.False(CfpAvailability.IsConfirmedOpen(different, Now.AddDays(1)));
        var secondOfficial = page with { Url = "https://example.test/alternate" };
        var conflict = DiscoveryAgent.Reconcile(added, extracted with { CfpDeadline = Now.AddDays(3) }, "pine-summit",
            SourceSeenOn.Direct, Now.AddDays(1), "discovery", page: secondOfficial).Upsert;
        Assert.Equal(CfpStatus.RevalidateLive, conflict!.CfpStatus);
        Assert.Equal(Url, conflict.CfpEvidence!.Conflict!.SourceUrl);
        Assert.False(CfpAvailability.IsConfirmedOpen(conflict, Now.AddDays(1)));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("::ffff:192.168.1.10", false)]
    [InlineData("fd01::1", false)]
    [InlineData("2002::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Connects_only_to_public_destinations(string address, bool expected) =>
        Assert.Equal(expected, PublicEventPage.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public async Task Validates_every_redirect_before_network_access_and_caps_the_body()
    {
        var calls = 0;
        using var redirect = new HttpClient(new Stub(_ =>
        {
            calls++;
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://127.0.0.1/") } };
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => PublicEventPage.FetchAsync(redirect, new(Url), default));
        Assert.Equal(1, calls);
        using var large = new HttpClient(new Stub(_ => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[PublicEventPage.MaxBytes + 1]),
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => PublicEventPage.FetchAsync(large, new(Url), default));
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(reply(request));
    }
}
