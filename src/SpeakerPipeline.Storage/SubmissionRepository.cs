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
        var observed = await client.GetEntityIfExistsAsync<TableEntity>(record.EventSlug, record.SubmissionId, cancellationToken: ct);
        var prior = observed.HasValue ? Read(observed.Value!) : null;
        if (record.Lineage is not null && record.Lineage != prior?.Lineage)
            throw new OpportunityConflictException("Only an owner-confirmed submission can establish lineage.");
        var protectedCopy = observed.HasValue && (!string.IsNullOrEmpty(observed.Value!.GetString(PlanningMarker)) ||
            observed.Value.GetBoolean("PlanningProtected") == true || prior?.Lineage is not null);
        if ((protectedCopy || record.ETag is not null) && (record.ETag is null || prior?.ETag != record.ETag))
            throw new OpportunityConflictException("Refresh the submission before saving a reminder or outcome.");
        if (protectedCopy && prior is not null)
        {
            if (prior.TalkSlug != record.TalkSlug || prior.TalkTitleUsed != record.TalkTitleUsed ||
                prior.AbstractUsed != record.AbstractUsed || prior.SubmittedOnUtc != record.SubmittedOnUtc)
                throw new OpportunityConflictException("The original submitted copy and talk are immutable.");
        }
        // Merge ignores null properties. Overwrite the marker in the same write as the legacy edit.
        if (protectedCopy)
        {
            entity[PlanningMarker] = string.Empty;
            entity["PlanningProtected"] = true;
        }
        try
        {
            if (observed.HasValue) await client.UpdateEntityAsync(entity, observed.Value!.ETag, TableUpdateMode.Merge, ct);
            else await client.AddEntityAsync(entity, ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
        {
            throw new OpportunityConflictException("The submission changed. Read the current record before updating it.");
        }
        logger.LogInformation("Upserted submission {EventSlug}/{SubmissionId}", record.EventSlug, record.SubmissionId);
    }
}
