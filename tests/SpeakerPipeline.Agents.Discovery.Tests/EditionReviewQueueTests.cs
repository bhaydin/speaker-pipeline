using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class EditionReviewQueueTests
{
    private const string Url = "https://example.test/events";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-01-01T12:00Z");

    [Fact]
    public async Task Pending_pages_skip_extraction_and_dismissal_persists_until_another_edition()
    {
        var store = new Store();
        var queue = new EditionReviewQueue(store, Now);
        var candidate = new DiscoveryCandidate { Url = Url + "?utm_source=test", Source = default,
            Page = new(Url, default, "same content") };
        var fact = new ExtractedEvent { EventName = "Example", EventStartDate = Now };
        await queue.ObserveAsync(candidate, fact, [], null, default);
        var next = new EditionReviewQueue(store, Now.AddDays(1));
        await next.LoadAsync(default);
        Assert.True(await next.AlreadyReviewedAsync(candidate with { Url = Url }, default));
        Assert.Equal(1, next.Pending);
        var entry = EditionReview.Read(store.Row!);
        Assert.Equal(2, entry.Seen);
        Assert.Equal(Now, entry.FirstSeenUtc);
        await store.SaveAsync((entry with { Resolution = "Dismiss" }).Document(Now), store.Row!.Version);
        await next.LoadAsync(default);
        var changed = candidate with { Page = new(Url, default, "revised footer") };
        Assert.False(await next.AlreadyReviewedAsync(changed, default));
        Assert.True(next.IsSuppressed(changed, fact));
        Assert.False(next.IsSuppressed(changed, fact with { EventStartDate = Now.AddYears(1) }));
        await next.ObserveAsync(candidate, fact, [], null, default);
        Assert.Equal(0, next.Pending);
        await next.ObserveAsync(candidate, fact with { EventStartDate = Now.AddYears(1) }, [], null, default);
        Assert.Equal(1, next.Pending);
    }

    [Theory]
    [InlineData("Attach", true)]
    [InlineData("Create", true)]
    [InlineData("Dismiss", false)]
    [InlineData(null, false)]
    public async Task Changed_standing_route_is_reconsidered_after_review(string? resolution, bool reopen)
    {
        var store = new Store();
        var queue = new EditionReviewQueue(store, Now);
        var fact = new ExtractedEvent { EventName = "Alder", EventUrl = Url };
        var application = DiscoveryCandidate.ForExtracted(Url, SourceSeenOn.Direct, fact) with
        {
            Standing = new(OpportunityKind.IndustryConference, EngagementRoute.StandingApplication, 30)
        };
        var proposal = application.Standing.Reconcile(null, fact, "review", Now, "discovery").Upsert!;
        EventRecord[] matches = [proposal with { Slug = "alder" }, proposal with { Slug = "alder-other" }];
        await queue.ObserveAsync(application, fact, matches, proposal, default);
        var changed = application with { Standing = new(OpportunityKind.IndustryConference, EngagementRoute.SponsorOnly, 30) };
        Assert.False(await queue.AlreadyReviewedAsync(changed, default));
        var review = EditionReview.Read(store.Row!);
        await store.SaveAsync((review with { Resolution = resolution, Command = "owner-choice",
            Target = reopen ? "alder" : null }).Document(Now), store.Row!.Version);
        var resolved = store.Row;
        await queue.LoadAsync(default);
        Assert.True(await queue.AlreadyReviewedAsync(application, default));
        await queue.ObserveAsync(application, fact, matches, proposal, default);
        Assert.Equal(resolved, store.Row);
        Assert.False(await queue.AlreadyReviewedAsync(changed, default));
        Assert.Equal(!reopen, queue.IsSuppressed(changed, fact));
        var updated = changed.Standing.Reconcile(null, fact, "review", Now.AddDays(30), "discovery").Upsert;
        await queue.ObserveAsync(changed, fact, matches, updated, default);
        if (!reopen)
        {
            Assert.Equal(resolved, store.Row);
            return;
        }
        Assert.Equal(1, queue.Pending);
        var pending = EditionReview.Read(store.Row!);
        Assert.Equal(EngagementRoute.SponsorOnly, pending.Proposed!.Route);
        Assert.Equal(["alder", "alder-other"], pending.Matches);
        Assert.Null(pending.Command);
        Assert.Null(pending.Target);
        Assert.True(await queue.AlreadyReviewedAsync(changed, default));
    }

    [Fact]
    public void Shared_organizer_requires_overlapping_dates()
    {
        var candidate = new ExtractedEvent { EventName = "Second", EventUrl = Url, EventStartDate = Now };
        var first = new EventRecord { Name = "First", Slug = "first", Category = EventCategory.Monitor,
            Priority = Priority.Low, EventType = EventType.Conference, EventUrl = Url + "/another", EventDateStart = Now };
        Assert.Single(EditionReviewQueue.Overlaps(candidate, [first]));
        Assert.Empty(EditionReviewQueue.Overlaps(candidate, [first with { EventDateStart = Now.AddMonths(1) }]));
    }

    internal sealed class Store : IOperationsApiClient
    {
        public VersionedOperation? Row;
        public Task<VersionedOperation?> GetAsync(string kind, string id, CancellationToken ct = default) => Task.FromResult(Row);
        public Task<VersionedOperation?> SaveAsync(OperationDocument doc, string? expectedVersion = null, CancellationToken ct = default)
        {
            Assert.Equal(Row?.Version, expectedVersion);
            Row = new(doc, Guid.NewGuid().ToString());
            return Task.FromResult<VersionedOperation?>(Row);
        }
        public Task<IReadOnlyList<VersionedOperation>> ListAsync(string kind, DateTimeOffset since, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VersionedOperation>>(Row is null ? [] : [Row]);
    }
}
