using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

public sealed record CfpRecheckTarget(string Slug, string Url, int? RevisitYear);

/// <summary>Use part of the scheduled extraction budget to refresh organizer evidence on tracked opportunities.</summary>
public sealed class TrackedCfpRechecks(HttpClient http, IOpportunityApiClient opportunities)
{
    internal Task<IReadOnlyList<OpportunityRecord>> ReadAsync(CancellationToken ct) => opportunities.GetOpportunitiesAsync(ct);

    internal async Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(IReadOnlyList<OpportunityRecord> inventory,
        IEnumerable<string> alreadyFetching, DateTimeOffset now, int limit, DiscoveryDiagnostics diagnostics, CancellationToken ct)
    {
        var result = new List<DiscoveryCandidate>();
        foreach (var target in Select(inventory, alreadyFetching, now, limit))
        {
            try
            {
                var (url, html) = await PublicEventPage.FetchAsync(http, new Uri(target.Url), ct);
                var page = new SourcePage(url.AbsoluteUri, UrlCanonicalizer.InferSource(url.AbsoluteUri), WatchlistSource.Normalize(html));
                result.Add(DiscoveryCandidate.ForPage(page) with { Recheck = target });
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                diagnostics.Add("cfp-recheck", "fetch_failed");
            }
        }
        return result;
    }

    internal static IReadOnlyList<CfpRecheckTarget> Select(IReadOnlyList<OpportunityRecord> inventory,
        IEnumerable<string> alreadyFetching, DateTimeOffset now, int limit)
    {
        if (limit <= 0) return [];
        var candidates = new List<CfpRecheckTarget>();
        var imminent = new Dictionary<CfpRecheckTarget, (DateTimeOffset Deadline, int Priority, bool LastChance)>();
        // Daily timer at 05:00 UTC. Use the next scheduled run even for a manual invocation.
        var nextRun = new DateTimeOffset(now.UtcDateTime.Date.AddHours(5));
        if (nextRun <= now) nextRun = nextRun.AddDays(1);
        var revisits = OpportunityRevisits.Find(inventory, now);
        foreach (var revisit in revisits.Where(r => r.State == RevisitState.AwaitingEdition &&
                     r.Source.RevisitYear >= now.Year && !r.Source.DoNotResurface))
        {
            if (EditionResolver.PageKey(revisit.Source.Event.EventUrl ?? revisit.Source.Event.CfpUrl) is { } url)
                candidates.Add(new(revisit.Source.Slug, url, revisit.Source.RevisitYear));
        }
        foreach (var item in inventory.Where(o => DeadlineCoverage.IsEligible(o) || o.Status == OpportunityStatus.Review))
        {
            var row = item.Event;
            if (item.DoNotResurface || item.IsSnoozed(now) || (row.EventDateEnd ?? row.EventDateStart)?.Date < now.UtcDateTime.Date ||
                EditionResolver.EditionYear(row) < now.Year) continue;
            if (row.CfpEvidence is { IsOrganizerSource: true } existing && row.CfpStatus != CfpStatus.RevalidateLive
                && existing.CheckedAtUtc <= now && now - existing.CheckedAtUtc < CfpAvailability.MaxEvidenceAge - TimeSpan.FromDays(1)) continue;
            if (EditionResolver.PageKey(row.CfpEvidence is { IsOrganizerSource: true } e ? e.SourceUrl : row.CfpUrl ?? row.EventUrl) is { } url)
            {
                var target = new CfpRecheckTarget(item.Slug, url, null);
                candidates.Add(target);
                if (item.Status != OpportunityStatus.Review && ClosesBy(row, url, now, now.AddDays(14)))
                    imminent[target] = (row.CfpDeadline!.Value, item.OwnerPriority ?? int.MaxValue, ClosesBy(row, url, now, nextRun));
            }
        }

        var seen = alreadyFetching.Select(EditionResolver.PageKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // A permanently broken or still-unannounced page must not monopolize tomorrow's budget.
        var sorted = candidates.OrderByDescending(imminent.ContainsKey)
            .ThenByDescending(c => imminent.TryGetValue(c, out var rank) && rank.LastChance)
            .ThenBy(c => imminent.TryGetValue(c, out var rank) ? rank.Deadline.Date : DateTime.MaxValue)
            .ThenBy(c => imminent.TryGetValue(c, out var rank) ? rank.Priority : int.MaxValue)
            .ThenBy(c => c.Slug, StringComparer.Ordinal).Where(c => seen.Add(c.Url)).ToArray();
        var day = DateOnly.FromDateTime(now.UtcDateTime).DayNumber;
        var urgent = Rotate(sorted.Where(imminent.ContainsKey).ToArray(), day)
            .OrderByDescending(t => imminent[t].LastChance)
            .ThenBy(t => imminent[t].Deadline.Date).ThenBy(t => imminent[t].Priority).ToArray();
        if (urgent.Length == 0) return Rotate(sorted, (long)day * limit).Take(limit).ToArray();

        var ordinary = sorted.Where(t => !imminent.ContainsKey(t)).ToArray();
        // Retain one rotating slot unless deadlines before the next timer consume the whole budget.
        var reserve = ordinary.Length > 0 && limit > 1 && urgent.Count(t => imminent[t].LastChance) < limit ? 1 : 0;
        var prioritySlots = Math.Min(urgent.Length, limit - reserve);
        var ordinarySlots = limit - prioritySlots;
        return urgent.Take(prioritySlots).Concat(Rotate(ordinary, (long)day * ordinarySlots).Take(ordinarySlots)).ToArray();
    }

    private static bool ClosesBy(EventRecord row, string target, DateTimeOffset now, DateTimeOffset through)
    {
        if (row.CfpDeadline is not { } deadline || row.CfpStatus == CfpStatus.Closed) return false;
        // A manually supplied cutoff can prioritize a fetch without being treated as confirmed evidence.
        if (row.CfpEvidence is not { } evidence) return deadline > now && deadline <= through;
        if (evidence.CheckedAtUtc > now || evidence.Deadline != deadline) return false;
        if (!evidence.IsOrganizerSource && (evidence.Status != CfpStatus.Open ||
            EditionResolver.PageKey(evidence.SourceUrl) is not { } listing ||
            target != EditionResolver.PageKey(row.CfpUrl) || target == listing)) return false;
        // A date-only listing has no closing instant or zone. Include it while that calendar date
        // can still be current anywhere and can begin anywhere by the end of this priority window.
        return evidence.DeadlinePrecision switch
        {
            CfpDeadlinePrecision.ZonedTime => deadline > now && deadline <= through,
            CfpDeadlinePrecision.DateOnly => deadline.Date >= now.ToOffset(TimeSpan.FromHours(-12)).Date &&
                deadline.Date <= through.ToOffset(TimeSpan.FromHours(14)).Date,
            _ => false,
        };
    }

    private static IEnumerable<CfpRecheckTarget> Rotate(CfpRecheckTarget[] items, long start)
    {
        if (items.Length == 0) return [];
        var offset = (int)(start % items.Length);
        return items.Skip(offset).Concat(items.Take(offset));
    }
}
