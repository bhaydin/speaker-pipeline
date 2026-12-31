using SpeakerPipeline.Agents.Scoring;
using SpeakerPipeline.Core;
using SpeakerPipeline.Hosting.Functions.Functions;
using SpeakerPipeline.Notifications;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public sealed class DailyScoringTests
{
    [Theory]
    [InlineData("2027-01-04T06:00:00Z", false)]
    [InlineData("2027-01-05T06:00:00Z", true)]
    [InlineData("2027-01-03T23:00:00-07:00", false)]
    public void Monday_utc_owns_the_full_pass(string instant, bool daily)
        => Assert.Equal(daily, ScoringAgentTimerTrigger.IsDailyPass(DateTimeOffset.Parse(instant)));

    [Fact]
    public async Task Daily_only_sends_visible_new_or_changed_actions_and_weekly_keeps_snapshot()
    {
        var notifier = new Collector();
        var now = DateTimeOffset.UtcNow;
        var decision = new ScoringDecision { EventSlug = "fixture", Recommendation = Recommendation.Outreach,
            Rationale = "example", FitScore = 6, EffortScore = 4, ConfidenceScore = 7, InputFingerprint = "one" };
        var offer = new OpportunityRecord { Event = new() { Name = "Fixture", Slug = "fixture",
            Category = EventCategory.Monitor, EventType = EventType.Conference, Priority = Priority.Low },
            SystemVerdict = Recommendation.Outreach, LatestDecision = decision, LatestDecisionId = "id" };
        var fresh = new ScoredVerdict(decision, EventCategory.Monitor, VerdictChange.New);
        await ScoringNotification.SendSnapshotAsync(notifier, [offer], [], now, default, daily: true);
        await ScoringNotification.SendSnapshotAsync(notifier, [offer], [fresh with { Change = VerdictChange.Unchanged }], now, default, true);
        await ScoringNotification.SendSnapshotAsync(notifier, [offer with { SnoozedUntilUtc = now.AddDays(1) }], [fresh], now, default, true);
        Assert.Empty(notifier.Sent);
        await ScoringNotification.SendSnapshotAsync(notifier, [offer], [fresh], now, default, true);
        Assert.StartsWith("daily-score-", Assert.Single(notifier.Sent).DeliveryKey);
        await ScoringNotification.SendSnapshotAsync(notifier, [offer], [], now, default);
        Assert.StartsWith("snapshot-", notifier.Sent.Last().DeliveryKey);
    }

    private sealed class Collector : INotifier
    {
        public List<Notification> Sent { get; } = [];
        public Task NotifyAsync(Notification notification, CancellationToken ct = default)
        {
            Sent.Add(notification);
            return Task.CompletedTask;
        }
    }
}
