using Azure;
using Azure.Data.Tables;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage.Tests;

public sealed class PlanningLeadTests
{
    private static readonly PlanningLeadRequest Request = new("https://example.test/cfp", "Check travel dates.", null);
    private static EventRecord Facts(string slug) => new() { Slug = slug, Name = slug, EventType = EventType.Conference,
        Category = EventCategory.Monitor, Priority = Priority.NA };
    private static PreparedIngest Create(string slug) => new(new() { Status = IngestStatus.Created, Slug = slug, Message = "Created" }, Facts(slug), null);
    private static Task<PreparedIngest> MustReplay(CancellationToken ct) => throw new Exception("Unexpected second preparation");

    [MaintenanceAzuriteFact]
    public async Task Legacy_cutoff_cannot_silently_corrupt_a_standing_program()
    {
        var table = await CreateTable();
        try
        {
            var board = new OpportunityRepository(table, TimeProvider.System);
            var current = await board.UpsertFactsAsync(Facts("program") with
            {
                Route = EngagementRoute.StandingApplication, ReviewBy = new(2029, 1, 1), ReviewCadenceDays = 60
            });
            var legacy = Facts("program") with { ETag = current.ETag, CfpDeadline = DateTimeOffset.UtcNow.AddDays(30) };
            await Assert.ThrowsAsync<OpportunityConflictException>(() => board.UpsertFactsAsync(legacy));
            var updated = await board.UpsertFactsAsync(legacy with { Route = EngagementRoute.OpenCall });
            Assert.Null(updated.Event.ReviewBy);
            Assert.Null(updated.Event.ReviewCadenceDays);
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Reviewed_creation_cannot_retarget_another_intakes_edition()
    {
        var table = await CreateTable();
        try
        {
            var board = new OpportunityRepository(table, TimeProvider.System);
            var created = await board.RecordLeadAsync(Request, "first", "owner", _ => Task.FromResult(Create("maple-2028")));
            var request = Request with { RequiredNewSlug = "other-2028" };
            var proposed = Create("other-2028") with { Facts = Facts("other-2028") with { Name = "maple-2028" } };
            var conflict = await board.RecordLeadAsync(request, "second", "owner", _ => Task.FromResult(proposed));
            Assert.Equal(IngestStatus.NeedsReview, conflict.Ingest.Status);
            Assert.Equal("maple-2028", Assert.Single(conflict.Ingest.CandidateSlugs));
            Assert.Equal(created.ETag, (await board.GetAsync("maple-2028"))!.ETag);
            Assert.Single(await board.GetHistoryAsync("maple-2028"));
            Assert.Null(await board.GetAsync("other-2028"));
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Reviewed_creation_cannot_resume_a_competing_reservation_but_can_resume_its_own()
    {
        var table = await CreateTable();
        try
        {
            var interrupted = new OpportunityRepository(new InterruptEditionCommit(Connection, table.Name), TimeProvider.System);
            var board = new OpportunityRepository(table, TimeProvider.System);
            var first = Request with { RequiredNewSlug = "spring" };
            await Assert.ThrowsAsync<IOException>(() => interrupted.RecordLeadAsync(first, "first", "owner", _ => Task.FromResult(Dated("spring"))));
            var other = Request with { RequiredNewSlug = "another" };
            var overlap = await board.RecordLeadAsync(other, "other", "owner", _ => Task.FromResult(Dated("another")));
            Assert.Equal(IngestStatus.NeedsReview, overlap.Ingest.Status);
            Assert.Equal("spring", Assert.Single(overlap.Ingest.CandidateSlugs));
            Assert.Empty(await board.GetAllAsync());
            await Assert.ThrowsAsync<OpportunityConflictException>(() =>
                board.RecordLeadAsync(other, "wrong", "owner", _ => Task.FromResult(Dated("unexpected"))));
            var applied = await board.RecordLeadAsync(first, "first", "owner", MustReplay);
            Assert.Equal("spring", applied.Ingest.Slug);
            Assert.Equal(applied.ETag, (await board.RecordLeadAsync(first, "first", "owner", MustReplay)).ETag);
            Assert.Single(await board.GetHistoryAsync("spring"));
            Assert.Single(await board.GetAllAsync());
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Older_review_bindings_can_resume_only_for_the_same_creation_and_owner()
    {
        var table = await CreateTable();
        try
        {
            var interrupted = new OpportunityRepository(new InterruptEditionCommit(Connection, table.Name), TimeProvider.System);
            var board = new OpportunityRepository(table, TimeProvider.System);
            await Assert.ThrowsAsync<IOException>(() => interrupted.RecordLeadAsync(Request, "review-old", "owner", _ => Task.FromResult(Dated("spring"))));
            var reviewed = Request with { RequiredNewSlug = "spring" };
            await Assert.ThrowsAsync<PlanningLeadKeyConflictException>(() =>
                board.RecordLeadAsync(reviewed with { RequiredNewSlug = "other" }, "review-old", "owner", MustReplay));
            await Assert.ThrowsAsync<PlanningLeadKeyConflictException>(() =>
                board.RecordLeadAsync(reviewed, "review-old", "different", MustReplay));
            Assert.Empty(await board.GetAllAsync());
            var saved = await board.RecordLeadAsync(reviewed, "review-old", "owner", MustReplay);
            Assert.Equal("spring", saved.Ingest.Slug);
            Assert.Equal(saved.ETag, (await board.RecordLeadAsync(reviewed, "review-old", "owner", MustReplay)).ETag);
            await Assert.ThrowsAsync<IOException>(() => interrupted.RecordLeadAsync(Request, "review-alias", "owner", _ => Task.FromResult(Dated("other"))));
            var conflict = await board.RecordLeadAsync(reviewed with { RequiredNewSlug = "other" }, "review-alias", "owner", MustReplay);
            Assert.Equal(IngestStatus.NeedsReview, conflict.Ingest.Status);
            Assert.Equal("spring", Assert.Single(conflict.Ingest.CandidateSlugs));
            Assert.Equal(saved.ETag, (await board.GetAsync("spring"))!.ETag);
            Assert.Single(await board.GetHistoryAsync("spring"));
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Successful_and_concurrent_replays_keep_the_first_edition_and_one_owner_action()
    {
        var table = await CreateTable();
        try
        {
            var repo = new OpportunityRepository(table, TimeProvider.System);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var count = 0;
            async Task<PreparedIngest> Prepare(CancellationToken ct)
            {
                var which = Interlocked.Increment(ref count);
                if (which == 2) ready.SetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                return Create($"fictional-{which}");
            }
            var writes = await Task.WhenAll(repo.RecordLeadAsync(Request, "one", "owner", Prepare),
                repo.RecordLeadAsync(Request, "one", "owner", Prepare));
            Assert.Equal(2, count);
            Assert.Equal(writes[0].ETag, writes[1].ETag);
            Assert.Equal(writes[0].Ingest.Slug, writes[1].Ingest.Slug);
            var only = Assert.Single(await repo.GetAllAsync());
            Assert.Equal(Request.Note, only.UserNotes);
            var history = Assert.Single(await repo.GetHistoryAsync(only.Slug));
            Assert.Equal("owner", history.Actor);
            Assert.Equal(OpportunityAction.RecordLead, history.Action);
            var changed = await repo.ApplyActionAsync(only.Slug, new() { Action = OpportunityAction.AppendNote,
                IdempotencyKey = "after", Note = "Later note." }, only.ETag, "owner");
            var replay = await repo.RecordLeadAsync(Request, "one", "owner", MustReplay);
            Assert.Equal(writes[0].ETag, replay.ETag);
            Assert.Equal(changed.ETag, (await repo.GetAsync(only.Slug))!.ETag);
            await Assert.ThrowsAsync<PlanningLeadKeyConflictException>(() => repo.RecordLeadAsync(Request with { Url = "https://other.test/" },
                "one", "owner", MustReplay));
            await Assert.ThrowsAsync<PlanningLeadKeyConflictException>(() => repo.RecordLeadAsync(Request, "one", "other-owner", MustReplay));
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Interrupted_reviewed_update_resumes_from_the_binding_and_a_later_stale_read_never_retargets()
    {
        var table = await CreateTable();
        try
        {
            var board = new OpportunityRepository(table, TimeProvider.System);
            var current = await board.UpsertFactsAsync(Facts("legacy-slug"));
            var selection = new IngestSelection(current.Slug, current.ETag);
            var review = Request with { Selection = selection };
            var prepared = new PreparedIngest(new() { Status = IngestStatus.Updated, Slug = current.Slug, Message = "Updated" },
                OpportunityMapping.Project(current) with { Location = "Example city" }, current.ETag);
            var interrupted = new OpportunityRepository(new InterruptEditionCommit(Connection, table.Name), TimeProvider.System);
            await Assert.ThrowsAsync<IOException>(() => interrupted.RecordLeadAsync(review, "reviewed", "owner", _ => Task.FromResult(prepared)));
            Assert.Equal(current.ETag, (await board.GetAsync(current.Slug))!.ETag);
            Assert.Empty(await board.GetHistoryAsync(current.Slug));
            var applied = await board.RecordLeadAsync(review, "reviewed", "owner", MustReplay);
            Assert.Equal(applied.ETag, (await board.RecordLeadAsync(review, "reviewed", "owner", MustReplay)).ETag);
            var latest = (await board.GetAsync(current.Slug))!;
            Assert.Equal("Example city", latest.Event.Location);
            Assert.Equal(Request.Note, latest.UserNotes);
            Assert.Single(await board.GetHistoryAsync(current.Slug));

            var stale = review with { Selection = new(current.Slug, latest.ETag) };
            var untouched = await board.ApplyActionAsync(current.Slug, new() { Action = OpportunityAction.AppendNote,
                IdempotencyKey = "independent", Note = "Independent edit" }, latest.ETag, "owner");
            var stalePlan = new PreparedIngest(new() { Status = IngestStatus.AlreadyTracked, Slug = current.Slug, Message = "Matched" }, null, latest.ETag);
            await Assert.ThrowsAsync<OpportunityConflictException>(() => board.RecordLeadAsync(stale, "stale", "owner", _ => Task.FromResult(stalePlan)));
            await Assert.ThrowsAsync<OpportunityConflictException>(() => board.RecordLeadAsync(stale, "stale", "owner", MustReplay));
            Assert.Equal(untouched.ETag, (await board.GetAsync(current.Slug))!.ETag);
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Failed_or_malformed_preparations_do_not_poison_the_next_attempt()
    {
        var table = await CreateTable();
        try
        {
            var repo = new OpportunityRepository(table, TimeProvider.System);
            var failure = IngestResult.Failed(IngestStatus.FetchFailed, "Unavailable");
            var first = await repo.RecordLeadAsync(Request, "retry", "owner", _ => Task.FromResult(new PreparedIngest(failure, null, null)));
            Assert.Null(first.ETag);
            var bad = Create("abc") with { Facts = Facts("unrelated") };
            await Assert.ThrowsAsync<InvalidDataException>(() => repo.RecordLeadAsync(Request, "retry", "owner", _ => Task.FromResult(bad)));
            Assert.Empty(await repo.GetAllAsync());
            var accepted = await repo.RecordLeadAsync(Request, "retry", "owner", _ => Task.FromResult(Create("valid")));
            Assert.Equal("valid", accepted.Ingest.Slug);
            Assert.Equal(Request.Note, (await repo.GetAsync("valid"))!.UserNotes);
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Distinct_commands_for_concurrent_dated_aliases_create_one_edition_and_record_both_notes()
    {
        var table = await CreateTable();
        try
        {
            var repo = new OpportunityRepository(table, TimeProvider.System);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int started = 0;
            async Task<PreparedIngest> Prepare(string alias, CancellationToken ct)
            {
                if (Interlocked.Increment(ref started) == 2) ready.SetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                return Dated(alias);
            }
            var alternate = new PlanningLeadRequest("https://cfp.example.test/entry", "Follow up in March.", null);
            var saves = await Task.WhenAll(repo.RecordLeadAsync(Request, "first", "owner", ct => Prepare("pine-summit", ct)),
                repo.RecordLeadAsync(alternate, "other", "owner", ct => Prepare("pine-days", ct)));
            Assert.Equal(1, saves.Count(s => s.Ingest.Status == IngestStatus.Created));
            Assert.Equal(1, saves.Count(s => s.Ingest.Status == IngestStatus.Updated));
            Assert.Equal(saves[0].Ingest.Slug, saves[1].Ingest.Slug);
            var edition = Assert.Single(await repo.GetAllAsync());
            Assert.Contains(Request.Note!, edition.UserNotes);
            Assert.Contains(alternate.Note!, edition.UserNotes);
            Assert.Single(edition.Event.EditionNameAliases!);
            Assert.Equal(2, (await repo.GetHistoryAsync(edition.Slug)).Count);
            Assert.Equal(saves[0].ETag, (await repo.RecordLeadAsync(Request, "first", "owner", MustReplay)).ETag);
            Assert.Equal(saves[1].ETag, (await repo.RecordLeadAsync(alternate, "other", "owner", MustReplay)).ETag);
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task A_second_independent_alias_recovers_an_interrupted_create_and_conflicting_identity_requires_review()
    {
        var table = await CreateTable();
        try
        {
            var interrupted = new OpportunityRepository(new InterruptEditionCommit(Connection, table.Name), TimeProvider.System);
            var first = Dated("original");
            await Assert.ThrowsAsync<IOException>(() => interrupted.RecordLeadAsync(Request, "original", "owner", _ => Task.FromResult(first)));
            var recovered = new OpportunityRepository(table, TimeProvider.System);
            Assert.Empty(await recovered.GetAllAsync());
            var alias = Request with { Url = "https://cfp.example.test/new", Note = "Second note." };
            var result = await recovered.RecordLeadAsync(alias, "alias", "owner", _ => Task.FromResult(Dated("another-title")));
            Assert.Equal("original", result.Ingest.Slug);
            var original = await recovered.RecordLeadAsync(Request, "original", "owner", MustReplay);
            Assert.Equal(IngestStatus.Created, original.Ingest.Status);
            Assert.NotEqual(result.ETag, original.ETag);
            var conflict = Dated("other-candidate");
            conflict = conflict with { Facts = conflict.Facts! with { Location = "Different city" } };
            var unresolved = await recovered.RecordLeadAsync(alias with { Note = "Conflicting" }, "needs-review", "owner", _ => Task.FromResult(conflict));
            Assert.Equal(IngestStatus.NeedsReview, unresolved.Ingest.Status);
            Assert.Equal("original", Assert.Single(unresolved.Ingest.CandidateSlugs));
            Assert.Equal(2, (await recovered.GetHistoryAsync("original")).Count);
            Assert.Single(await recovered.GetAllAsync());
        }
        finally { await table.DeleteAsync(); }
    }

    [MaintenanceAzuriteFact]
    public async Task Discovery_and_owner_intake_share_the_reservation_across_both_orders_and_an_interruption()
    {
        var firstTable = await CreateTable();
        var secondTable = await CreateTable();
        try
        {
            var paused = new PauseFactsCreate(Connection, firstTable.Name);
            var discovering = new OpportunityRepository(paused, TimeProvider.System).UpsertFactsAsync(Dated("discovery-name").Facts!);
            await paused.Reserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var owner = new OpportunityRepository(firstTable, TimeProvider.System);
                var recovered = await owner.RecordLeadAsync(Request, "owner", "owner", _ => Task.FromResult(Dated("owner-name")));
                Assert.Equal("discovery-name", recovered.Ingest.Slug);
                var edition = Assert.Single(await owner.GetAllAsync());
                Assert.Equal(Request.Note, edition.UserNotes);
                Assert.Equal("owner", Assert.Single(await owner.GetHistoryAsync(edition.Slug)).Actor);
            }
            finally { paused.Resume.SetResult(); }
            Assert.Equal("discovery-name", (await discovering).Slug);

            var stoppedOwner = new OpportunityRepository(new InterruptEditionCommit(Connection, secondTable.Name), TimeProvider.System);
            await Assert.ThrowsAsync<IOException>(() => stoppedOwner.RecordLeadAsync(Request, "owner", "owner", _ => Task.FromResult(Dated("owner-first"))));
            var scheduler = new OpportunityRepository(secondTable, TimeProvider.System);
            var duplicate = await Assert.ThrowsAsync<OpportunityConflictException>(() => scheduler.UpsertFactsAsync(Dated("scheduler-alias").Facts!));
            Assert.Equal("owner-first", duplicate.Current!.Slug);
            var only = Assert.Single(await scheduler.GetAllAsync());
            Assert.Equal(Request.Note, only.UserNotes);
            Assert.Single(await scheduler.GetHistoryAsync(only.Slug));
            Assert.Equal(only.ETag, (await scheduler.RecordLeadAsync(Request, "owner", "owner", MustReplay)).ETag);
        }
        finally
        {
            await firstTable.DeleteAsync();
            await secondTable.DeleteAsync();
        }
    }

    private static PreparedIngest Dated(string alias) => Create(alias) with
    {
        Facts = Facts(alias) with { EventUrl = "https://organizer.example.test/event/2028", Location = "Example City",
            EventDateStart = new DateTimeOffset(2028, 4, 20, 0, 0, 0, TimeSpan.Zero) },
    };

    private static string Connection => Environment.GetEnvironmentVariable("PIPELINE_AZURITE_CONNECTION_STRING")!;

    private static async Task<TableClient> CreateTable()
    {
        var service = new TableServiceClient(Connection);
        Assert.True(service.Uri.IsLoopback);
        var table = service.GetTableClient("L" + Guid.NewGuid().ToString("n"));
        await table.CreateAsync();
        return table;
    }

    private sealed class PauseFactsCreate(string connection, string name) : TableClient(connection, name)
    {
        public TaskCompletionSource Reserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
        {
            Reserved.SetResult();
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return await base.AddEntityAsync(entity, cancellationToken);
        }
    }

    private sealed class InterruptEditionCommit(string connection, string name) : TableClient(connection, name)
    {
        public override Task<Response<IReadOnlyList<Response>>> SubmitTransactionAsync(IEnumerable<TableTransactionAction> transactionActions,
            CancellationToken cancellationToken = default) => transactionActions.First().Entity.PartitionKey == "__planning_leads"
                ? base.SubmitTransactionAsync(transactionActions, cancellationToken)
                : throw new IOException("Interrupted between durable binding and edition transaction.");
    }
}
