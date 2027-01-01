using System.Text.Json;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Endpoints;

internal sealed record PlanningCatalogQuery(string? Text, string? TalkId, string? TalkSlug, int Offset = 0, int Limit = 10)
{
    public static async Task<IResult> ReadAsync([AsParameters] PlanningCatalogQuery query, ITalkRepository talks,
        IConfiguration config, IServiceProvider services, ILogger<PlanningCatalogQuery> logger, CancellationToken ct)
    {
        if (query.Offset < 0 || query.Limit is < 1 or > 20 || query.Text?.Length > 256 ||
            query.TalkId is not null && (string.IsNullOrWhiteSpace(query.TalkId) || query.TalkSlug is not null) ||
            query.TalkSlug is not null && string.IsNullOrWhiteSpace(query.TalkSlug) ||
            query.Text is not null && (query.TalkId is not null || query.TalkSlug is not null))
            throw new ArgumentException("Supply a title search or one exact identity and a page size from 1 to 20.");

        var legacy = await talks.GetAllAsync(ct);
        CatalogSnapshot? catalog = null;
        if (config.GetValue<bool>("Catalog:Enabled"))
        {
            try
            {
                var snapshot = await services.GetRequiredService<ICatalogRepository>().GetAsync(ct);
                if (snapshot.Talks.Count > 0) catalog = snapshot;
            }
            catch (Exception ex) when (ex is Azure.RequestFailedException or HttpRequestException or JsonException
                or InvalidOperationException or TimeoutException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                // Do not expose repository paths, credentials or storage errors to planning clients.
                logger.LogWarning("Catalog evidence unavailable ({FailureType}). Returning legacy identities.", ex.GetType().Name);
            }
        }
        return Results.Ok(query.Project(legacy, catalog));
    }

    private object Project(IReadOnlyList<TalkRecord> legacy, CatalogSnapshot? catalog)
    {
        var availability = catalog is null ? "unavailable" : "available";
        var generationId = catalog?.GenerationId;
        var checkedAtUtc = catalog?.SyncedAtUtc == default(DateTimeOffset) ? null : catalog?.SyncedAtUtc;
        // Match the submission resolver. A title is a search key, never a mapping.
        string? MappedId(TalkRecord t) => catalog?.LegacyTalkAliases.GetValueOrDefault(t.Slug) ?? t.CatalogTalkId;
        var byId = (catalog?.Talks ?? []).ToDictionary(t => t.TalkId, StringComparer.Ordinal);
        var aliases = legacy.OrderBy(t => t.Slug, StringComparer.Ordinal).ToLookup(MappedId);

        if (TalkId is null && TalkSlug is null)
        {
            var filter = Text?.Trim();
            bool Match(string? value) => string.IsNullOrEmpty(filter) || value?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;
            var matches = byId.Values
                .Where(t => Match(t.Title) || Match(t.TalkId) || t.PriorTitles.Any(Match) ||
                    aliases[t.TalkId].Any(a => Match(a.Slug) || Match(a.CanonicalTitle)))
                .Select(t => new Identity(t.TalkId, t.Title, t.PriorTitles.Take(Limit).ToArray(), aliases[t.TalkId].Take(Limit).Select(a => a.Slug).ToArray(),
                    t.Status, t.Eligible, t.CurrentVersionId));
            var legacyOnly = legacy.Where(t => (MappedId(t) is not { } id || !byId.ContainsKey(id)) &&
                    (Match(t.CanonicalTitle) || Match(t.Slug) || Match(MappedId(t))))
                .Select(t => new Identity(MappedId(t), t.CanonicalTitle, [], [t.Slug], null, null, null));
            return new
            {
                availability, generationId, checkedAtUtc,
                matches = Page(matches.Concat(legacyOnly).OrderBy(t => t.Title, StringComparer.Ordinal)
                    .ThenBy(t => t.TalkId, StringComparer.Ordinal).ThenBy(t => t.LegacySlugs.FirstOrDefault(), StringComparer.Ordinal))
            };
        }

        var selected = TalkSlug is null ? null : legacy.FirstOrDefault(t => t.Slug == TalkSlug) ?? throw new KeyNotFoundException();
        var id = selected is null ? TalkId : MappedId(selected);
        var talk = id is null ? null : byId.GetValueOrDefault(id);
        var linked = id is null ? [selected!] : aliases[id].ToArray();
        if (catalog is not null && talk is null && linked.Length == 0) throw new KeyNotFoundException();
        return new
        {
            availability, generationId, checkedAtUtc, talkId = id,
            legacy = linked.Skip(Offset).Take(Limit).Select(t => new { t.Slug, t.CanonicalTitle, t.Retired, t.LengthMinutes, t.Format, t.DeckUrl, t.Lane, t.ETag }),
            legacyTotal = linked.Length, legacyNextOffset = (long)Offset + Limit < linked.Length ? Offset + Limit : (int?)null,
            evidence = talk is null ? null : Evidence(catalog!, talk),
            readiness = "unknown", readinessLookup = "get_talk_readiness"
        };
    }

    private object Evidence(CatalogSnapshot catalog, CatalogTalk talk)
    {
        var versions = catalog.Versions.Where(v => v.TalkId == talk.TalkId)
            .OrderByDescending(v => v.VersionId == talk.CurrentVersionId)
            .ThenByDescending(v => v.EffectiveDate).ThenBy(v => v.VersionId, StringComparer.Ordinal);
        var deliveries = catalog.Deliveries.Where(d => d.TalkId == talk.TalkId)
            .OrderByDescending(d => d.Date).ThenBy(d => d.DeliveryId, StringComparer.Ordinal).ToArray();
        var artifacts = LinkedArtifacts(catalog, deliveries.Select(d => d.DeliveryId));
        return new
        {
            talk.Title, talk.PriorTitles, talk.CurrentVersionId, talk.Source, talk.Topics, talk.Audiences, talk.AudienceLevel,
            talk.Formats, talk.DurationsMinutes, lifecycle = talk.Status, talk.Eligible, talk.NeedsReview, talk.PublicationStatus,
            versions = Page(versions), deliveries = Page(deliveries), artifacts = Page(artifacts)
        };
    }

    internal static IEnumerable<CatalogArtifact> LinkedArtifacts(CatalogSnapshot catalog, IEnumerable<string> ids)
    {
        var deliveryIds = ids.ToHashSet(StringComparer.Ordinal);
        deliveryIds.UnionWith(catalog.DeliveryCorrections
            .Where(c => c.AliasOfDeliveryId is { } target && deliveryIds.Contains(target))
            .Select(c => c.DeliveryId));
        return catalog.PublicArtifacts.Where(a => a.DeliveryId is not null && deliveryIds.Contains(a.DeliveryId))
            .OrderBy(a => a.RepositoryPath, StringComparer.Ordinal);
    }

    private object Page<T>(IEnumerable<T> source)
    {
        var rows = source.ToArray();
        var items = rows.Skip(Offset).Take(Limit).ToArray();
        return new { total = rows.Length, items, nextOffset = Offset + items.Length < rows.Length ? Offset + items.Length : (int?)null };
    }

    private sealed record Identity(string? TalkId, string Title, IReadOnlyList<string> PriorTitles,
        IReadOnlyList<string> LegacySlugs, string? Lifecycle, bool? Eligible, string? CurrentVersionId);
}
