using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage;

internal sealed class TalkRepository(TableClient client, ILogger<TalkRepository> logger, ICatalogRepository? catalog = null) : ITalkRepository
{
    internal const string LinkSlug = "PlanningLinkSlug";
    private const string LinkPrefix = "~catalog-link-";

    public async Task<TalkRecord?> GetAsync(string slug, CancellationToken ct = default)
    {
        try
        {
            var response = await client.GetEntityAsync<TableEntity>(Mapping.TalksPartitionKey, slug, cancellationToken: ct).ConfigureAwait(false);
            if (response.Value.ContainsKey(LinkSlug)) return null;
            return Mapping.ToTalkRecord(response.Value) with { ETag = response.Value.ETag.ToString() };
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<TalkRecord>> GetAllAsync(CancellationToken ct = default)
    {
        return await CollectAsync($"PartitionKey eq '{Mapping.TalksPartitionKey}'", ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TalkRecord>> GetByLaneAsync(Lane lane, CancellationToken ct = default)
    {
        var filter = $"PartitionKey eq '{Mapping.TalksPartitionKey}' and Lane eq '{lane}'";
        return await CollectAsync(filter, ct).ConfigureAwait(false);
    }

    public async Task UpsertAsync(TalkRecord record, CancellationToken ct = default)
    {
        var entity = Mapping.ToEntity(record);
        var response = await client.GetEntityIfExistsAsync<TableEntity>(Mapping.TalksPartitionKey, record.Slug, cancellationToken: ct);
        var prior = response.HasValue ? response.Value : null;
        if (prior?.ContainsKey(LinkSlug) == true || record.ETag is not null && record.ETag != prior?.ETag.ToString())
            throw new OpportunityConflictException("The talk changed. Read the current identity before updating it.");
        var id = record.CatalogTalkId;
        if (prior is not null && id is not null && id != prior.GetString("CatalogTalkId"))
            throw new OpportunityConflictException("Use the owner planning command to link an existing talk.");
        if (prior is not null) entity.Remove("CatalogTalkId"); // Legacy metadata edits cannot change a link.
        if (prior is null && id is not null)
        {
            var aliases = catalog is null ? null : (await catalog.GetAsync(ct)).LegacyTalkAliases;
            if (string.IsNullOrWhiteSpace(id) || aliases?.Any(a => a.Key == record.Slug ? a.Value != id : a.Value == id) == true ||
                (await GetAllAsync(ct)).Any(t => t.CatalogTalkId == id))
                throw new OpportunityConflictException("The catalog identity is invalid or already mapped.");
        }
        try { await WriteAsync(client, entity, prior?.ETag, prior is null ? id : null, ct); }
        catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
        {
            throw new OpportunityConflictException("The talk or catalog mapping changed. Review the current identity.");
        }
        logger.LogInformation("Upserted talk {Slug}", record.Slug);
    }

    internal static async Task WriteAsync(TableClient table, TableEntity entity, ETag? expected, string? catalogId, CancellationToken ct)
    {
        if (!expected.HasValue && entity.RowKey.StartsWith(LinkPrefix, StringComparison.Ordinal))
            throw new OpportunityConflictException("Choose a slug outside the catalog link namespace.");
        if (catalogId is null)
        {
            if (expected.HasValue) await table.UpdateEntityAsync(entity, expected.Value, TableUpdateMode.Merge, ct);
            else await table.AddEntityAsync(entity, ct);
            return;
        }
        // A single transaction creates the uniqueness guard and writes the talk. A stale ETag,
        // lost response or interrupted command cannot leave a reservation without a mapping.
        var claim = new TableEntity(Mapping.TalksPartitionKey, LinkPrefix + OpportunityRepository.Hash(catalogId))
            { [LinkSlug] = entity.RowKey };
        await table.SubmitTransactionAsync([
            new(TableTransactionActionType.Add, claim),
            expected.HasValue ? new(TableTransactionActionType.UpdateMerge, entity, expected.Value)
                              : new(TableTransactionActionType.Add, entity)
        ], ct);
    }

    private async Task<IReadOnlyList<TalkRecord>> CollectAsync(string filter, CancellationToken ct)
    {
        var list = new List<TalkRecord>();
        var query = client.QueryAsync<TableEntity>(filter: filter, cancellationToken: ct);
        await foreach (var entity in query.ConfigureAwait(false))
        {
            if (entity.ContainsKey(LinkSlug)) continue;
            list.Add(Mapping.ToTalkRecord(entity) with { ETag = entity.ETag.ToString() });
        }
        return list;
    }
}
