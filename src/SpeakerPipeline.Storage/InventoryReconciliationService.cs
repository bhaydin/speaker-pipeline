using System.Text.Json;
using Azure.Data.Tables;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage;

internal sealed class InventoryReconciliationService(TableServiceClient tables, IMaintenanceStore maintenance, IOptions<StorageOptions> options, TimeProvider clock) : IInventoryReconciliationService
{
    private sealed record Work(InventoryChange Change, TableEntity? Live, MaintenanceEntity? Before, bool AlreadyDone, bool NeverApplied);

    public async Task<InventoryResult> ExecuteAsync(InventoryRequest request, CancellationToken ct = default)
    {
        var snapshot = request.Snapshot;
        var plan = request.Plan;
        if (!options.Value.OpportunitiesEnabled || !snapshot.WritersFrozen || snapshot.Version != 2 ||
            !InventoryPlan.IsHash(plan.WorkbookHash) || !InventoryPlan.IsHash(plan.ReviewChecksum) || request.PlanHash != plan.Fingerprint() ||
            snapshot.Checksum != plan.SnapshotChecksum || MaintenanceIntegrity.SnapshotChecksum(snapshot) != snapshot.Checksum)
            throw new ArgumentException("A matching immutable plan and complete frozen opportunity snapshot are required.");
        if (snapshot.Target.TableEndpoint != maintenance.Target.TableEndpoint ||
            !snapshot.Target.TableNames.OrderBy(p => p.Key).SequenceEqual(maintenance.Target.TableNames.OrderBy(p => p.Key)) ||
            !snapshot.Tables.Keys.Order().SequenceEqual(maintenance.Target.TableNames.Keys.Order()) ||
            !snapshot.Target.TableNames.TryGetValue("Opportunities", out var physical) || physical != options.Value.OpportunitiesTableName)
            throw new ArgumentException("Snapshot belongs to a different data target or is incomplete.");
        if (plan.Changes.Select(c => c.Slug).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Changes.Length ||
            plan.Changes.Select(c => c.SourceRow).Distinct().Count() != plan.Changes.Length)
            throw new ArgumentException("Each source row and target edition must be resolved exactly once.");
        var baseline = InventoryPlan.ReadOpportunities(snapshot);
        foreach (var change in plan.Changes)
            change.Project(baseline.GetValueOrDefault(change.Slug));
        if (!request.Apply) return await ProcessAsync(request, ct);
        await using var lease = await maintenance.AcquireLockAsync(ct);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        lease.EnsureHeld();
        await maintenance.ArchiveSnapshotRestoreAsync(snapshot, linked.Token);
        return await ProcessAsync(request, linked.Token);
    }

