using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using SpeakerPipeline.Core;
using SpeakerPipeline.Storage;

namespace SpeakerPipeline.Storage.Tests;

public sealed class PlanningSubmissionTests
{
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    }

    private sealed class ProposalProbe : IPlanningProposalValidator
    {
        public int Calls { get; private set; }
        public Task ValidateAsync(string eventSlug, PlanningSubmissionRequest request, string resolvedSlug,
            string? mappedCatalogId, CancellationToken ct)
        {
            Assert.Null(request.ExpectedSubmissionETag);
            Assert.Equal("rivers", resolvedSlug);
            Assert.Equal("river-history", mappedCatalogId);
            Calls++;
            return Task.CompletedTask;
        }
    }

    [MaintenanceAzuriteFact]
    public async Task Planning_creates_and_maps_once_and_preserves_distinct_confirmed_proposals()
    {
        var tables = new TableServiceClient(Environment.GetEnvironmentVariable("PIPELINE_AZURITE_CONNECTION_STRING"));
        Assert.True(tables.Uri.IsLoopback);
        var suffix = Guid.NewGuid().ToString("n");
        var opportunities = tables.GetTableClient("O" + suffix);
        var submissions = tables.GetTableClient("S" + suffix);
        var talkTable = tables.GetTableClient("T" + suffix);
        var catalogTable = tables.GetTableClient("C" + suffix);
        await Task.WhenAll(opportunities.CreateAsync(), submissions.CreateAsync(), talkTable.CreateAsync(), catalogTable.CreateAsync());
        try
        {
            var clock = new FixedClock();
            var talks = new TalkRepository(talkTable, NullLogger<TalkRepository>.Instance);
            var catalog = new CatalogRepository(catalogTable);
            var source = new CatalogSource("fictional", "sample", "revision", "hash");
            var snapshot = new CatalogSnapshot
            {
                GenerationId = Guid.NewGuid().ToString("N"),
                Talks = [new() { TalkId = "river-history", CurrentVersionId = "first", Title = "River history", Source = source }],
                Versions = [new() { TalkId = "river-history", VersionId = "first", Title = "River history", Source = source }]
            };
            await catalog.PublishAsync(new(snapshot, null));
            var reviewed = snapshot with { GenerationId = Guid.NewGuid().ToString("N"),
                LegacyTalkAliases = new Dictionary<string, string> { ["legacy"] = "river-history" } };
            await catalog.PublishAsync(new(reviewed, snapshot.GenerationId));
            var legacy = new TalkRepository(talkTable, NullLogger<TalkRepository>.Instance, catalog);
            await Assert.ThrowsAsync<OpportunityConflictException>(() => legacy.UpsertAsync(new()
                { Slug = "other", CanonicalTitle = "Other", Lane = Lane.AgentOps, CatalogTalkId = "river-history" }));
            var register = new PlanningTalkService(talkTable, talks, catalog, clock);
            var rejected = await Assert.ThrowsAsync<PlanningTalkMatchException>(() => register.RegisterAsync(new()
                { Operation = PlanningTalkOperation.Create, IdempotencyKey = "conflicting", TalkSlug = "other", CanonicalTitle = "Other",
                    CatalogTalkId = "river-history", ExpectedGenerationId = reviewed.GenerationId }, null, "owner", default));
            Assert.Equal("legacy", Assert.Single(rejected.Slugs));
            Assert.Empty(await legacy.GetAllAsync());
            snapshot = snapshot with { GenerationId = Guid.NewGuid().ToString("N") };
            await catalog.PublishAsync(new(snapshot, reviewed.GenerationId));
            var create = new PlanningTalkRequest { Operation = PlanningTalkOperation.Create, IdempotencyKey = "create",
                TalkSlug = "rivers", CanonicalTitle = "Rivers" };
            var created = await register.RegisterAsync(create, null, "owner", default);
            Assert.Equal(Lane.Unclassified, created.Lane);
            Assert.Equal(created, await register.RegisterAsync(create, null, "owner", default));
            await Assert.ThrowsAsync<ArgumentException>(() => register.RegisterAsync(create, null, "other", default));
            await Assert.ThrowsAsync<ArgumentException>(() => register.RegisterAsync(create with { CanonicalTitle = "Other" }, null, "owner", default));
            await Assert.ThrowsAsync<OpportunityConflictException>(() => register.RegisterAsync(create with { IdempotencyKey = "overwrite" }, null, "owner", default));
            var matching = create with { TalkSlug = "different", CanonicalTitle = "River history" };
            await Assert.ThrowsAsync<PlanningTalkMatchException>(() => register.RegisterAsync(matching, null, "owner", default));
            await register.RegisterAsync(matching with { ConfirmDistinct = true }, null, "owner", default);
            var map = new PlanningTalkRequest { Operation = PlanningTalkOperation.Map, IdempotencyKey = "map", TalkSlug = "rivers",
                CatalogTalkId = "river-history", ExpectedGenerationId = snapshot.GenerationId };
            var before = (await talks.GetAsync("rivers"))!;
            await Assert.ThrowsAsync<OpportunityConflictException>(() => register.RegisterAsync(map, "stale", "owner", default));
            await Assert.ThrowsAsync<OpportunityConflictException>(() => register.RegisterAsync(map with { ExpectedGenerationId = "stale" }, before.ETag, "owner", default));
            // Simulate an interrupted old two-phase writer, followed by a failed atomic write.
            var hash = OpportunityRepository.Hash("river-history");
            await talkTable.AddEntityAsync(new TableEntity("planning-links", hash) { ["Fingerprint"] = "abandoned", ["Slug"] = "rivers" });
            var duplicate = new TableEntity("talks", "rivers") { ["CatalogTalkId"] = "river-history" };
            var failure = await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(() =>
                TalkRepository.WriteAsync(talkTable, duplicate, null, "river-history", default));
            Assert.Equal(409, failure.Status);
            Assert.False((await talkTable.GetEntityIfExistsAsync<TableEntity>("talks", "~catalog-link-" + hash)).HasValue);
            await talks.UpsertAsync(before with { CanonicalTitle = "Updated rivers" });
            var stale = await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(() =>
                TalkRepository.WriteAsync(talkTable, duplicate, new Azure.ETag(before.ETag!), "river-history", default));
            Assert.Equal(412, stale.Status);
            Assert.False((await talkTable.GetEntityIfExistsAsync<TableEntity>("talks", "~catalog-link-" + hash)).HasValue);
            before = (await talks.GetAsync("rivers"))!;
            Assert.Null(before.CatalogTalkId);
            var mappings = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => register.RegisterAsync(map, before.ETag, "owner", default)));
            Assert.Equal(mappings[0], mappings[1]);
            Assert.Null(await talks.GetAsync("~catalog-link-" + hash));
            var linked = (await talks.GetAsync("rivers"))!;
            await Assert.ThrowsAsync<OpportunityConflictException>(() => talks.UpsertAsync(linked with { CatalogTalkId = "different" }));
            await Assert.ThrowsAsync<OpportunityConflictException>(() => talks.UpsertAsync(linked with { Slug = "copy", ETag = null }));
            await talks.UpsertAsync(linked with { CanonicalTitle = "Rivers revised", CatalogTalkId = null });
            Assert.Equal("river-history", (await talks.GetAsync("rivers"))!.CatalogTalkId);
            Assert.Equal(mappings[0], await register.RegisterAsync(map, before.ETag, "owner", default));
            await Assert.ThrowsAsync<ArgumentException>(() => register.RegisterAsync(map, before.ETag, "other", default));
            await Assert.ThrowsAsync<ArgumentException>(() => register.RegisterAsync(map, linked.ETag, "owner", default));
            Assert.Equal(created, await register.RegisterAsync(create, null, "owner", default));
            Assert.Equal("owner", (await talkTable.GetEntityAsync<TableEntity>("talks", "rivers")).Value.GetString("PlanningMapActor"));
            Assert.Equal(2, (await talks.GetAllAsync()).Count);
            var board = new OpportunityRepository(opportunities, clock);
            var records = new SubmissionRepository(submissions, NullLogger<SubmissionRepository>.Instance);
            var proposals = new ProposalProbe();
            var service = new PlanningSubmissionService(opportunities, submissions, board, records, talks, catalog, clock, proposals);
            var edition = await board.UpsertFactsAsync(new() { Slug = "fictional", Name = "Fictional",
                Category = EventCategory.Monitor, Priority = Priority.Medium, EventType = EventType.Conference });
            var lineage = new SubmissionLineage("river-history", "first", snapshot.GenerationId, "approved:proposal-a:1", "Workshop, 45 min",
                "Date", "Receipt", PrivateFormSelections: "Private contact", ProvisionalCandidate: 1);
            var first = new PlanningSubmissionRequest { SubmissionId = "a", IdempotencyKey = "a", TalkSlug = "river-history",
                Status = SubmissionStatus.Submitted, TalkTitleUsed = "River history", AbstractUsed = "Exact proposal",
                SubmittedOnUtc = clock.GetUtcNow().UtcDateTime.Date, Lineage = lineage };
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, first with { Lineage = lineage with { CatalogVersionId = "missing" } }, edition.ETag, "owner"));
            var saved = await service.RecordAsync(edition.Slug, first, edition.ETag, "owner");
            var remaining = await service.ReconcileAsync(edition.Slug, ["a", "b"], default);
            Assert.Equal(["b"], remaining.Missing);
            var second = first with { SubmissionId = "b", IdempotencyKey = "b", Lineage = lineage with { ProposalRevision = "approved:proposal-b:1" } };
            var racing = new PlanningSubmissionService(opportunities, submissions, board, new ChangeDuringReconcile(records,
                () => service.RecordAsync(edition.Slug, second, remaining.ETag, "owner")), talks, catalog, clock);
            await Assert.ThrowsAsync<OpportunityConflictException>(() => racing.ReconcileAsync(edition.Slug, ["a", "b"], default));
            var savedSecond = await service.RecordAsync(edition.Slug, second, remaining.ETag, "owner");
            Assert.Empty((await service.ReconcileAsync(edition.Slug, ["a", "b"], default)).Missing);
            var outcome = first with { IdempotencyKey = "update-a", ExpectedSubmissionETag = saved.Submission.ETag,
                TalkSlug = "rivers", Status = SubmissionStatus.Accepted, TalkTitleUsed = null, AbstractUsed = null };
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, outcome with { Lineage = second.Lineage }, savedSecond.Opportunity.ETag, "owner"));
            var accepted = await service.RecordAsync(edition.Slug, outcome, savedSecond.Opportunity.ETag, "owner");
            Assert.Equal(2, proposals.Calls);
            Assert.Equal(first.TalkTitleUsed, accepted.Submission.TalkTitleUsed);
            Assert.Equal(first.AbstractUsed, accepted.Submission.AbstractUsed);
            Assert.Equal(lineage, accepted.Submission.Lineage);
            await Assert.ThrowsAsync<OpportunityConflictException>(() => records.UpsertAsync(saved.Submission with { Notes = "Stale reminder" }));
            await Assert.ThrowsAsync<OpportunityConflictException>(() => records.UpsertAsync(accepted.Submission with { ETag = null, Notes = "Blind edit" }));
            await Assert.ThrowsAsync<OpportunityConflictException>(() => records.UpsertAsync(accepted.Submission with { AbstractUsed = "Altered" }));
            await records.UpsertAsync(accepted.Submission with { Lineage = null, Notes = "Legacy reminder" });
            Assert.Equal(lineage, (await records.GetAsync(edition.Slug, "a"))!.Lineage);
            Assert.Equal(SubmissionStatus.Accepted, (await records.GetAsync(edition.Slug, "a"))!.Status);
            Assert.Equal(SubmissionStatus.Submitted, (await records.GetAsync(edition.Slug, "b"))!.Status);
        }
        finally { await Task.WhenAll(submissions.DeleteAsync(), opportunities.DeleteAsync(), talkTable.DeleteAsync(), catalogTable.DeleteAsync()); }
    }

    [MaintenanceAzuriteFact]
    public async Task Concurrent_legacy_claims_allow_only_one_slug_for_a_catalog_identity()
    {
        var tables = new TableServiceClient(Environment.GetEnvironmentVariable("PIPELINE_AZURITE_CONNECTION_STRING"));
        Assert.True(tables.Uri.IsLoopback);
        var table = tables.GetTableClient("T" + Guid.NewGuid().ToString("n"));
        await table.CreateAsync();
        try
        {
            var talks = new TalkRepository(table, NullLogger<TalkRepository>.Instance);
            async Task<Exception?> Claim(string slug) => await Record.ExceptionAsync(() =>
                talks.UpsertAsync(new() { Slug = slug, CanonicalTitle = slug, Lane = Lane.AgentOps, CatalogTalkId = "river-history" }));
            var results = await Task.WhenAll(Claim("rivers"), Claim("history"));
            Assert.Single(results, result => result is null);
            Assert.Single(results, result => result is OpportunityConflictException);
            var winner = Assert.Single(await talks.GetAllAsync());
            Assert.Equal("river-history", winner.CatalogTalkId);
            var claim = await table.GetEntityAsync<TableEntity>("talks", "~catalog-link-" + OpportunityRepository.Hash("river-history"));
            Assert.Equal(winner.Slug, claim.Value.GetString("PlanningLinkSlug"));
            var old = new TalkRecord { Slug = "~catalog-link-existing", CanonicalTitle = "Existing", Lane = Lane.AgentOps };
            await Assert.ThrowsAsync<OpportunityConflictException>(() => talks.UpsertAsync(old));
            await table.AddEntityAsync(Mapping.ToEntity(old));
            await talks.UpsertAsync(old with { CanonicalTitle = "Renamed" });
            Assert.Equal("Renamed", (await talks.GetAsync(old.Slug))!.CanonicalTitle);
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Interrupted_submission_resumes_and_multiple_talks_reconcile_with_owner_history()
    {
        var tables = new TableServiceClient(Environment.GetEnvironmentVariable("PIPELINE_AZURITE_CONNECTION_STRING"));
        Assert.True(tables.Uri.IsLoopback);
        var suffix = Guid.NewGuid().ToString("n");
        var opportunities = tables.GetTableClient("O" + suffix);
        var submissions = tables.GetTableClient("S" + suffix);
        var talksTable = tables.GetTableClient("T" + suffix);
        await Task.WhenAll(opportunities.CreateAsync(), submissions.CreateAsync(), talksTable.CreateAsync());
        try
        {
            var clock = new FixedClock();
            var board = new OpportunityRepository(opportunities, clock);
            var talks = new TalkRepository(talksTable, NullLogger<TalkRepository>.Instance);
            foreach (var slug in new[] { "rivers", "forests" })
                await talks.UpsertAsync(new() { Slug = slug, CanonicalTitle = slug, Lane = Lane.AgentOps, CatalogTalkId = $"catalog-{slug}" });
            var records = new SubmissionRepository(submissions, NullLogger<SubmissionRepository>.Instance);
            var service = new PlanningSubmissionService(opportunities, submissions, board, records, talks, null, clock);
            var interrupted = new PlanningSubmissionService(opportunities, submissions, board, new InterruptAfterSubmission(records),
                talks, null, clock);
            var edition = await board.UpsertFactsAsync(new() { Slug = "fictional-2027", Name = "Fictional Summit 2027",
                Category = EventCategory.Monitor, Priority = Priority.Medium, EventType = EventType.Conference });
            var request = new PlanningSubmissionRequest { IdempotencyKey = "first-submit", TalkSlug = "rivers", Status = SubmissionStatus.Submitted,
                TalkTitleUsed = "Tending rivers", AbstractUsed = "The submitted abstract", SubmittedOnUtc = new(2026, 12, 2, 18, 30, 0, TimeSpan.Zero) };
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, request with { TalkSlug = "unknown" }, edition.ETag, "owner"));
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, request with { AbstractUsed = null }, edition.ETag, "owner"));
            var tomorrow = clock.GetUtcNow().AddDays(1);
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, request with { SubmittedOnUtc = tomorrow }, edition.ETag, "owner"));
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, request with { DecisionReceivedUtc = tomorrow }, edition.ETag, "owner"));
            Assert.Empty(await records.GetForEventAsync(edition.Slug));
            await Assert.ThrowsAsync<IOException>(() => interrupted.RecordAsync(edition.Slug, request, edition.ETag, "owner"));
            var written = Assert.Single(await records.GetForEventAsync(edition.Slug));
            var partial = await service.ReconcileAsync(edition.Slug, [written.SubmissionId, "missing"], default);
            Assert.Equal(written.SubmissionId, partial.Pending);
            Assert.Empty(partial.Recorded);
            Assert.Equal(["missing"], partial.Missing);
            Assert.Equal("rivers-2026-12-02", written.SubmissionId);
            Assert.Null((await board.GetAsync(edition.Slug))!.RecordedSubmissionStatus);
            await board.ApplyActionAsync(edition.Slug, new() { Action = OpportunityAction.AppendNote, Note = "Owner edit", IdempotencyKey = "append" },
                edition.ETag, "owner");
            var next = request with { IdempotencyKey = "second-submit", TalkSlug = "catalog-forests", TalkTitleUsed = "Tending forests" };
            await Assert.ThrowsAsync<OpportunityConflictException>(() => service.RecordAsync(edition.Slug, next, edition.ETag, "owner"));
            var first = await service.RecordAsync(edition.Slug, request, edition.ETag, "owner");
            Assert.Equal(written.ETag, first.Submission.ETag);
            Assert.Equal(SubmissionStatus.Submitted, first.Opportunity.RecordedSubmissionStatus);
            Assert.Equal("Owner edit", first.Opportunity.UserNotes);

            var second = await service.RecordAsync(edition.Slug, next, first.Opportunity.ETag, "owner");
            Assert.Equal("forests", second.Submission.TalkSlug);
            var outcome = new PlanningSubmissionRequest { IdempotencyKey = "forest-outcome", TalkSlug = "forests",
                SubmissionId = second.Submission.SubmissionId, ExpectedSubmissionETag = second.Submission.ETag,
                Status = SubmissionStatus.Accepted, DecisionReceivedUtc = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero) };
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, outcome with { DecisionReceivedUtc = tomorrow }, second.Opportunity.ETag, "owner"));
            var accepted = await service.RecordAsync(edition.Slug, outcome, second.Opportunity.ETag, "owner");
            Assert.Equal(SubmissionStatus.Accepted, accepted.Opportunity.RecordedSubmissionStatus);
            Assert.Equal(second.Submission.AbstractUsed, accepted.Submission.AbstractUsed);
            Assert.Equal(second.Submission.TalkTitleUsed, accepted.Submission.TalkTitleUsed);
            Assert.Equal(second.Submission.SubmittedOnUtc, accepted.Submission.SubmittedOnUtc);
            var staleOutcome = outcome with { IdempotencyKey = "old-version", Status = SubmissionStatus.Rejected };
            await Assert.ThrowsAsync<OpportunityConflictException>(() => service.RecordAsync(edition.Slug, staleOutcome, accepted.Opportunity.ETag, "owner"));
            await Assert.ThrowsAsync<ArgumentException>(() => service.RecordAsync(edition.Slug, outcome, second.Opportunity.ETag, "different-owner"));
            var duplicate = request with { SubmissionId = "another-id", IdempotencyKey = "duplicate-talk" };
            await Assert.ThrowsAsync<OpportunityConflictException>(() => service.RecordAsync(edition.Slug, duplicate, accepted.Opportunity.ETag, "owner"));
            var replay = await service.RecordAsync(edition.Slug, request, edition.ETag, "owner");
            Assert.Equal(first.Opportunity.ETag, replay.Opportunity.ETag);
            Assert.Equal(accepted.Opportunity.ETag, (await board.GetAsync(edition.Slug))!.ETag);
            Assert.Equal(2, (await records.GetForEventAsync(edition.Slug)).Count);
            Assert.Equal(3, (await board.GetHistoryAsync(edition.Slug)).Count(e => e.Kind == "Submission" && e.Actor == "owner"));

            var racing = new PlanningSubmissionService(opportunities, submissions, board, new ChangeDuringPrepare(records), talks, null, clock);
            var race = staleOutcome with { ExpectedSubmissionETag = accepted.Submission.ETag, IdempotencyKey = "concurrent-update" };
            await Assert.ThrowsAsync<OpportunityConflictException>(() => racing.RecordAsync(edition.Slug, race, accepted.Opportunity.ETag, "owner"));
            var latest = await records.GetAsync(edition.Slug, accepted.Submission.SubmissionId);
            Assert.Equal(SubmissionStatus.InReview, latest!.Status);
            var corrected = await service.RecordAsync(edition.Slug, race with { IdempotencyKey = "corrected-update", ExpectedSubmissionETag = latest.ETag },
                accepted.Opportunity.ETag, "owner");
            Assert.Equal(SubmissionStatus.Rejected, corrected.Submission.Status);
            Assert.Equal(SubmissionStatus.Submitted, corrected.Opportunity.RecordedSubmissionStatus); // the first talk is still in flight
        }
        finally { await Task.WhenAll(submissions.DeleteAsync(), opportunities.DeleteAsync(), talksTable.DeleteAsync()); }
    }

    [MaintenanceAzuriteFact]
    public async Task Interrupted_command_cannot_claim_a_later_legacy_edit_even_when_an_old_writer_retains_its_marker()
    {
        var tables = new TableServiceClient(Environment.GetEnvironmentVariable("PIPELINE_AZURITE_CONNECTION_STRING"));
        Assert.True(tables.Uri.IsLoopback);
        var suffix = Guid.NewGuid().ToString("n");
        var opportunities = tables.GetTableClient("O" + suffix);
        var submissions = tables.GetTableClient("S" + suffix);
        var talkTable = tables.GetTableClient("T" + suffix);
        await Task.WhenAll(opportunities.CreateAsync(), submissions.CreateAsync(), talkTable.CreateAsync());
        try
        {
            var clock = new FixedClock();
            var board = new OpportunityRepository(opportunities, clock);
            var talks = new TalkRepository(talkTable, NullLogger<TalkRepository>.Instance);
            var records = new SubmissionRepository(submissions, NullLogger<SubmissionRepository>.Instance);
            var service = new PlanningSubmissionService(opportunities, submissions, board, records, talks, null, clock);
            var interrupted = new PlanningSubmissionService(opportunities, submissions, board, new InterruptAfterSubmission(records), talks, null, clock);
            await talks.UpsertAsync(new() { Slug = "rivers", CanonicalTitle = "Rivers", Lane = Lane.AgentOps });
            foreach (var oldWriter in new[] { false, true })
            {
                var edition = await board.UpsertFactsAsync(new() { Slug = oldWriter ? "older-writer" : "legacy-api", Name = "Fictional Summit",
                    Category = EventCategory.Monitor, Priority = Priority.Medium, EventType = EventType.Conference });
                var request = new PlanningSubmissionRequest { IdempotencyKey = "pending-submit", TalkSlug = "rivers", Status = SubmissionStatus.Accepted,
                    TalkTitleUsed = "Rivers", AbstractUsed = "Rivers in winter", SubmittedOnUtc = clock.GetUtcNow().AddHours(5),
                    DecisionReceivedUtc = clock.GetUtcNow().UtcDateTime.Date };
                await Assert.ThrowsAsync<IOException>(() => interrupted.RecordAsync(edition.Slug, request, edition.ETag, "owner"));
                var original = Assert.Single(await records.GetForEventAsync(edition.Slug));
                if (oldWriter)
                {
                    var changes = new TableEntity(edition.Slug, original.SubmissionId) { ["AbstractUsed"] = "Newly corrected abstract" };
                    await submissions.UpdateEntityAsync(changes, new Azure.ETag(original.ETag!), TableUpdateMode.Merge);
                }
                else
                {
                    await records.UpsertAsync(original with { Status = SubmissionStatus.Rejected });
                }
                var actual = (await submissions.GetEntityAsync<TableEntity>(edition.Slug, original.SubmissionId)).Value;
                Assert.Equal(oldWriter, !string.IsNullOrEmpty(actual.GetString("AppliedPlanningSubmission")));
                await Assert.ThrowsAsync<OpportunityConflictException>(() => service.RecordAsync(edition.Slug, request, edition.ETag, "owner"));
                await Assert.ThrowsAsync<OpportunityConflictException>(() => service.RecordAsync(edition.Slug, request, edition.ETag, "owner"));
                Assert.DoesNotContain(await board.GetHistoryAsync(edition.Slug), e => e.Kind == "Submission");
                var latest = await records.GetAsync(edition.Slug, original.SubmissionId);
                Assert.Equal(oldWriter ? "Newly corrected abstract" : "Rivers in winter", latest!.AbstractUsed);
                Assert.Equal(oldWriter ? SubmissionStatus.Accepted : SubmissionStatus.Rejected, latest.Status);
                Assert.Null((await board.GetAsync(edition.Slug))!.RecordedSubmissionStatus);
            }
        }
        finally { await Task.WhenAll(submissions.DeleteAsync(), opportunities.DeleteAsync(), talkTable.DeleteAsync()); }
    }

    // Simulate a worker interruption after writing the factual row, before it reconciles the board.
    private sealed class InterruptAfterSubmission(ISubmissionRepository inner) : ISubmissionRepository
    {
        public Task<SubmissionRecord?> GetAsync(string slug, string id, CancellationToken ct = default) => inner.GetAsync(slug, id, ct);
        public Task UpsertAsync(SubmissionRecord record, CancellationToken ct = default) => throw new NotSupportedException();
        public async Task<IReadOnlyList<SubmissionRecord>> GetForEventAsync(string slug, CancellationToken ct = default)
        {
            var rows = await inner.GetForEventAsync(slug, ct);
            return rows.Count > 0 ? throw new IOException("Simulated interruption") : rows;
        }
    }

    private sealed class ChangeDuringReconcile(ISubmissionRepository inner, Func<Task> write) : ISubmissionRepository
    {
        public Task<SubmissionRecord?> GetAsync(string slug, string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpsertAsync(SubmissionRecord record, CancellationToken ct = default) => throw new NotSupportedException();
        public async Task<IReadOnlyList<SubmissionRecord>> GetForEventAsync(string slug, CancellationToken ct = default)
        {
            var rows = await inner.GetForEventAsync(slug, ct);
            await write();
            return rows;
        }
    }

    private sealed class ChangeDuringPrepare(ISubmissionRepository inner) : ISubmissionRepository
    {
        public async Task<SubmissionRecord?> GetAsync(string slug, string id, CancellationToken ct = default)
        {
            var original = await inner.GetAsync(slug, id, ct);
            if (original is not null) await inner.UpsertAsync(original with { Status = SubmissionStatus.InReview }, ct);
            return original;
        }
        public Task UpsertAsync(SubmissionRecord record, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SubmissionRecord>> GetForEventAsync(string slug, CancellationToken ct = default) => inner.GetForEventAsync(slug, ct);
    }
}
