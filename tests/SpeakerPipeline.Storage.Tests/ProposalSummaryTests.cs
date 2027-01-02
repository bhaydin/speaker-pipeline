using Azure.Data.Tables;
using SpeakerPipeline.Core;
using SpeakerPipeline.Storage;

namespace SpeakerPipeline.Storage.Tests;

public sealed class ProposalSummaryTests
{
    [MaintenanceAzuriteFact]
    public async Task Projection_shares_the_head_version_and_keyset_pages_include_legacy_heads()
    {
        var tables = new TableServiceClient(Environment.GetEnvironmentVariable("PIPELINE_AZURITE_CONNECTION_STRING"));
        Assert.True(tables.Uri.IsLoopback);
        var table = tables.GetTableClient("P" + Guid.NewGuid().ToString("n"));
        await table.CreateAsync();
        try
        {
            var store = new OperationsRepository(table);
            const string kind = "planning-proposals-fictional";
            OperationDocument Head(string id) => new(kind, id, "private draft", DateTimeOffset.UtcNow);
            await store.SaveAsync(Head("c"));
            await store.SaveAsync(Head("all") with { Kind = "other" });
            await store.SaveProposalAsync(Head("b"), 1, false, null, default);
            var original = await store.SaveProposalAsync(Head("a"), 1, false, null, default);
            var updated = await store.SaveProposalAsync(Head("a"), 2, true, original!.Version, default);
            Assert.NotNull(updated);
            Assert.Null(await store.SaveProposalAsync(Head("a"), 3, false, original.Version, default));
            var first = await store.ListProposalSummariesAsync(kind, null, 2, default);
            Assert.Equal("b", first.NextAfterPackageId);
            Assert.Equal(["a", "b"], first.Items.Select(x => x.PackageId));
            Assert.Equal(2, first.Items[0].CurrentRevision);
            Assert.True(first.Items[0].Approved);
            Assert.Equal(updated.Version, first.Items[0].ETag);
            Assert.False(first.Items[1].Approved);
            var next = await store.ListProposalSummariesAsync(kind, first.NextAfterPackageId, 2, default);
            Assert.Null(next.NextAfterPackageId);
            var legacy = Assert.Single(next.Items);
            Assert.Equal("c", legacy.PackageId);
            Assert.Null(legacy.CurrentRevision);
            Assert.Null(legacy.Approved);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListProposalSummariesAsync(kind, null, 11, default));
        }
        finally { await table.DeleteAsync(); }
    }
}
