using System.Text.Json;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

internal sealed class EditionReviewQueue(IOperationsApiClient store, DateTimeOffset now)
{
    private readonly Dictionary<string, VersionedOperation> _rows = [];
    public int Pending => _rows.Values.Count(v => EditionReview.Read(v).Resolution is null);

    public async Task LoadAsync(CancellationToken ct)
    {
        foreach (var item in await store.ListAsync(EditionReview.Kind, DateTimeOffset.UnixEpoch, ct))
            _rows[item.Document.Id] = item;
    }

    private static string PageHash(DiscoveryCandidate candidate) =>
        EditionReview.Key(candidate.Page?.Content ?? (candidate.Standing is null
            ? JsonSerializer.Serialize(candidate.Extracted) : JsonSerializer.Serialize(new { candidate.Extracted, candidate.Standing })));

    public async Task<bool> AlreadyReviewedAsync(DiscoveryCandidate candidate, CancellationToken ct)
    {
        if (EditionResolver.PageKey(candidate.Url) is not { } url || !_rows.TryGetValue(EditionReview.Key(url), out var row)) return false;
        var entry = EditionReview.Read(row);
        if (entry.PageHash != PageHash(candidate)) return false;
        if (entry.Resolution is "Attach" or "Create" && candidate.Recheck is not null) return false;
        if (entry.Resolution is null && entry.Command is null)
            await SaveAsync(entry with { Seen = entry.Seen + 1, LastSeenUtc = now }, row, ct);
        return true;
    }

    public bool RequiresStandingReview(DiscoveryCandidate candidate) =>
        candidate.Standing is not null && EditionResolver.PageKey(candidate.Url) is { } url &&
        _rows.ContainsKey(EditionReview.Key(url));

    public bool IsSuppressed(DiscoveryCandidate candidate, ExtractedEvent fact)
    {
        if (EditionResolver.PageKey(candidate.Url) is not { } url || !_rows.TryGetValue(EditionReview.Key(url), out var row)) return false;
        var prior = EditionReview.Read(row);
        if (prior.Command is not null && prior.Resolution is null) return true;
        var current = prior with { Name = fact.EventName, Start = fact.EventStartDate };
        return prior.Resolution == "Dismiss" && !current.DifferentEdition(prior);
    }

    public async Task ObserveAsync(DiscoveryCandidate candidate, ExtractedEvent fact, IReadOnlyList<EventRecord> matches,
        EventRecord? proposed, CancellationToken ct)
    {
        var url = EditionResolver.PageKey(candidate.Url) ?? throw new InvalidDataException("Review requires a canonical URL.");
        _rows.TryGetValue(EditionReview.Key(url), out var row);
        var entry = new EditionReview(url, PageHash(candidate), fact.EventName, proposed?.DiscoverySource ?? candidate.Source.ToString(),
            fact.EventStartDate, fact.EventEndDate, fact.CfpDeadline, matches.Select(m => m.Slug).Distinct().Order().ToArray(),
            proposed, now, now, 1);
        if (row is not null)
        {
            var prior = EditionReview.Read(row);
            if (!entry.CanReplace(prior)) return;
            if (!entry.DifferentEdition(prior))
                entry = entry with { FirstSeenUtc = prior.FirstSeenUtc, Seen = prior.Seen + 1 };
        }
        await SaveAsync(entry, row, ct);
    }

    private async Task SaveAsync(EditionReview item, VersionedOperation? prior, CancellationToken ct)
    {
        var doc = item.Document(now);
        _rows[doc.Id] = await store.SaveAsync(doc, prior?.Version, ct)
            ?? await store.GetAsync(doc.Kind, doc.Id, ct)
            ?? throw new InvalidOperationException("Edition review save conflicted without a durable record.");
    }

    internal static EventRecord[] Overlaps(ExtractedEvent candidate, IEnumerable<EventRecord> existing)
    {
        if (candidate.EventStartDate is not { } start || !Uri.TryCreate(candidate.EventUrl, UriKind.Absolute, out var host)) return [];
        var end = candidate.EventEndDate ?? start;
        return existing.Where(e => e.EventDateStart is { } date && date.Date <= end.Date && (e.EventDateEnd ?? date).Date >= start.Date
            && Uri.TryCreate(e.EventUrl, UriKind.Absolute, out var url) && host.IdnHost == url.IdnHost).ToArray();
    }
}
