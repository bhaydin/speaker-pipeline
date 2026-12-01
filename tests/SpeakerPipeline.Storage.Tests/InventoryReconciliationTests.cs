using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;
using SpeakerPipeline.Storage;

namespace SpeakerPipeline.Storage.Tests;

public sealed class InventoryReconciliationTests
{
    [MaintenanceAzuriteFact]
    public async Task Frozen_import_resumes_a_partial_write_replays_once_and_restores_only_changed_editions()
    {
        var connection = Environment.GetEnvironmentVariable("PIPELINE_AZURITE_CONNECTION_STRING")!;
        var tables = new TableServiceClient(connection);
        var blobs = new BlobServiceClient(connection);
        Assert.True(tables.Uri.IsLoopback && blobs.Uri.IsLoopback);
        var suffix = Guid.NewGuid().ToString("n");
        var target = new MaintenanceTarget
        {
            TableEndpoint = tables.Uri.AbsoluteUri.TrimEnd('/'),
            TableNames = MaintenanceIntegrity.TableNames.Append("Opportunities").ToDictionary(n => n, n => n + suffix)
        };
        var container = blobs.GetBlobContainerClient("inventory" + suffix);
        var maintenance = new AzureMaintenanceStore(tables, container, target);
        var options = Options.Create(new StorageOptions { OpportunitiesEnabled = true, OpportunitiesTableName = target.TableNames["Opportunities"], SubmissionsTableName = target.TableNames["Submissions"] });
        var table = tables.GetTableClient(options.Value.OpportunitiesTableName);
        var repo = new OpportunityRepository(table, TimeProvider.System);
        var service = new InventoryReconciliationService(tables, maintenance, options, TimeProvider.System);
        try
        {
            await maintenance.InitializeLocalRestoreAsync(default);
            await table.AddEntityAsync(new TableEntity("__migration", "ready") { ["SnapshotChecksum"] = "verified" });
            var prior = await repo.UpsertFactsAsync(Event("existing"));
            var unrelated = await repo.UpsertFactsAsync(Event("unrelated"));
            var snapshot = await new PipelineMaintenanceService(maintenance).ExportAsync(true);
            var rank = Change("existing") with { ExpectedVersion = prior.ETag, OwnerPriority = 1 };
            var addition = Change("new") with { Create = Event("new"), OwnerStatus = OpportunityStatus.NotPursuing, DecisionReason = "Owner pass." };
            var plan = new InventoryPlan(InventoryPlan.Hash("workbook"), snapshot.Checksum, [rank, addition], InventoryPlan.Hash("review"));
            var request = new InventoryRequest(plan, plan.Fingerprint(), snapshot, Restore: false, Apply: false);
            Assert.Equal(2, (await service.ExecuteAsync(request)).Changed);
            Assert.Null(await repo.GetAsync("new"));
            await Assert.ThrowsAsync<ArgumentException>(() => service.ExecuteAsync(request with { Plan = plan with { WorkbookHash = InventoryPlan.Hash("other") } }));

            var writes = request with { Apply = true };
            var interruption = new InventoryReconciliationService(tables, maintenance, options, new InterruptSecondWrite());
            await Assert.ThrowsAsync<OperationCanceledException>(() => interruption.ExecuteAsync(writes));
            Assert.Equal(1, (await repo.GetAsync("existing"))!.OwnerPriority);
            Assert.Null(await repo.GetAsync("new"));
            var resume = await service.ExecuteAsync(writes);
            Assert.Equal(1, resume.Changed);
            Assert.Equal(1, resume.PreviouslyCompleted);
            Assert.Equal(2, (await service.ExecuteAsync(writes)).PreviouslyCompleted);
            var created = await repo.GetAsync("new");
            Assert.Equal(OpportunityStatus.NotPursuing, created!.Status);
            Assert.False(created.DoNotResurface);
            Assert.Single(await repo.GetHistoryAsync("existing"), r => r.Kind == "InventoryImport");

            var restore = writes with { Restore = true };
            var submissions = tables.GetTableClient(options.Value.SubmissionsTableName);
            await submissions.AddEntityAsync(new TableEntity("new", "talk"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(restore));
            Assert.Equal(1, (await repo.GetAsync("existing"))!.OwnerPriority);
            await submissions.DeleteEntityAsync("new", "talk");
            Assert.Equal(2, (await service.ExecuteAsync(restore)).Changed);
            Assert.Equal(2, (await service.ExecuteAsync(restore)).PreviouslyCompleted);
            Assert.Null(await repo.GetAsync("new"));
            var restored = await repo.GetAsync("existing");
            Assert.Null(restored!.OwnerPriority);
            Assert.NotEqual(prior.ETag, restored.ETag);
            Assert.Equal(unrelated.ETag, (await repo.GetAsync("unrelated"))!.ETag);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(writes));

            var fresh = await new PipelineMaintenanceService(maintenance).ExportAsync(true);
            var stalePlan = new InventoryPlan(InventoryPlan.Hash("other"), fresh.Checksum, [rank with { ExpectedVersion = restored.ETag }], InventoryPlan.Hash("review"));
            await repo.ApplyActionAsync("existing", new() { Action = OpportunityAction.SaveNotes, Note = "later", IdempotencyKey = "later" }, restored.ETag, "owner");
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(new(stalePlan, stalePlan.Fingerprint(), fresh, false, true)));
            Assert.Equal("later", (await repo.GetAsync("existing"))!.UserNotes);
        }
        finally
        {
            foreach (var name in target.TableNames.Values) await tables.DeleteTableAsync(name);
            await container.DeleteIfExistsAsync();
        }
    }

    private static EventRecord Event(string slug) => new() { Slug = slug, Name = slug, EventType = EventType.Conference, Priority = Priority.NA, Category = EventCategory.Monitor };
    private static InventoryChange Change(string slug) => new(slug, InventoryPlan.Hash(slug), slug, null, "Workbook history", null, null, null, null, null, null, null, null);
    private sealed class InterruptSecondWrite : TimeProvider
    {
        private int calls;
        public override DateTimeOffset GetUtcNow() => ++calls == 2 ? throw new OperationCanceledException() : DateTimeOffset.UtcNow;
    }
}
