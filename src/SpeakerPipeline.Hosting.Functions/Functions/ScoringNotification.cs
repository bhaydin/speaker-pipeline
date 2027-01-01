using SpeakerPipeline.Agents.Scoring;
using SpeakerPipeline.Notifications;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Hosting.Functions.Functions;

/// <summary>
/// Bridges a scoring run's verdicts to the Notifier — maps the agent's
/// <see cref="ScoredVerdict"/>s to the decoupled digest view so the Notifications
/// project stays independent of the scoring agent, and sends the run summary.
/// </summary>
internal static class ScoringNotification
{
    public static async Task SendSnapshotAsync(INotifier notifier, IReadOnlyList<OpportunityRecord> snapshot,
        IReadOnlyList<ScoredVerdict> decisions, DateTimeOffset now, CancellationToken ct, bool daily = false)
    {
        var changes = decisions.Where(d => d.Change == VerdictChange.Changed).ToDictionary(d => d.Decision.EventSlug,
            d => new OpportunityVerdictChange(d.PriorCategory, d.Decision.Recommendation, d.Decision.ChangeReason));
        if (!daily)
        {
            await notifier.NotifyAsync(OpportunitySnapshotDigest.Build(snapshot, changes, now), ct);
            return;
        }

        var fresh = decisions.Where(d => d.Change is VerdictChange.New or VerdictChange.Changed
            && d.Decision.Recommendation is Recommendation.SubmitNow or Recommendation.Outreach)
            .ToDictionary(d => d.Decision.EventSlug);
        foreach (var item in snapshot)
        {
            if (item.LatestDecision is not { } decision || DeadlineCoverage.IsPast(item.Event, now) ||
                decision.Recommendation is not (Recommendation.SubmitNow or Recommendation.Outreach) ||
                OpportunityNotificationPolicy.SnapshotVerdict(item, now) != decision.Recommendation) continue;
            if (item.DailyNotice is { } pending)
            {
                if (pending.DecisionId != item.LatestDecisionId || pending.DecisionId == item.LastSeenDecisionId ||
                    !DeadlineCoverage.IsCurrent(item)) continue;
                if (pending.PriorCategory is { } prior)
                    changes[item.Slug] = new(prior, decision.Recommendation, decision.ChangeReason);
                else changes.Remove(item.Slug);
            }
            else if (!fresh.TryGetValue(item.Slug, out var scored) ||
                     decision.Recommendation != scored.Decision.Recommendation ||
                     decision.InputFingerprint != scored.Decision.InputFingerprint) continue;
            var notice = OpportunitySnapshotDigest.Build([item], changes, now);
            await notifier.NotifyAsync(notice with
            {
                Subject = $"New opportunity recommendation — {decision.Recommendation}",
                DeliveryKey = "daily-score-" + OperationState.Key($"{item.Slug}/{item.LatestDecisionId ?? decision.InputFingerprint}"),
            }, ct);
        }
    }

    public static async Task SendAsync(INotifier notifier, IReadOnlyList<ScoredVerdict> verdicts, CancellationToken ct)
    {
        var views = verdicts
            .Select(v => new ScoredVerdictView(
                v.Decision.EventSlug, v.Decision.Recommendation, v.Decision.FitScore, v.Decision.EffortScore,
                v.PriorCategory, v.Change))
            .ToArray();

        await notifier.NotifyAsync(ScoringDigest.Build(views), ct);
    }
}
