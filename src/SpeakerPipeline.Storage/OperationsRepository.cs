using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage;

public static class OperationsStorageRegistration
{
    public static IServiceCollection AddPipelineOperations(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IProposalRepository>(sp => new OperationsRepository(
            sp.GetRequiredService<TableServiceClient>().GetTableClient(configuration["Storage:OperationsTableName"] ?? "Operations")));
        services.AddSingleton<IOperationsRepository>(sp => sp.GetRequiredService<IProposalRepository>());
        return services;
    }
}

internal sealed class OperationsRepository(TableClient table) : IProposalRepository
{
    public async Task<VersionedOperation?> GetAsync(string kind, string id, CancellationToken ct = default)
    {
        var result = await table.GetEntityIfExistsAsync<TableEntity>(kind, id, cancellationToken: ct);
        return result.HasValue ? Read(result.Value!) : null;
    }

    public Task<VersionedOperation?> SaveAsync(OperationDocument document, string? expectedVersion = null, CancellationToken ct = default) =>
        WriteAsync(document, expectedVersion, null, null, ct);

    public Task<VersionedOperation?> SaveProposalAsync(OperationDocument document, int revision, bool approved,
        string? expectedVersion, CancellationToken ct) => WriteAsync(document, expectedVersion, revision, approved, ct);

    private async Task<VersionedOperation?> WriteAsync(OperationDocument document, string? expectedVersion,
        int? revision, bool? approved, CancellationToken ct)
    {
        var entity = new TableEntity(document.Kind, document.Id)
        {
            ["Payload"] = document.Payload,
            ["UpdatedUtc"] = document.UpdatedUtc,
        };
        // Update the projection under the same conditional write and ETag as the private head.
        if (revision.HasValue)
        {
            entity["CurrentRevision"] = revision;
            entity["Approved"] = approved;
        }
        try
        {
            var response = expectedVersion is null
                ? await table.AddEntityAsync(entity, ct)
                : await table.UpdateEntityAsync(entity, new ETag(expectedVersion), TableUpdateMode.Replace, ct);
            return new VersionedOperation(document, response.Headers.ETag?.ToString()
                ?? throw new InvalidOperationException("Operation write returned no version."));
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412) { return null; }
    }

    public async Task<ProposalSummaryPage> ListProposalSummariesAsync(string kind, string? afterPackageId, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(limit));
        var filter = afterPackageId is null
            ? TableClient.CreateQueryFilter($"PartitionKey eq {kind}")
            : TableClient.CreateQueryFilter($"PartitionKey eq {kind} and RowKey gt {afterPackageId}");
        var items = new List<ProposalSummary>(limit);
        await foreach (var row in table.QueryAsync<TableEntity>(filter, maxPerPage: limit + 1,
            select: ["RowKey", "Timestamp", "UpdatedUtc", "CurrentRevision", "Approved"], cancellationToken: ct))
        {
            if (items.Count == limit) return new(items, items[^1].PackageId);
            items.Add(new(row.RowKey, row.GetInt32("CurrentRevision"), row.GetBoolean("Approved"),
                row.GetDateTimeOffset("UpdatedUtc") ?? DateTimeOffset.MinValue, row.ETag.ToString()));
        }
        return new(items, null);
    }

    public async Task<IReadOnlyList<VersionedOperation>> ListAsync(string kind, DateTimeOffset since, CancellationToken ct = default)
    {
        var rows = new List<VersionedOperation>();
        await foreach (var entity in table.QueryAsync<TableEntity>(
            TableClient.CreateQueryFilter($"PartitionKey eq {kind} and UpdatedUtc ge {since}"), cancellationToken: ct))
            rows.Add(Read(entity));
        return rows.OrderByDescending(r => r.Document.UpdatedUtc).ToArray();
    }

    private static VersionedOperation Read(TableEntity entity) => new(
        new OperationDocument(entity.PartitionKey, entity.RowKey, entity.GetString("Payload") ?? "{}",
            entity.GetDateTimeOffset("UpdatedUtc") ?? DateTimeOffset.MinValue), entity.ETag.ToString());
}
