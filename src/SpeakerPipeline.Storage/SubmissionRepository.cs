using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage;

internal sealed class SubmissionRepository(TableClient client, ILogger<SubmissionRepository> logger) : ISubmissionRepository
{
    internal const string PlanningMarker = "AppliedPlanningSubmission";
    public async Task<SubmissionRecord?> GetAsync(string eventSlug, string submissionId, CancellationToken ct = default)
    {
        try
        {
            var response = await client.GetEntityAsync<TableEntity>(eventSlug, submissionId, cancellationToken: ct).ConfigureAwait(false);
            return Read(response.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<SubmissionRecord>> GetForEventAsync(string eventSlug, CancellationToken ct = default)
    {
        var list = new List<SubmissionRecord>();
        var query = client.QueryAsync<TableEntity>(filter: TableClient.CreateQueryFilter($"PartitionKey eq {eventSlug}"), cancellationToken: ct);
        await foreach (var entity in query.ConfigureAwait(false))
        {
            list.Add(Read(entity));
        }
        return list;
    }

    internal static SubmissionRecord Read(TableEntity entity)
        => Mapping.ToSubmissionRecord(entity) with { ETag = entity.ETag.ToString() };

    public async Task UpsertAsync(SubmissionRecord record, CancellationToken ct = default)
    {
        var entity = Mapping.ToEntity(record);
        // Merge ignores null properties. Overwrite the marker in the same write as the legacy edit.
        entity[PlanningMarker] = string.Empty;
        await client.UpsertEntityAsync(entity, TableUpdateMode.Merge, ct).ConfigureAwait(false);
        logger.LogInformation("Upserted submission {EventSlug}/{SubmissionId}", record.EventSlug, record.SubmissionId);
    }
}
