using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public partial class DiscoveryAgentTests
{
    private static StandingOpportunity Alder => new()
    {
        Name = "Alder Industry Forum", OrganizerUrl = "https://alder.example.test/speakers",
        Kind = OpportunityKind.IndustryConference, Route = EngagementRoute.StandingApplication, ReviewCadenceDays = 60,
    };

    [Fact]
    public async Task A_capped_batch_catches_up_across_days_without_advancing_owner_review_dates()
    {
        var due = DateOnly.FromDateTime(SeriesNow.UtcDateTime);
        var options = new DiscoveryOptions { MaxStandingChecksPerRun = 3 };
        var board = new List<EventRecord>();
        for (var i = 0; i < 4; i++)
        {
            var program = Alder;
            program.OrganizerUrl += "/" + i;
            options.StandingOpportunities.Add(program);
            board.Add(Event("alder-" + i, EventCategory.Monitor) with
            {
                Name = program.Name, EventUrl = program.OrganizerUrl, Route = program.Route, Kind = program.Kind,
                ReviewBy = due, ReviewCadenceDays = 60,
            });
        }
        using var http = new HttpClient(new SeriesHandler("Apply to speak year-round"));
        var source = new StandingOpportunitySource(http);
        async Task<string[]> Check(int day)
        {
            var now = SeriesNow.AddDays(day);
            var result = await source.FetchAsync(options, board, new HashSet<string>(), now, 10, new(), default);
            Assert.InRange(result.Attempts, 0, 3);
            foreach (var candidate in result.Candidates)
            {
                var current = board.Single(row => row.EventUrl == candidate.Url);
                Assert.Null(candidate.Standing!.Reconcile(current, candidate.Extracted!, current.Slug, now, "discovery").Upsert);
                Assert.Equal(due, current.ReviewBy);
            }
            return result.Candidates.Select(c => c.Url).ToArray();
        }
        Assert.Empty(await Check(-1));
        foreach (var day in new[] { 0, 60 })
        {
            var first = await Check(day);
            Assert.Equal(3, first.Length);
            var rest = Assert.Single(await Check(day + 1));
            Assert.DoesNotContain(rest, first);
            Assert.Empty(await Check(day + 2));
        }
    }

    [Fact]
    public async Task Standing_discovery_preserves_the_owner_review_date_and_changes_only_when_the_route_changes()
    {
        var api = new RecordingApiClient();
        var chat = new ExtractionChatClient();
        var clock = new ProgramClock();
        async Task<DiscoveryRunReport> Run(string content, bool shouldFetch)
        {
            var handler = new SeriesHandler(content);
            using var http = new HttpClient(handler);
            var options = new DiscoveryOptions { StandingOpportunities = [Alder, Alder] };
            var agent = new DiscoveryAgent(chat, api, [], Options.Create(options), Options.Create(new SearchOptions()),
                NullLogger<DiscoveryAgent>.Instance, timeProvider: clock, standing: new(http));
            var report = await agent.RunAsync();
            if (shouldFetch) Assert.Equal(["/robots.txt", "/speakers"], handler.Paths);
            else Assert.Empty(handler.Paths);
            return report;
        }

        const string page = "<main><p>Welcome!</p><a>Apply to speak</a> year-round</main>";
        var first = await Run(page, true);
        Assert.True(Assert.Single(first.Changed).IsNew);
        Assert.Equal(1, first.Funnel.CandidatesBySource["Standing"]);
        var initial = Assert.Single(api.UpsertedEvents);
        Assert.Equal(EngagementRoute.StandingApplication, initial.Route);
        Assert.Equal(OpportunityKind.IndustryConference, initial.Kind);
        Assert.Equal("Standing", initial.DiscoverySource);
        Assert.Equal(DateOnly.FromDateTime(clock.Now.UtcDateTime).AddDays(60), initial.ReviewBy);
        Assert.True(initial.HasValidRoute());
        Assert.Null(initial.CfpDeadline);
        Assert.Null(initial.CfpEvidence);
        Assert.Empty(TrackedCfpRechecks.Select([new() { Event = initial }], [], clock.Now, 2));

        clock.Now = clock.Now.AddDays(59);
        Assert.Empty((await Run(page, false)).Changed);
        clock.Now = clock.Now.AddDays(1);
        Assert.Empty((await Run(page, true)).Changed);
        Assert.Single(api.UpsertedEvents);
        clock.Now = clock.Now.AddDays(1);
        Assert.Empty((await Run(page, false)).Changed);
        clock.Now = clock.Now.AddDays(59);
        var updated = await Run("Speaking slots are sponsor-only.", true);
        Assert.False(Assert.Single(updated.Changed).IsNew);
        Assert.Equal(2, api.UpsertedEvents.Count);
        var last = api.UpsertedEvents.Last();
        Assert.Equal(initial.Slug, last.Slug);
        Assert.Equal(EngagementRoute.SponsorOnly, last.Route);
        Assert.Equal(initial.ReviewBy, last.ReviewBy);
        Assert.Equal(initial.DiscoveryFirstSeenUtc, last.DiscoveryFirstSeenUtc);
        Assert.False(CfpAvailability.IsConfirmedOpen(last, clock.Now));
        Assert.Equal(0, chat.Calls);
    }

    [Theory]
    [InlineData("Attach")]
    [InlineData("Create")]
    public async Task Changed_standing_terms_reopen_review_even_when_only_one_program_matches(string resolution)
    {
        var api = new RecordingApiClient();
        var store = new EditionReviewQueueTests.Store();
        var clock = new ProgramClock();
        async Task<DiscoveryRunReport> Run(string content)
        {
            using var http = new HttpClient(new SeriesHandler(content));
            var options = new DiscoveryOptions { StandingOpportunities = [Alder] };
            var agent = new DiscoveryAgent(new ExtractionChatClient(), api, [], Options.Create(options),
                Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance,
                timeProvider: clock, reviews: store, standing: new(http));
            return await agent.RunAsync();
        }

        await Run("Apply to speak year-round");
        var initial = Assert.Single(api.UpsertedEvents);
        var reviewed = new EditionReview(Alder.OrganizerUrl, "previous", Alder.Name, "Standing", null, null, null,
            [initial.Slug], initial, clock.Now, clock.Now, 1, Resolution: resolution, Actor: "owner",
            Command: "owner", Target: initial.Slug);
        await store.SaveAsync(reviewed.Document(clock.Now));
        clock.Now = clock.Now.AddDays(60);
        Assert.Empty((await Run("Speaking slots are sponsor-only.")).Changed);
        Assert.Single(api.UpsertedEvents);
        var pending = EditionReview.Read(store.Row!);
        Assert.Null(pending.Resolution);
        Assert.Null(pending.Command);
        Assert.Equal(EngagementRoute.SponsorOnly, pending.Proposed!.Route);
        Assert.Equal([initial.Slug], pending.Matches);
    }

    [Fact]
    public void Reclassification_only_initializes_a_missing_review_date()
    {
        var route = new StandingRoute(OpportunityKind.Workshop, EngagementRoute.OrganizerInquiry, 90);
        var fact = new ExtractedEvent { EventName = Alder.Name, EventUrl = Alder.OrganizerUrl };
        var current = Event("alder", EventCategory.Monitor) with
        {
            Kind = Alder.Kind, Route = Alder.Route, ReviewCadenceDays = Alder.ReviewCadenceDays, ReviewBy = new(2033, 1, 1)
        };
        var changed = route.Reconcile(current, fact, current.Slug, SeriesNow, "discovery").Upsert!;
        Assert.Equal(current.ReviewBy, changed.ReviewBy);
        Assert.Equal(route.Kind, changed.Kind);
        Assert.Equal(route.Cadence, changed.ReviewCadenceDays);
        var missing = route.Reconcile(changed with { ReviewBy = null }, fact, current.Slug, SeriesNow, "discovery").Upsert!;
        Assert.Equal(DateOnly.FromDateTime(SeriesNow.UtcDateTime).AddDays(route.Cadence), missing.ReviewBy);
    }

    [Fact]
    public async Task Standing_checks_respect_the_remaining_page_cap_and_organizer_suppressions()
    {
        var handler = new SeriesHandler("<script>Apply to speak</script><main>No opportunity currently offered.</main>");
        using var http = new HttpClient(handler);
        var source = new StandingOpportunitySource(http);
        var options = new DiscoveryOptions { StandingOpportunities = [Alder] };
        var existing = Event("alder", EventCategory.Monitor) with { EventUrl = Alder.OrganizerUrl };
        await source.FetchAsync(options, [], new HashSet<string>(), SeriesNow, 0, new(), default);
        await source.FetchAsync(options, [existing], new HashSet<string> { existing.Slug }, SeriesNow, 1, new(), default);
        await source.FetchAsync(options, [existing with { DoNotResurface = true }], new HashSet<string>(), SeriesNow, 1, new(), default);
        var attached = existing with
        {
            EventUrl = "https://alder.example.test/", EditionSourceUrls = [Alder.OrganizerUrl + "?utm_source=feed"],
            Route = Alder.Route, Kind = Alder.Kind, ReviewCadenceDays = 60,
        };
        await source.FetchAsync(options, [attached], new HashSet<string> { attached.Slug }, SeriesNow, 1, new(), default);
        await source.FetchAsync(options, [attached with { DoNotResurface = true }], new HashSet<string>(), SeriesNow, 1, new(), default);
        var later = attached with { ReviewBy = DateOnly.FromDateTime(SeriesNow.UtcDateTime).AddDays(5) };
        await source.FetchAsync(options, [later], new HashSet<string>(), SeriesNow, 1, new(), default);
        Assert.Empty(handler.Paths);
        var result = await source.FetchAsync(options, [], new HashSet<string>(), SeriesNow, 1, new(), default);
        Assert.Equal(1, result.Attempts);
        Assert.Empty(result.Candidates);
        Assert.Equal(["/robots.txt", "/speakers"], handler.Paths);
    }

    [Theory]
    [InlineData(EngagementRoute.OrganizerInquiry, "Contact the producer to suggest a guest.", true)]
    [InlineData(EngagementRoute.OrganizerInquiry, "Do not contact the producer.", false)]
    [InlineData(EngagementRoute.Invitation, "Appearances are by invitation only.", true)]
    [InlineData(EngagementRoute.StandingApplication, "Appearances are by invitation only.", false)]
    [InlineData(EngagementRoute.StandingApplication, "Speaker applications are closed. Slots reserved for sponsors.", false)]
    [InlineData(EngagementRoute.SponsorOnly, "Sponsor-only applications are paused.", false)]
    [InlineData(EngagementRoute.SponsorOnly, "Sponsor-only applications are open.", true)]
    public void Evidence_is_specific_to_the_organizer_route(EngagementRoute route, string copy, bool offered)
    {
        var target = Alder;
        target.Route = route;
        Assert.Equal(offered ? route : (EngagementRoute?)null, StandingOpportunitySource.VerifyRoute(target, copy));
    }

    private sealed class ProgramClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = SeriesNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
