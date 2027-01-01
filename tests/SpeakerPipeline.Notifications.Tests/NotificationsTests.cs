using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SpeakerPipeline.Core;
using SpeakerPipeline.Notifications;

namespace SpeakerPipeline.Notifications.Tests;

public class NotificationsTests
{
    // --- DiscoveryDigest -----------------------------------------------------

    [Fact]
    public void DiscoveryDigest_empty_returns_nothing_new_heartbeat()
    {
        var n = DiscoveryDigest.Build([]);

        Assert.Contains("nothing new", n.Subject);
        Assert.Contains("No new or changed events", n.HtmlBody);
    }

    [Fact]
    public void DiscoveryDigest_summarizes_new_and_updated()
    {
        var items = new[]
        {
            new DigestItem("Northwoods Tech Summit 2027", IsNew: true, "new"),
            new DigestItem("Great Lakes Cloud Conf 2027", IsNew: true, "new"),
            new DigestItem("Driftless AI Days 2027", IsNew: false, "CfpStatus Open->Closed"),
        };

        var n = DiscoveryDigest.Build(items);

        Assert.NotNull(n);
        Assert.Equal("Speaker pipeline — discovery: 2 new, 1 updated", n!.Subject);
        Assert.Contains("Northwoods Tech Summit 2027", n.HtmlBody);
        Assert.Contains("Driftless AI Days 2027", n.HtmlBody);
        Assert.Equal(NotificationUrgency.Digest, n.Urgency);
    }

    [Fact]
    public void DiscoveryDigest_html_encodes_titles()
    {
        var n = DiscoveryDigest.Build([new DigestItem("Dev & Ops <Summit>", IsNew: true, "new")]);
        Assert.Contains("Dev &amp; Ops &lt;Summit&gt;", n!.HtmlBody);
        Assert.DoesNotContain("<Summit>", n.HtmlBody);
    }

    [Fact]
    public void DiscoveryDigest_lists_quarantine_and_counts_it_in_subject()
    {
        var quarantined = new[] { new DigestItem("Maybe Conf 2027", IsNew: true, "quarantined (confidence 3 < floor 4)") };

        var n = DiscoveryDigest.Build([], quarantined);

        Assert.Contains("1 to review", n.Subject);
        Assert.Contains("Quarantine (1)", n.HtmlBody);
        Assert.Contains("Maybe Conf 2027", n.HtmlBody);
    }

    [Fact]
    public void DiscoveryDigest_renders_funnel_and_spend()
    {
        var funnel = new DiscoveryFunnelView(
            Targets: 40, Extracted: 30, PassedFloor: 25, New: 5, Updated: 2, Quarantined: 3,
            Dropped: new Dictionary<string, int> { ["unchanged"] = 18, ["low_confidence"] = 2 },
            CandidatesBySource: new Dictionary<string, int> { ["ConfsTech"] = 35, ["Sessionize"] = 5 },
            InputTokens: 12_000, OutputTokens: 3_000, SearchQueries: 7)
            { ShortlistSkips = new Dictionary<string, int> { ["calling-all-papers"] = 8 } };

        var n = DiscoveryDigest.Build([new DigestItem("X", true, "new")], [], funnel);

        Assert.Contains("40 candidates", n.HtmlBody);
        Assert.Contains("Skipped by source shortlist limits", n.HtmlBody);
        Assert.Contains("calling-all-papers: 8", n.HtmlBody);
        Assert.Contains("Funnel", n.HtmlBody);
        Assert.Contains("unchanged: 18", n.HtmlBody);
        Assert.Contains("ConfsTech: 35", n.HtmlBody);
        Assert.Contains("15,000 tokens", n.HtmlBody);   // 12k in + 3k out
        Assert.Contains("7 search queries", n.HtmlBody);
    }

    // --- UrgentDeadlineNotice ------------------------------------------------

    [Fact]
    public void UrgentDeadline_is_urgent_and_dedupe_keyed_per_event_and_date()
    {
        var deadline = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);

        var n = UrgentDeadlineNotice.Build("great-lakes-cloud-conf", "Great Lakes Cloud Conf", deadline, daysRemaining: 5);

