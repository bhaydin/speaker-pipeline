using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Agents.Scoring;
using SpeakerPipeline.Agents.TrackerMaintenance;
using SpeakerPipeline.Core;
using SpeakerPipeline.Notifications;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Hosting.Functions.Functions;

/// <summary>Shared execution path for timer and manual invocations, including durable run outcomes.</summary>
public sealed class PipelineRuns(DiscoveryAgent discovery, TrackerMaintenanceAgent tracker, ScoringAgent scoring,
    INotifier notifier, RunReporter reporter, IOpportunityApiClient opportunities, ISpeakerPipelineApiClient api, TimeProvider time,
    IOptions<PipelineNotificationOptions> pipeline, IOptions<DiscoveryOptions> discoveryOptions,
    IOptions<ScoringAgentOptions> scoringOptions, ICatalogApiClient? catalog = null)
{
    public async Task<DiscoveryRunReport> DiscoveryAsync(bool scheduled, CancellationToken ct)
    {
        var run = await reporter.StartAsync("discovery", ct);
        try
        {
            var result = await discovery.RunAsync(ct);
            var f = result.Funnel;
            var metrics = new Dictionary<string, long>
            {
                ["scheduled discovery"] = scheduled ? 1 : 0,
                ["candidates"] = f.Targets, ["extracted"] = f.Extracted, ["passed floor"] = f.PassedFloor,
                ["new"] = f.New, ["updated"] = f.Updated, ["quarantined"] = f.Quarantined,
                ["tokens"] = f.TotalTokens, ["search queries"] = f.SearchQueries,
                ["configured search queries"] = f.ConfiguredSearchQueries,
                ["search empty queries"] = f.SearchEmptyQueries,
                ["search hit queries"] = f.SearchHitQueries,
                ["search budget exhausted"] = result.Issues?.Any(i => i.Source == "search" && i.Code == "budget_exhausted") == true ? 1 : 0,
                ["input tokens"] = f.InputTokens, ["completion tokens"] = f.OutputTokens, ["usage incomplete"] = f.UsageComplete ? 0 : 1,
            };
            foreach (var source in result.SourceCoverage ?? f.CandidatesBySource) metrics["source " + source.Key] = source.Value;
            foreach (var dropped in f.Dropped) metrics["dropped " + dropped.Key] = dropped.Value;
            foreach (var metric in f.SourceMetrics) metrics[metric.Key] = metric.Value;
            foreach (var skipped in f.ShortlistSkips) metrics["shortlist skipped " + skipped.Key] = skipped.Value;
            await reporter.CompleteAsync(run, f.Targets, result.Changed.Count + result.Quarantined.Count, result.Issues ?? [], ct: ct, metrics: metrics,
                modelDeployment: discoveryOptions.Value.ModelName);
            foreach (var alert in result.MissingSeries)
                await notifier.NotifyAsync(new Notification
                {
                    Subject = "Expected speaking call not found",
                    HtmlBody = $"No confirmed {alert.ForecastYear} edition for {System.Net.WebUtility.HtmlEncode(alert.DisplayName)}. Check the organizer page.",
                    DeliveryKey = "missing-series-" + alert.Id,
                }, ct);
            if (result.Changed.Count + result.Quarantined.Count > 0)
            {
                var events = (await api.GetEventsAsync(ct: ct)).ToDictionary(e => e.Slug);
                var state = pipeline.Value.OpportunitiesEnabled
                    ? (await opportunities.GetOpportunitiesAsync(ct)).ToDictionary(o => o.Slug)
                    : new Dictionary<string, OpportunityRecord>();
                bool Visible(DiscoveryResult item) => !state.TryGetValue(item.Slug, out var opportunity)
                    || (!opportunity.IsSnoozed(time.GetUtcNow()) && !opportunity.DoNotResurface);
                NotificationItem Item(DiscoveryResult item) => new()
                {
                    Id = item.Slug, EventSlug = item.Slug, Name = item.EventName,
                    Url = events.TryGetValue(item.Slug, out var ev) ? NotificationLinks.ForEvent(ev) : null,
                    Detail = item.ChangeSummary, Actions = true,
                    ExpectedETag = state.GetValueOrDefault(item.Slug)?.ETag, DecisionId = state.GetValueOrDefault(item.Slug)?.LatestDecisionId,
                };
                var groups = new List<NotificationGroup>();
                var visibleChanges = result.Changed.Where(Visible).Select(Item).ToArray();
                var visibleQuarantine = result.Quarantined.Where(Visible).Select(Item).ToArray();
                if (visibleChanges.Length > 0) groups.Add(new("Discovery changes", visibleChanges));
                if (visibleQuarantine.Length > 0) groups.Add(new("Review", visibleQuarantine));
                if (groups.Count > 0) await notifier.NotifyAsync(new Notification { Subject = "Speaker pipeline — discovery", HtmlBody = "", Groups = groups,
                    DeliveryKey = "discovery-" + run.Document.Id }, ct);
            }
            return result;
        }
        catch
        {
            await reporter.CompleteAsync(run, 0, 0, [new("run_failed", "discovery")], true, CancellationToken.None,
                metrics: new Dictionary<string, long> { ["scheduled discovery"] = scheduled ? 1 : 0 });
            throw;
        }
    }

    internal static bool NeedsOutcome(OpportunityRecord item, DateOnly today) =>
        (item.Event.EventDateEnd ?? item.Event.EventDateStart) is { } end && DateOnly.FromDateTime(end.Date) < today
        && item.UserStatus is not (OpportunityStatus.Delivered or OpportunityStatus.Rejected or
            OpportunityStatus.NotPursuing or OpportunityStatus.Dropped)
        && (item.UserStatus is OpportunityStatus.Accepted or OpportunityStatus.Submitted or
                OpportunityStatus.Outreach or OpportunityStatus.Drafting ||
            item.RecordedSubmissionStatus is SubmissionStatus.Accepted or SubmissionStatus.Submitted or SubmissionStatus.InReview);

    internal static IReadOnlySet<string> ConfirmedDeliveries(IReadOnlyList<OpportunityRecord> board,
        CatalogSnapshot snapshot, DateTimeOffset now) =>
        SpeakingCadence.Build(board, snapshot, now).Links.Select(link => link.EditionSlug).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    public async Task<TrackerMaintenanceResult> TrackerAsync(CancellationToken ct)
    {
        var run = await reporter.StartAsync("tracker", ct);
        try
        {
            var result = await tracker.RunAsync(ct);
            var current = pipeline.Value.OpportunitiesEnabled
                ? (await opportunities.GetOpportunitiesAsync(ct)).ToDictionary(o => o.Slug)
                : new Dictionary<string, OpportunityRecord>();
            var now = time.GetUtcNow();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PipelineHealth.Zone).Date);
            var visible = current.Values.Where(o => !o.DoNotResurface && !o.IsSnoozed(now)).ToArray();
            var pending = visible.Where(o => NeedsOutcome(o, today)).Select(o => o.Slug).ToHashSet(StringComparer.Ordinal);
            if (pending.Count > 0 && catalog is not null)
            {
                // Match against the full board so a snoozed second match cannot turn ambiguity into confirmation.
                try { pending.ExceptWith(ConfirmedDeliveries(current.Values.ToArray(), await catalog.GetCatalogAsync(ct), now)); }
                catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException ||
                    ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    result = result with { Issues = [.. result.Issues ?? [], new("catalog_unavailable", "tracker")] };
                }
            }
            foreach (var item in visible)
            {
                var ev = item.Event;
                var review = ev.IsStanding && ev.ReviewBy <= today && DeadlineCoverage.IsEligible(item);
                var past = pending.Contains(item.Slug);
                if (!review && !past) continue;
                var due = past ? (ev.EventDateEnd ?? ev.EventDateStart)!.Value.ToString("yyyy-MM-dd") : ev.ReviewBy!.Value.ToString("O");
                var key = (past ? "outcome-" : "review-") + OperationState.Key(item.Slug + "/" + due);
                await notifier.NotifyAsync(new Notification
                {
                    Subject = past ? "Confirm the speaking outcome" : "Review a standing opportunity",
                    HtmlBody = System.Net.WebUtility.HtmlEncode(ev.Name) + (past
                        ? " has passed. Confirm the actual outcome in planning." : $" is ready for review ({ev.Route})."),
                    DeliveryKey = key,
                }, ct);
            }
            var urgentItems = result.UrgentDeadlines.Concat(current.Values
                .Where(o => OpportunityNotificationPolicy.NeedsSnoozeRescue(o, now))
                .Select(o => new UrgentDeadline(o.Slug, o.Event.Name, o.Event.CfpDeadline!.Value,
                    (int)Math.Ceiling((o.Event.CfpDeadline.Value - time.GetUtcNow()).TotalDays))))
                .DistinctBy(u => u.EventSlug).ToArray();
            foreach (var urgent in urgentItems)
            {
                var snoozed = current.TryGetValue(urgent.EventSlug, out var opportunity) && opportunity.IsSnoozed(time.GetUtcNow());
                if (opportunity is not null && !OpportunityNotificationPolicy.IsActionable(opportunity, now)) continue;
                if (snoozed && urgent.Deadline > time.GetUtcNow().AddHours(48)) continue;
                var notice = UrgentDeadlineNotice.Build(urgent.EventSlug, urgent.EventName, urgent.Deadline, urgent.DaysRemaining);
                if (snoozed) notice = notice with { DedupeKey = OpportunityNotificationPolicy.SnoozeRescueKey(urgent.EventSlug, urgent.Deadline) };
                await notifier.NotifyAsync(notice with { Groups = [new("Deadline approaching", [new NotificationItem
                {
                    Id = urgent.EventSlug, EventSlug = urgent.EventSlug, Name = urgent.EventName,
                    ExpectedETag = opportunity?.ETag, DecisionId = opportunity?.LatestDecisionId,
                    Url = opportunity is null ? null : NotificationLinks.ForEvent(opportunity.Event), Detail = $"CFP closes {urgent.Deadline:MMM d}; {urgent.DaysRemaining} days remaining." + (snoozed ? " One reminder before your snooze expires." : ""), Actions = true,
                }])] }, ct);
            }
            var changes = result.Updates.Count + result.ConflictChanges.Count;
            await reporter.CompleteAsync(run, result.Considered, changes, result.Issues ?? [], ct: ct,
                metrics: pipeline.Value.OpportunitiesEnabled ? DeadlineCoverage.Measure(current.Values, now).Metrics() : null);
            bool Visible(string slug) => !current.TryGetValue(slug, out var opportunity)
                || (!opportunity.DoNotResurface && !opportunity.IsSnoozed(time.GetUtcNow()));
            var updates = result.Updates.Where(u => Visible(u.EventSlug)).ToArray();
            var conflicts = result.ConflictChanges.Where(u => Visible(u.EventSlug)).ToArray();
            if (updates.Length + conflicts.Length > 0)
            {
                var events = current.Count > 0 ? current.ToDictionary(p => p.Key, p => OpportunityMapping.Project(p.Value))
                    : (await api.GetEventsAsync(ct: ct)).ToDictionary(e => e.Slug);
                await TrackerNotification.SendAsync(notifier, updates, conflicts, ct, events, "tracker-" + run.Document.Id, current);
            }
            return result;
        }
        catch
        {
            await reporter.CompleteAsync(run, 0, 0, [new("run_failed", "tracker")], true, CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<ScoredVerdict>> ScoringAsync(CancellationToken ct, bool daily = false)
    {
        var run = await reporter.StartAsync("scoring", ct);
        try
        {
            var report = await scoring.RunWithReportAsync(ct, daily);
            var snapshot = pipeline.Value.OpportunitiesEnabled ? await opportunities.GetOpportunitiesAsync(ct)
                : (await api.GetEventsAsync(ct: ct)).Select(e => new OpportunityRecord
                { Event = e, UserStatus = OpportunityMapping.FromLegacy(e.Category), DoNotResurface = e.DoNotResurface,
                    LatestDecision = report.Decisions.FirstOrDefault(d => d.Decision.EventSlug == e.Slug)?.Decision }).ToArray();
            var now = time.GetUtcNow();
            var metrics = new Dictionary<string, long>
            {
                ["daily scoring"] = daily ? 1 : 0,
                ["input tokens"] = report.InputTokens, ["completion tokens"] = report.CompletionTokens,
                ["budgeted input tokens"] = report.BudgetedInputTokens, ["budgeted completion tokens"] = report.BudgetedCompletionTokens,
                ["usage incomplete"] = report.BudgetedInputTokens != report.InputTokens || report.BudgetedCompletionTokens != report.CompletionTokens ? 1 : 0,
                ["cached candidates"] = report.CachedCandidates, ["deferred candidates"] = report.DeferredCandidates,
                ["deferred urgent"] = report.DeferredUrgent, ["deferred other"] = report.DeferredOther,
                ["deferred inactive"] = report.DeferredInactive,
            };
            var issues = report.Errors.Select(e => new RunIssue(e.Code, "scoring")).ToList();
            if (pipeline.Value.OpportunitiesEnabled)
            {
                var coverage = DeadlineCoverage.Measure(snapshot, now);
                foreach (var metric in coverage.Metrics()) metrics.Add(metric.Key, metric.Value);
                if (coverage.BeforeNextRun > 0)
                    issues.Add(new RunIssue("deadline_before_next_run", "scoring", coverage.BeforeNextRun));
            }
            await reporter.CompleteAsync(run, report.CandidatesConsidered, report.Decisions.Count,
                issues, ct: ct, metrics: metrics, modelDeployment: scoringOptions.Value.ModelName);
            await ScoringNotification.SendSnapshotAsync(notifier, snapshot, report.Decisions, now, ct, daily);
            return report.Decisions;
        }
        catch
        {
            await reporter.CompleteAsync(run, 0, 0, [new("run_failed", "scoring")], true, CancellationToken.None);
            throw;
        }
    }
}
