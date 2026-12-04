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
        var imminent = new Dictionary<CfpRecheckTarget, CfpEvidenceRecord>();
        var revisits = OpportunityRevisits.Find(inventory, now);
        foreach (var revisit in revisits.Where(r => r.State == RevisitState.AwaitingEdition &&
                     r.Source.RevisitYear >= now.Year && !r.Source.DoNotResurface))
        {
            if (EditionResolver.PageKey(revisit.Source.Event.EventUrl ?? revisit.Source.Event.CfpUrl) is { } url)
                candidates.Add(new(revisit.Source.Slug, url, revisit.Source.RevisitYear));
        }
        foreach (var item in inventory.Where(o => o.Status is OpportunityStatus.New or OpportunityStatus.Monitor or
                     OpportunityStatus.Outreach or OpportunityStatus.SubmitNow or OpportunityStatus.Drafting or OpportunityStatus.Review))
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
                if (ImminentDirectoryCall(row, url, now) is { } evidence) imminent[target] = evidence;
            }
        }

        var seen = alreadyFetching.Select(EditionResolver.PageKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // A permanently broken or still-unannounced page must not monopolize tomorrow's budget.
        var sorted = candidates.Where(c => seen.Add(c.Url)).OrderBy(c => c.Slug, StringComparer.Ordinal).ToArray();
        var day = DateOnly.FromDateTime(now.UtcDateTime).DayNumber;
        var urgent = sorted.Where(imminent.ContainsKey).OrderBy(t => imminent[t].Deadline).ThenBy(t => t.Slug, StringComparer.Ordinal).ToArray();
        if (urgent.Length == 0) return Rotate(sorted, (long)day * limit).Take(limit).ToArray();

        var ordinary = sorted.Where(t => !imminent.ContainsKey(t)).ToArray();
        var ordinarySlots = Math.Min(limit - 1, ordinary.Length);
        // The daily discovery timer is at 05:00 UTC. Rechecks use the inventory from before this run's intake.
        var nextRun = new DateTimeOffset(now.UtcDateTime.Date.AddHours(5));
        if (nextRun <= now) nextRun = nextRun.AddDays(1);
        var lastChance = urgent.Where(t => ClosesBy(imminent[t], now, nextRun)).ToArray();
        return Rotate(lastChance, day).Concat(Rotate(urgent, day)).Distinct().Take(limit - ordinarySlots)
            .Concat(Rotate(ordinary, (long)day * ordinarySlots).Take(ordinarySlots)).ToArray();
    }

    private static CfpEvidenceRecord? ImminentDirectoryCall(EventRecord row, string target, DateTimeOffset now)
    {
        if (row.CfpStatus is not (CfpStatus.Open or CfpStatus.RevalidateLive) ||
            row.CfpEvidence is not { IsOrganizerSource: false, Status: CfpStatus.Open } evidence ||
            evidence.CheckedAtUtc > now || EditionResolver.PageKey(evidence.SourceUrl) is not { } listing ||
            target != EditionResolver.PageKey(row.CfpUrl) || target == listing) return null;

        return ClosesBy(evidence, now, now.AddDays(7)) ? evidence : null;
    }

    private static bool ClosesBy(CfpEvidenceRecord evidence, DateTimeOffset now, DateTimeOffset through)
    {
        // A date-only listing has no closing instant or zone. Include it while that calendar date
        // can still be current anywhere and can begin anywhere by the end of this priority window.
        return evidence.Deadline is { } deadline && evidence.DeadlinePrecision switch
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