    private async Task<InventoryResult> ProcessAsync(InventoryRequest request, CancellationToken ct)
    {
        var table = tables.GetTableClient(options.Value.OpportunitiesTableName);
        var submissions = tables.GetTableClient(options.Value.SubmissionsTableName);
        var applyId = "history-inventory-" + request.PlanHash;
        var restoreId = applyId + "-restore";
        var markerBefore = request.Snapshot.Tables["Opportunities"].Single(e => e.PartitionKey == "__migration" && e.RowKey == "ready");
        var marker = await table.GetEntityIfExistsAsync<TableEntity>("__migration", "ready", cancellationToken: ct);
        if (!marker.HasValue || !SameVersion(markerBefore, marker.Value))
            throw new InvalidOperationException("Live opportunity authority differs from the frozen snapshot.");
        var before = request.Snapshot.Tables["Opportunities"].Where(e => e.RowKey == "current").ToDictionary(e => e.PartitionKey);
        var live = new Dictionary<string, TableEntity>(StringComparer.Ordinal);
        await foreach (var row in table.QueryAsync<TableEntity>("RowKey eq 'current'", cancellationToken: ct)) live.Add(row.PartitionKey, row);
        var work = new List<Work>();
        foreach (var change in request.Plan.Changes)
        {
            var original = before.GetValueOrDefault(change.Slug);
            var current = live.GetValueOrDefault(change.Slug);
            var appliedResponse = await table.GetEntityIfExistsAsync<TableEntity>(change.Slug, applyId, cancellationToken: ct);
            var restoredResponse = await table.GetEntityIfExistsAsync<TableEntity>(change.Slug, restoreId, cancellationToken: ct);
            var applied = appliedResponse.HasValue ? appliedResponse.Value : null;
            var restored = restoredResponse.HasValue ? restoredResponse.Value : null;
            if (restored is not null && !request.Restore)
                throw new InvalidOperationException("This import has been restored. Generate a fresh preview to reapply.");
            bool done = request.Restore ? restored is not null : applied is not null;
            var receipt = restored ?? applied;
            if (receipt is not null)
            {
                if (receipt.GetString("SourceFingerprint") != change.SourceFingerprint ||
                    receipt.GetString("ResultVersion") != (current is null ? null : OpportunityRepository.Read(current).ETag))
                    throw new InvalidOperationException("An imported edition changed after the recorded operation.");
            }
            else if (!request.Restore && !SameVersion(original, current))
                throw new InvalidOperationException("An affected edition changed after the snapshot.");
            if (request.Restore && !done && applied is not null && original is null)
            {
                await foreach (var _ in submissions.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {change.Slug}"), maxPerPage: 1, select: ["RowKey"], cancellationToken: ct))
                    throw new InvalidOperationException("The created edition now has submissions. Retain it for manual review.");
            }
            work.Add(new(change, current, original, done, request.Restore && applied is null));
        }

        if (!request.Restore)
        {
            // A newly discovered alias outside the selected changes can invalidate an edition match.
            var targets = request.Plan.Changes.Select(c => c.Slug).ToHashSet();
            if (live.Keys.Union(before.Keys).Any(k => !targets.Contains(k) && !SameVersion(before.GetValueOrDefault(k), live.GetValueOrDefault(k))))
                throw new InvalidOperationException("The edition inventory changed since preview. Recheck the matches.");
        }
        var pending = work.Where(w => !w.AlreadyDone && !w.NeverApplied).ToList();
        if (request.Apply)
        {
            foreach (var item in pending)
            {
                ct.ThrowIfCancellationRequested();
                await WriteAsync(table, request, request.Restore ? restoreId : applyId, item, ct);
            }
        }
        return new(request.PlanHash, request.Restore, request.Apply, pending.Count, work.Count(w => w.AlreadyDone), work.Count(w => w.NeverApplied));
    }

    private static bool SameVersion(MaintenanceEntity? before, TableEntity? current)
        => before is null ? current is null : current is not null && current.ETag.ToString() == before.ETag &&
            MaintenanceIntegrity.EntityChecksum(MaintenanceRawMapping.FromEntity(current)) == MaintenanceIntegrity.EntityChecksum(before);

    private async Task WriteAsync(TableClient table, InventoryRequest request, string auditId, Work work, CancellationToken ct)
    {
        var change = work.Change;
        var current = work.Live is null ? null : OpportunityRepository.Read(work.Live);
        OpportunityRecord? result;
        TableTransactionAction action;
        if (request.Restore && work.Before is null)
        {
            result = null;
            action = new(TableTransactionActionType.Delete, work.Live!, work.Live!.ETag);
        }
        else
        {
            var original = request.Restore ? MaintenanceRawMapping.ToEntity(work.Before!) : work.Live ?? new TableEntity(change.Slug, "current");
            if (request.Restore) original.ETag = new Azure.ETag(work.Before!.ETag);
            result = request.Restore ? OpportunityRepository.Read(original) : change.Project(current);
            result = result with { ETag = $"\"{Guid.NewGuid():N}\"", ScoringInputRevision = (current?.ScoringInputRevision ?? 0) + 1 };
            var updated = OpportunityRepository.Write(original, result);
            action = work.Live is null ? new(TableTransactionActionType.Add, updated)
                : new(TableTransactionActionType.UpdateReplace, updated, work.Live.ETag);
        }
        var history = new OpportunityHistoryEntry
        {
            Id = auditId, Kind = request.Restore ? "InventoryRestore" : "InventoryImport", AtUtc = clock.GetUtcNow(), Actor = "migration",
            EventSlug = change.Slug, EventName = (result ?? current)!.Event.Name, Status = result?.Status,
            Reason = request.Restore ? "Restored the reviewed pre-import state." : change.Evidence
        };
        var audit = new TableEntity(change.Slug, auditId) { ["Kind"] = "History", ["IsFeedback"] = false, ["SourceFingerprint"] = change.SourceFingerprint };
        if (!request.Restore && InventoryChange.OrganizerFactsFingerprint(change.VerifiedCfp, change.EditionDates, change.SubmissionUrl, change.Classification) is { } facts)
            audit["OrganizerFactsFingerprint"] = facts;
        if (result is not null) audit["ResultVersion"] = result.ETag;
        OpportunityRepository.WritePayload(audit, "Json", JsonSerializer.Serialize(history, OpportunityRepository.Json));
        await table.SubmitTransactionAsync([action, new(TableTransactionActionType.Add, audit)], ct);
    }
}
