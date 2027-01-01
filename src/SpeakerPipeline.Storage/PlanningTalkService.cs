using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage;

internal sealed class PlanningTalkService(TableClient table, ITalkRepository talks, ICatalogRepository? catalog,
    TimeProvider clock) : IPlanningTalkService
{
    private static readonly JsonSerializerOptions Json = OpportunityRepository.Json;

    public async Task<PlanningTalkResult> RegisterAsync(PlanningTalkRequest request, string? expectedETag, string actor, CancellationToken ct)
    {
        var create = request.Operation == PlanningTalkOperation.Create;
        var slug = request.TalkSlug;
        var id = request.CatalogTalkId;
        if (!Enum.IsDefined(request.Operation) || !SlugSanitizer.IsValid(slug) || slug.Length > 256 ||
            string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200 ||
            request.Lane is { } lane && !Enum.IsDefined(lane))
            throw new ArgumentException("Choose a valid talk slug, operation and command key.");
        if (create && (expectedETag is not null || string.IsNullOrWhiteSpace(request.CanonicalTitle) || request.CanonicalTitle.Length > 500 ||
                       slug != SlugSanitizer.Sanitize(slug)))
            throw new ArgumentException("Create requires a new lowercase slug and a canonical title of up to 500 characters.");
        if (!create && (request.CanonicalTitle is not null || request.Lane is not null || request.ConfirmDistinct ||
                        string.IsNullOrWhiteSpace(expectedETag) || expectedETag == "*" || id is null))
            throw new ArgumentException("Map requires an existing talk version and an explicit catalog identity.");
        if (id is null ? request.ExpectedGenerationId is not null : !SlugSanitizer.IsValid(id) || id.Length > 256 || string.IsNullOrWhiteSpace(request.ExpectedGenerationId))
            throw new ArgumentException("Supply the catalog talk ID and its observed generation together.");

        var key = OpportunityRepository.Hash(request.IdempotencyKey);
        var fingerprint = OpportunityRepository.Hash(JsonSerializer.Serialize(new { request, expectedETag, actor }, Json));
        var prefix = create ? "PlanningCreate" : "PlanningMap";
        async Task<TableEntity?> ReadAsync()
        {
            var row = await table.GetEntityIfExistsAsync<TableEntity>(Mapping.TalksPartitionKey, slug, cancellationToken: ct);
            return row.HasValue ? row.Value : null;
        }
        PlanningTalkResult? Replay(TableEntity? entity)
        {
            if (entity is null) return null;
            if (entity.GetString("PlanningCreateKey") != key && entity.GetString("PlanningMapKey") != key) return null;
            if (entity.GetString(prefix + "Fingerprint") != fingerprint)
                throw new ArgumentException("The command key already identifies a different talk operation.");
            return JsonSerializer.Deserialize<PlanningTalkResult>(entity.GetString(prefix + "Result")!, Json)!;
        }

        var prior = await ReadAsync();
        if (Replay(prior) is { } known) return known;
        if (create && prior is not null || !create && (prior is null || prior.ETag.ToString() != expectedETag))
            throw new OpportunityConflictException("Talk already exists or changed. Read its evidence before trying again.");
        var snapshot = catalog is null ? null : await catalog.GetAsync(ct);
        if (id is not null && (snapshot is null || snapshot.GenerationId != request.ExpectedGenerationId ||
            !snapshot.Talks.Any(t => t.TalkId == id)))
            throw new OpportunityConflictException("Read the current catalog and choose an exact catalog ID and generation.");
        if (prior?.GetString("CatalogTalkId") is not null || prior?.ContainsKey(TalkRepository.LinkSlug) == true ||
            snapshot?.LegacyTalkAliases.ContainsKey(slug) == true)
            throw new OpportunityConflictException("The slug is already mapped. Review the existing mapping.");

        var all = await talks.GetAllAsync(ct);
        IEnumerable<string> aliases = id is null ? [] : snapshot!.LegacyTalkAliases.Where(a => a.Value == id).Select(a => a.Key);
        var matches = all.Where(t => t.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase) && t.Slug != slug ||
            id is not null && t.CatalogTalkId == id ||
            create && !request.ConfirmDistinct && t.CanonicalTitle.Equals(request.CanonicalTitle!.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Slug).Union(aliases, StringComparer.Ordinal).Take(20).ToArray();
        var catalogMatches = (snapshot?.Talks ?? []).Where(t => create && t.TalkId != id &&
            (t.TalkId == slug || !request.ConfirmDistinct && (string.Equals(t.Title, request.CanonicalTitle!.Trim(), StringComparison.OrdinalIgnoreCase) ||
                t.PriorTitles.Contains(request.CanonicalTitle!.Trim(), StringComparer.OrdinalIgnoreCase))))
            .Select(t => t.TalkId).Take(20).ToArray();
        if (matches.Length > 0 || catalogMatches.Length > 0)
        {
            if (Replay(await ReadAsync()) is { } replay) return replay;
            throw new PlanningTalkMatchException(matches, catalogMatches);
        }

        var talk = prior is null
            ? new TalkRecord { Slug = slug, CanonicalTitle = request.CanonicalTitle!.Trim(), Lane = request.Lane ?? Lane.Unclassified, CatalogTalkId = id }
            : Mapping.ToTalkRecord(prior) with { CatalogTalkId = id };
        var result = new PlanningTalkResult(slug, talk.CanonicalTitle, talk.Lane, id, request.Operation, clock.GetUtcNow());
        // A talk can be created once and linked once. Persist each receipt in the same write as its change.
        var update = create ? Mapping.ToEntity(talk) : new TableEntity(Mapping.TalksPartitionKey, slug) { ["CatalogTalkId"] = id };
        update[prefix + "Key"] = key;
        update[prefix + "Fingerprint"] = fingerprint;
        update[prefix + "Actor"] = actor;
        update[prefix + "Generation"] = request.ExpectedGenerationId;
        update[prefix + "Result"] = JsonSerializer.Serialize(result, Json);
        try
        {
            await TalkRepository.WriteAsync(table, update, prior?.ETag, id, ct);
            return result;
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
        {
            if (Replay(await ReadAsync()) is { } replay) return replay;
            throw new OpportunityConflictException("The talk changed while saving. Look up the current identity.");
        }
    }
}
