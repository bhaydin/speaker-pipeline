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
                candidates.Add(new(item.Slug, url, null));
        }

        var seen = alreadyFetching.Select(EditionResolver.PageKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // A permanently broken or still-unannounced page must not monopolize tomorrow's budget.
        var sorted = candidates.Where(c => seen.Add(c.Url)).OrderBy(c => c.Slug, StringComparer.Ordinal).ToArray();
        if (sorted.Length == 0) return [];
        var offset = (int)((long)DateOnly.FromDateTime(now.UtcDateTime).DayNumber * limit % sorted.Length);
        return sorted.Skip(offset).Concat(sorted.Take(offset)).Take(limit).ToArray();
    }
}