        Assert.Equal(NotificationUrgency.Urgent, n.Urgency);
        Assert.Equal("deadline-great-lakes-cloud-conf-2027-03-01", n.DedupeKey);
        Assert.Equal("great-lakes-cloud-conf", n.EntityRef);
        Assert.Contains("closes in 5 days", n.Subject);
        Assert.Contains("Great Lakes Cloud Conf", n.Subject);
    }

    [Theory]
    [InlineData(0, "closes today")]
    [InlineData(1, "closes tomorrow")]
    [InlineData(3, "closes in 3 days")]
    public void UrgentDeadline_phrases_days_remaining(int days, string expected)
    {
        var n = UrgentDeadlineNotice.Build("x", "X Conf", new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero), days);
        Assert.Contains(expected, n.Subject);
    }

    // --- EmailLane payload ---------------------------------------------------

    [Fact]
    public void EmailLane_payload_carries_subject_html_body_and_recipient()
    {
        var n = new Notification { Subject = "Subj", HtmlBody = "<p>Hi</p>" };

        var recipient = "recipient@example.com";
        var json = EmailLane.BuildSendMailPayload(n, recipient);
        using var doc = JsonDocument.Parse(json);
        var message = doc.RootElement.GetProperty("message");

        Assert.Equal("Subj", message.GetProperty("subject").GetString());
        Assert.Equal("HTML", message.GetProperty("body").GetProperty("contentType").GetString());
        Assert.Equal("<p>Hi</p>", message.GetProperty("body").GetProperty("content").GetString());
        Assert.Equal(recipient,
            message.GetProperty("toRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString());
        Assert.True(doc.RootElement.GetProperty("saveToSentItems").GetBoolean());
    }

    // --- Notifier ------------------------------------------------------------

    private static Notification Sample(string? dedupe = null) =>
        new() { Subject = "s", HtmlBody = "<p>b</p>", DedupeKey = dedupe };

    [Fact]
    public async Task Notifier_sends_via_enabled_lane_and_logs()
    {
        var lane = new FakeLane();
        var api = new FakeApi();
        var notifier = new Notifier([lane], api, NullLogger<Notifier>.Instance);

        await notifier.NotifyAsync(Sample());

        Assert.Single(lane.Sent);
        Assert.Single(api.Log);
        Assert.Equal(NotificationChannel.Email, api.Log[0].Channel);
    }

    [Fact]
    public async Task Notifier_with_no_enabled_lanes_does_nothing()
    {
        var lane = new FakeLane(enabled: false);
        var api = new FakeApi();
        var notifier = new Notifier([lane], api, NullLogger<Notifier>.Instance);

        await notifier.NotifyAsync(Sample());

        Assert.Empty(lane.Sent);
        Assert.Empty(api.Log);
    }

    [Fact]
    public async Task Notifier_skips_when_dedupe_key_already_sent_this_period()
    {
        var lane = new FakeLane();
        var api = new FakeApi();
        var period = DateTimeOffset.UtcNow.ToString("yyyy-MM");
        api.Log.Add(new NotificationLogRecord
        {
            Period = period, NotificationId = "1", Channel = NotificationChannel.Email,
            Urgency = NotificationUrgency.Urgent, SentUtc = DateTimeOffset.UtcNow, DedupeKey = "cfp-x-closing",
        });
        var notifier = new Notifier([lane], api, NullLogger<Notifier>.Instance);

        await notifier.NotifyAsync(Sample(dedupe: "cfp-x-closing"));

        Assert.Empty(lane.Sent);       // not re-sent
        Assert.Single(api.Log);        // no new log entry
    }

    [Fact]
    public async Task Notifier_does_not_log_when_all_lanes_fail()
    {
        var lane = new FakeLane(throws: true);
        var api = new FakeApi();
        var notifier = new Notifier([lane], api, NullLogger<Notifier>.Instance);

        await notifier.NotifyAsync(Sample()); // must not throw

        Assert.Empty(api.Log); // nothing recorded, so a retry can happen next run
    }

    // --- fakes ---------------------------------------------------------------

    [Fact]
    public async Task Resuming_a_multipart_delivery_logs_once_after_the_remaining_part_succeeds()
    {
        var api = new FakeApi();
        var lane = new FakeLane(multipart: true);
        var operations = new MemoryOperations();
        var coordinator = new DeliveryCoordinator(operations, TimeProvider.System);
        var outbox = new NotificationOutbox(operations, coordinator, TimeProvider.System);
        var notifier = new Notifier([lane], api, NullLogger<Notifier>.Instance, coordinator, outbox);
        var message = Sample() with { DeliveryKey = "daily-score-fixture" };
        await outbox.DeliverAsync("daily-score-fixture:Email:0", lane, lane.Prepare(message)[0], default);
        Assert.Single(lane.Sent);
        await notifier.NotifyAsync(message);
        Assert.Single(api.Log);
        Assert.Equal(2, lane.Sent.Count);
        await notifier.NotifyAsync(message);
        Assert.Single(api.Log);
        Assert.Equal(2, lane.Sent.Count);
    }

    [Fact]
    public async Task Source_alert_survives_a_partial_outbox_failure_and_precedes_recovery_without_resending()
    {
        var api = new FakeApi();
        var lane = new FakeLane(multipart: true);
        var operations = new MemoryOperations();
        var coordinator = new DeliveryCoordinator(operations, TimeProvider.System);
        var notifier = new Notifier([lane], api, NullLogger<Notifier>.Instance, coordinator,
            new NotificationOutbox(operations, coordinator, TimeProvider.System));
        var reporter = new RunReporter(operations, notifier, TimeProvider.System);
        async Task<string> Run(bool success)
        {
            var run = await reporter.StartAsync("discovery", default);
            var metrics = new Dictionary<string, long> { ["scheduled discovery"] = 1, ["source WatchlistSource"] = 0,
                ["attempted reads watchlist"] = 1, ["successful reads watchlist"] = success ? 1 : 0 };
            await reporter.CompleteAsync(run, 0, 0, [], metrics: metrics);
            return run.Document.Id;
        }

        await Run(false);
        await Run(false);
        operations.RejectWrite = doc => doc.Kind == "outbox" && OperationState.Read<OutboxEntry>(new(doc, "test"))!.DeliveryKey.EndsWith(":1");
        var failure = await Run(false);
        Assert.Single(lane.Sent);
        var state = OperationState.Read<SourceHealth>(await operations.GetAsync("incidents", "source-watchlist"))!;
        Assert.Equal(failure, Assert.Single(state.Pending!).RunId);
        operations.RejectWrite = null;
        var recovery = await Run(true);
        await Run(true);
        Assert.Equal(4, lane.Sent.Count);
        Assert.All(lane.Sent.Take(2), n => Assert.Equal("source-source-watchlist-" + failure, n.DeliveryKey));
        Assert.All(lane.Sent.Skip(2), n => Assert.Equal("source-source-watchlist-" + recovery, n.DeliveryKey));
        Assert.Null(OperationState.Read<SourceHealth>(await operations.GetAsync("incidents", "source-watchlist"))!.Pending);
        Assert.Equal(4, (await operations.ListAsync("outbox", DateTimeOffset.UnixEpoch)).Count);
    }

    private sealed class FakeLane(bool enabled = true, bool throws = false, bool multipart = false) : INotificationLane
    {
        public IReadOnlyList<NotificationPart> Prepare(Notification notification) =>
            multipart ? [new("0", notification), new("1", notification)] : [new("0", notification)];
        public NotificationChannel Channel => NotificationChannel.Email;
        public bool IsEnabled => enabled;
        public List<Notification> Sent { get; } = [];

        public Task SendAsync(Notification notification, CancellationToken ct = default)
        {
            if (throws)
            {
                throw new InvalidOperationException("send failed");
            }
            Sent.Add(notification);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeApi : ISpeakerPipelineApiClient
    {
        public List<NotificationLogRecord> Log { get; } = [];

        public Task<IReadOnlyList<NotificationLogRecord>> GetNotificationsAsync(string period, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<NotificationLogRecord>>([.. Log.Where(l => l.Period == period)]);

        public Task<NotificationLogRecord> LogNotificationAsync(NotificationLogRecord record, CancellationToken ct = default)
        {
            Log.Add(record);
            return Task.FromResult(record);
        }

        // Unused by the Notifier — stubbed.
        public Task<IReadOnlyList<EventRecord>> GetEventsAsync(IReadOnlyList<EventCategory>? categories = null, TimeSpan? deadlineWindow = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EventRecord>>([]);
        public Task<EventRecord?> GetEventAsync(string slug, CancellationToken ct = default) => Task.FromResult<EventRecord?>(null);
        public Task<EventRecord> UpsertEventAsync(EventRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<IReadOnlyList<SubmissionRecord>> GetSubmissionsForEventAsync(string eventSlug, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SubmissionRecord>>([]);
        public Task<SubmissionRecord> UpsertSubmissionAsync(SubmissionRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<IReadOnlyList<TalkRecord>> GetTalksAsync(Lane? lane = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TalkRecord>>([]);
        public Task<TalkRecord?> GetTalkAsync(string slug, CancellationToken ct = default) => Task.FromResult<TalkRecord?>(null);
        public Task<TalkRecord> UpsertTalkAsync(TalkRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<IReadOnlyList<EventRecord>> GetScoringCandidatesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EventRecord>>([]);
        public Task PostScoringDecisionAsync(ScoringDecision decision, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PipelineContext> GetPipelineContextAsync(CancellationToken ct = default) => Task.FromResult(PipelineContext.Empty);
        public Task<IReadOnlyList<TopicRecord>> GetTopicsAsync(TopicStage? stage = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TopicRecord>>([]);
        public Task<TopicRecord?> GetTopicAsync(string topicId, CancellationToken ct = default) => Task.FromResult<TopicRecord?>(null);
        public Task<TopicRecord> UpsertTopicAsync(TopicRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<IReadOnlyList<BlackoutRecord>> GetBlackoutsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BlackoutRecord>>([]);
        public Task<BlackoutRecord> UpsertBlackoutAsync(BlackoutRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<EventRecord> ApplyPipelineActionAsync(string slug, PipelineActionRequest request, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
