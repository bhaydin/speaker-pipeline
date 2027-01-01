using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SpeakerPipeline.Api.Auth;
using SpeakerPipeline.Core;
using SpeakerPipeline.Storage;

namespace SpeakerPipeline.Api.Tests;

public sealed class PlanningProposalTests
{
    private const string Route = "/v1/planning/opportunities/fictional/proposals";
    private const string Detail = Route + "?packageId=one";
    private const string Brief = Route + "/brief?packageId=one&revision=1";

    private readonly Store store = new();
    private readonly string owner = Guid.NewGuid().ToString();

    private WebApplicationFactory<Program> CreateHost(TestWebApplicationFactory root)
    {
        var tenant = Guid.NewGuid().ToString();
        var client = Guid.NewGuid().ToString();
        return root.WithWebHostBuilder(builder => builder
            .UseSetting("Catalog:Enabled", "true")
            .UseSetting("Planning:Enabled", "true").UseSetting("Storage:OpportunitiesEnabled", "true")
            .UseSetting("Planning:Audience", Guid.NewGuid().ToString()).UseSetting("Planning:ClientId", client)
            .UseSetting("Dashboard:TenantId", tenant).UseSetting("Dashboard:OwnerObjectId", owner)
            .ConfigureServices(services =>
            {
                services.AddSingleton<IProposalRepository>(store);
                services.AddSingleton<TableServiceClient>(new OfflineTables());
                services.AddSingleton<ICatalogRepository>(new Catalog());
                services.AddSingleton<IOpportunityRepository>(new OpportunityEndpointTests.ContractRepository());
                services.PostConfigure<JwtBearerOptions>(PlanningAuthentication.Scheme, options =>
                {
                    options.Events.OnMessageReceived = context =>
                    {
                        if (context.Request.Headers.Authorization != "Bearer owner") return Task.CompletedTask;
                        context.Principal = new ClaimsPrincipal(new ClaimsIdentity([
                            new Claim("tid", tenant), new Claim("oid", owner), new Claim("azp", client), new Claim("scp", "Planning.Manage")
                        ], PlanningAuthentication.Scheme));
                        context.Success();
                        return Task.CompletedTask;
                    };
                });
            }));
    }

    private static async Task<JsonElement> Post(HttpClient http, object command, string? etag = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = JsonSerializer.SerializeToElement(command);
        using var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", body.GetProperty("idempotencyKey").GetString());
        request.Headers.TryAddWithoutValidation(etag is null ? "If-None-Match" : "If-Match", etag ?? "*");
        using var response = await http.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        return expected == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<JsonElement>() : default;
    }

    [Fact]
    public async Task Approval_and_review_stay_on_the_exact_revision_and_only_requested_copy_leaves_the_package()
    {
        await using var root = new TestWebApplicationFactory();
        await root.Talks.UpsertAsync(new() { Slug = "story", CanonicalTitle = "Fictional story", Lane = Lane.Unclassified });
        await using var factory = CreateHost(root);
        using var http = factory.CreateClient();
        Task<JsonElement> Write(object command, string? etag = null, HttpStatusCode expected = HttpStatusCode.OK) =>
            Post(http, command, etag, expected);
        async Task<string> Version() => (await http.GetFromJsonAsync<JsonElement>(Detail)).GetProperty("eTag").GetString()!;
        var draft = new
        {
            candidates = new[] { new { provisionalConcept = "private candidate" }, new { provisionalConcept = "alternative" } },
            copy = new { title = "Public title", @abstract = "Exact first draft", publicFormValues = "30 minutes" },
            reviewerContext = new { audience = "New developers", sourceUrls = new[] { "https://example.org/program" }, coverage = "Titles only" },
            ownerStrategy = "private strategy", researchReferences = "private file", clientDetails = "private client",
            privateFormValues = "private contacts", changeSummary = "private selection"
        };
        var first = new { packageId = "one", idempotencyKey = "initial", action = "Draft", draft };
        await Write(first, expected: HttpStatusCode.Unauthorized);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "dev");
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/v1/operations/planning-proposal-history")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        await Write(new { packageId = "blank", action = "Draft", idempotencyKey = "blank",
            draft = new { draft.changeSummary, draft.copy, candidates = new[] { new { talkSlug = "story", provisionalConcept = " " } } } },
            expected: HttpStatusCode.BadRequest);
        Assert.Equal(1, (await Write(first)).GetProperty("revision").GetInt32());
        var old = await Version();
        var comment = new { packageId = "one", idempotencyKey = "feedback", action = "Feedback", revision = 1,
            feedback = new { issue = "private review: add examples" } };
        var suggestion = (await Write(comment, old)).GetProperty("feedbackId").GetString();
        Assert.Equal(suggestion, (await Write(comment, old)).GetProperty("feedbackId").GetString());
        var approval = new { packageId = "one", idempotencyKey = "approval", action = "Approve", revision = 1, ownerConfirmed = true };
        await Write(approval, old, HttpStatusCode.PreconditionFailed);
        await Write(approval with { ownerConfirmed = false }, await Version(), HttpStatusCode.BadRequest);
        await Write(new { packageId = "one", idempotencyKey = "decision", action = "Decide", revision = 1,
            feedbackId = suggestion, disposition = "Modified", rationale = "private decision" }, await Version());
        await Write(approval, await Version());
        var second = draft with { copy = draft.copy with { @abstract = "Exact revised copy" }, changeSummary = "Added an example" };
        await Write(new { packageId = "one", idempotencyKey = "next", action = "Draft", revision = 1,
            draft = new { second.copy, second.candidates, second.changeSummary, appliedFeedbackIds = new[] { suggestion }, checksRerun = "Length" } }, await Version());
        await Write(comment with { idempotencyKey = "late", feedback = new { issue = "Remove examples" } }, await Version());
        var latest = await http.GetFromJsonAsync<JsonElement>(Detail);
        Assert.Equal(2, latest.GetProperty("revision").GetInt32());
        Assert.False(latest.GetProperty("approved").GetBoolean());
        Assert.Empty(latest.GetProperty("history").EnumerateArray());
        Assert.Single(latest.GetProperty("openFeedbackIds").EnumerateArray());
        var prior = await http.GetFromJsonAsync<JsonElement>(Detail + "&revision=1");
        Assert.True(prior.GetProperty("approved").GetBoolean());
        var submission = new PlanningSubmissionRequest { IdempotencyKey = "submit", TalkSlug = "story",
            Status = SubmissionStatus.Submitted, TalkTitleUsed = draft.copy.title, AbstractUsed = draft.copy.@abstract,
            Lineage = new(ProposalRevision: "approved:one:1") };
        var validator = factory.Services.GetRequiredService<IPlanningProposalValidator>();
        Task Check(string slug, PlanningSubmissionRequest request) =>
            validator.ValidateAsync(slug, request, request.TalkSlug, null, default);
        await Check("fictional", submission);
        await Check("fictional", submission with { Lineage = submission.Lineage with {
            FormSelections = "30 minutes", PrivateFormSelections = "private contacts" } });
        await Assert.ThrowsAsync<ArgumentException>(() => Check("fictional",
            submission with { Lineage = submission.Lineage with { FormSelections = "60 minutes" } }));
        await Assert.ThrowsAsync<ArgumentException>(() => Check("fictional",
            submission with { Lineage = submission.Lineage with { PrivateFormSelections = "changed contacts" } }));
        await Check("fictional", submission with { Lineage = new(ProposalRevision: "external:private-file") });
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Check("other", submission));
        await Assert.ThrowsAsync<ArgumentException>(() => Check("fictional", submission with { AbstractUsed = "Edited" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Check("fictional", submission with { Lineage = new(ProposalRevision: "approved:one:2") }));
        Assert.Equal(owner, prior.GetProperty("actor").GetString());
        Assert.Equal(4, prior.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, prior.GetProperty("history")[0].GetProperty("feedback").GetProperty("reviewer").ValueKind);
        Assert.Equal(1, (await Write(first)).GetProperty("revision").GetInt32());
        await Write(first with { draft = second }, expected: HttpStatusCode.Conflict);
        var publicCopy = await http.GetStringAsync(Brief);
        Assert.Contains("Exact first draft", publicCopy);
        Assert.DoesNotContain("private", publicCopy);
        Assert.DoesNotContain("New developers", publicCopy);
        var reviewer = await http.GetStringAsync(Brief + "&scope=Reviewer");
        Assert.Contains("New developers", reviewer);
        Assert.Contains("Titles only", reviewer);
        Assert.Contains("https://example.org/program", reviewer);
        Assert.DoesNotContain("private", reviewer);
        Assert.DoesNotContain("revised copy", reviewer);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(Brief + "&scope=Private")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Brief.Replace("fictional", "other"))).StatusCode);
    }

    [Theory]
    [InlineData("alias", null)]
    [InlineData("mapped", "catalog-story")]
    public async Task New_submissions_resolve_the_talk_before_comparing_approval_and_outcomes_keep_the_original(
        string slug, string? catalogId)
    {
        await using var root = new TestWebApplicationFactory();
        await using var factory = CreateHost(root);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        await root.Talks.UpsertAsync(new() { Slug = slug, CanonicalTitle = "Story", Lane = Lane.Unclassified, CatalogTalkId = catalogId });
        var copy = new { title = "Public title", @abstract = "Exact draft", publicFormValues = "30 minutes" };
        var draft = new { copy, changeSummary = "First", candidates = new object[] {
            new { catalogTalkId = "catalog-story" }, new { provisionalConcept = "Private idea" } } };
        async Task<string> Version() => (await http.GetFromJsonAsync<JsonElement>(Detail)).GetProperty("eTag").GetString()!;
        await Post(http, new { packageId = "one", idempotencyKey = "create", action = "Draft", draft });
        await Post(http, new { packageId = "one", idempotencyKey = "approve", action = "Approve", revision = 1,
            ownerConfirmed = true }, await Version());
        await Post(http, new { packageId = "one", idempotencyKey = "next", action = "Draft", revision = 1,
            draft = draft with { candidates = [new { talkSlug = slug }] } }, await Version());
        await root.Talks.UpsertAsync(new() { Slug = "registered", CanonicalTitle = "New idea", Lane = Lane.Unclassified });

        var service = Assert.IsType<PlanningSubmissionService>(factory.Services.GetRequiredService<IPlanningSubmissionService>());
        var edition = await factory.Services.GetRequiredService<IOpportunityRepository>().GetAsync("fictional");
        Task<SubmissionRecord> Prepare(PlanningSubmissionRequest request) => service.PrepareAsync(edition!, request, default);
        var lineage = new SubmissionLineage(ProposalRevision: "approved:one:1", FormSelections: "30 minutes");
        var submission = new PlanningSubmissionRequest { TalkSlug = "catalog-story", IdempotencyKey = "submit", SubmissionId = "id",
            TalkTitleUsed = copy.title, AbstractUsed = copy.@abstract, SubmittedOnUtc = DateTimeOffset.UnixEpoch,
            Status = SubmissionStatus.Submitted, Lineage = lineage };
        Assert.Equal(slug, (await Prepare(submission)).TalkSlug);
        Assert.Equal(slug, (await Prepare(submission with { TalkSlug = slug })).TalkSlug);
        await Assert.ThrowsAsync<ArgumentException>(() => Prepare(submission with { Lineage = lineage with { FormSelections = "60 minutes" } }));
        await root.Talks.UpsertAsync(new() { Slug = "duplicate", CanonicalTitle = "Other", Lane = Lane.Unclassified, CatalogTalkId = "catalog-story" });
        var ambiguous = await Assert.ThrowsAsync<ArgumentException>(() => Prepare(submission));
        Assert.Contains("Several talk records", ambiguous.Message);

        var concept = submission with { TalkSlug = "registered", Lineage = lineage with { ProvisionalCandidate = 2 } };
        foreach (var invalid in new int?[] { null, 0, 1, 3 })
            await Assert.ThrowsAsync<ArgumentException>(() => Prepare(concept with { Lineage = lineage with { ProvisionalCandidate = invalid } }));
        await Assert.ThrowsAsync<ArgumentException>(() => Prepare(concept with { Lineage = new(ProvisionalCandidate: 2) }));
        await Assert.ThrowsAsync<ArgumentException>(() => Prepare(concept with { TalkSlug = "unregistered" }));
        var saved = (await Prepare(concept)) with { ETag = "observed" };
        Assert.Equal(2, saved.Lineage!.ProvisionalCandidate);
        await root.Submissions.UpsertAsync(saved);
        var outcome = concept with { ExpectedSubmissionETag = saved.ETag, TalkTitleUsed = null, AbstractUsed = null,
            SubmittedOnUtc = null, Status = SubmissionStatus.Accepted };
        store.Reads.Clear();
        var result = await Prepare(outcome);
        Assert.Equal(SubmissionStatus.Accepted, result.Status);
        Assert.Equal(saved.TalkTitleUsed, result.TalkTitleUsed);
        Assert.Equal(saved.AbstractUsed, result.AbstractUsed);
        Assert.Equal(saved.Lineage, result.Lineage);
        Assert.Equal(saved.Lineage, (await Prepare(outcome with { Lineage = null })).Lineage);
        await Assert.ThrowsAsync<ArgumentException>(() => Prepare(outcome with { Lineage = lineage }));
        await Assert.ThrowsAsync<ArgumentException>(() => Prepare(outcome with { TalkTitleUsed = "Edited" }));
        Assert.Empty(store.Reads);
    }

    [Fact]
    public async Task Verified_catalog_generation_controls_approval_and_outcomes_after_the_slug_is_remapped()
    {
        await using var root = new TestWebApplicationFactory();
        await using var factory = CreateHost(root);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        await root.Talks.UpsertAsync(new() { Slug = "alias", CanonicalTitle = "Story", Lane = Lane.Unclassified });
        var copy = new { title = "Title", @abstract = "Exact draft" };
        foreach (var id in new[] { "earlier", "catalog-story" })
        {
            var draft = new { copy, changeSummary = "First", candidates = new[] { new { catalogTalkId = id } } };
            await Post(http, new { packageId = id, idempotencyKey = "create", action = "Draft", draft });
            var detail = await http.GetFromJsonAsync<JsonElement>(Route + "?packageId=" + id);
            await Post(http, new { packageId = id, idempotencyKey = "approve", action = "Approve", revision = 1,
                ownerConfirmed = true }, detail.GetProperty("eTag").GetString());
        }
        var service = Assert.IsType<PlanningSubmissionService>(factory.Services.GetRequiredService<IPlanningSubmissionService>());
        var edition = await factory.Services.GetRequiredService<IOpportunityRepository>().GetAsync("fictional");
        var earlier = new SubmissionLineage("earlier", "v1", "G1", "approved:earlier:1");
        var latest = new SubmissionLineage("catalog-story", "v1", "G2", "approved:catalog-story:1");
        Task<SubmissionRecord> Prepare(SubmissionLineage lineage, string talk = "alias") => service.PrepareAsync(edition!,
            new() { TalkSlug = talk, IdempotencyKey = "submit", TalkTitleUsed = copy.title, AbstractUsed = copy.@abstract,
                SubmittedOnUtc = DateTimeOffset.UnixEpoch, Status = SubmissionStatus.Submitted, Lineage = lineage }, default);
        Assert.Equal("alias", (await Prepare(latest)).TalkSlug);
        var mismatch = await Assert.ThrowsAsync<ArgumentException>(() =>
            Prepare(earlier with { ProposalRevision = latest.ProposalRevision }));
        Assert.Contains("approved talk", mismatch.Message);
        var saved = (await Prepare(earlier)) with { ETag = "observed" };
        Assert.Equal("alias", saved.TalkSlug);
        Assert.Equal("alias", (await Prepare(earlier, "earlier")).TalkSlug);
        var conflictingId = await Assert.ThrowsAsync<ArgumentException>(() => Prepare(earlier, "catalog-story"));
        Assert.Contains("catalog ID conflicts", conflictingId.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => Prepare(latest with { CatalogGenerationId = "G1" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Prepare(earlier with { CatalogVersionId = "missing" }));

        await root.Submissions.UpsertAsync(saved);
        var catalog = Assert.IsType<Catalog>(factory.Services.GetRequiredService<ICatalogRepository>());
        var reads = catalog.Reads;
        Task<SubmissionRecord> Outcome(string talk, SubmissionLineage? lineage, string? id = null) =>
            service.PrepareAsync(edition!, new() { TalkSlug = talk, IdempotencyKey = "outcome", SubmissionId = id ?? saved.SubmissionId,
                ExpectedSubmissionETag = saved.ETag, Status = SubmissionStatus.Accepted, Lineage = lineage }, default);
        foreach (var echoed in new SubmissionLineage?[] { null, earlier })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Outcome("catalog-story", echoed));
            var bySlug = await Outcome("alias", echoed);
            Assert.Equal(earlier, bySlug.Lineage);
            Assert.Equal(SubmissionStatus.Accepted, bySlug.Status);
            Assert.Equal(bySlug, await Outcome("earlier", echoed));
        }
        Assert.Equal(reads, catalog.Reads);

        await root.Submissions.UpsertAsync(saved with { SubmissionId = "legacy", Lineage = null });
        Assert.Equal("alias", (await Outcome("catalog-story", null, "legacy")).TalkSlug);
    }

    [Fact]
    public async Task Package_list_uses_a_bounded_summary_cursor_and_reads_only_legacy_heads_on_the_page()
    {
        await using var root = new TestWebApplicationFactory();
        await using var factory = CreateHost(root);
        using var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(Route)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        var draft = new { changeSummary = "Private notes", candidates = new[] { new { provisionalConcept = "Private idea" } },
            copy = new { title = "Private title", @abstract = "Private abstract" } };
        foreach (var id in new[] { "c", "a", "b" })
            await Post(http, new { packageId = id, idempotencyKey = "create", action = "Draft", draft });
        var detail = await http.GetFromJsonAsync<JsonElement>(Route + "?packageId=a");
        await Post(http, new { packageId = "a", idempotencyKey = "approval", action = "Approve", revision = 1,
            ownerConfirmed = true }, detail.GetProperty("eTag").GetString());
        store.SimulateLegacyHead("c");
        store.Reads.Clear();
        var first = await http.GetFromJsonAsync<JsonElement>(Route + "?limit=2");
        Assert.Equal("b", first.GetProperty("nextAfterPackageId").GetString());
        Assert.Equal("a", first.GetProperty("items")[0].GetProperty("packageId").GetString());
        Assert.True(first.GetProperty("items")[0].GetProperty("approved").GetBoolean());
        Assert.Equal(2, first.GetProperty("items").GetArrayLength());
        Assert.Empty(store.Reads);
        var next = await http.GetFromJsonAsync<JsonElement>(Route + "?limit=2&afterPackageId=b");
        Assert.Equal(JsonValueKind.Null, next.GetProperty("nextAfterPackageId").ValueKind);
        var last = Assert.Single(next.GetProperty("items").EnumerateArray());
        Assert.Equal("c", last.GetProperty("packageId").GetString());
        Assert.Equal(1, last.GetProperty("currentRevision").GetInt32());
        Assert.False(last.GetProperty("approved").GetBoolean());
        Assert.Equal("c", Assert.Single(store.Reads));
        Assert.DoesNotContain("Private", first.GetRawText() + next.GetRawText());
        foreach (var query in new[] { "?limit=11", "?offset=1", "?afterPackageId=bad!", "?packageId=c&afterPackageId=b" })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(Route + query)).StatusCode);
    }

    // Construct the real submission preparation service without an Azure transport.
    private sealed class OfflineTables : TableServiceClient
    {
        public override TableClient GetTableClient(string tableName) => new OfflineTable();
    }
    private sealed class OfflineTable : TableClient;

    private sealed class Catalog : ICatalogRepository
    {
        public int Reads { get; private set; }
        private CatalogSnapshot Generation(string generation)
        {
            Reads++;
            return new()
            {
                GenerationId = generation,
                Talks = new[] { "earlier", "catalog-story" }.Select(id => new CatalogTalk { TalkId = id,
                    CurrentVersionId = "v1", Title = id, Source = new CatalogSource("synthetic", "sample", "revision", "hash") }).ToArray(),
                Versions = new[] { "earlier", "catalog-story" }.Select(id => new CatalogTalkVersion { TalkId = id,
                    VersionId = "v1", Title = id, Source = new CatalogSource("synthetic", "sample", "revision", "hash") }).ToArray(),
                LegacyTalkAliases = new Dictionary<string, string> { ["alias"] = generation == "G1" ? "earlier" : "catalog-story" }
            };
        }
        public Task<CatalogSnapshot> GetAsync(CancellationToken ct) => Task.FromResult(Generation("G2"));
        public Task<CatalogSnapshot?> GetGenerationAsync(string generationId, CancellationToken ct) =>
            Task.FromResult<CatalogSnapshot?>(generationId is "G1" or "G2" ? Generation(generationId) : null);
        public Task<bool> EnqueueAsync(CatalogSyncRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogSyncJob?> ClaimAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task CompleteAsync(string id, CatalogJobCompletion request, CancellationToken ct) => throw new NotSupportedException();
        public Task PublishAsync(CatalogPublishRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogExtraction?> GetExtractionAsync(string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveExtractionAsync(CatalogExtraction extraction, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Store : IProposalRepository
    {
        private readonly Dictionary<(string, string), VersionedOperation> _rows = [];
        private readonly Dictionary<(string, string), ProposalSummary> _summaries = [];
        public List<string> Reads { get; } = [];
        public Task<VersionedOperation?> GetAsync(string kind, string id, CancellationToken ct)
        {
            Reads.Add(id);
            return Task.FromResult(_rows.GetValueOrDefault((kind, id)));
        }
        public Task<VersionedOperation?> SaveAsync(OperationDocument document, string? expectedVersion, CancellationToken ct)
        {
            var key = (document.Kind, document.Id);
            if (_rows.GetValueOrDefault(key)?.Version != expectedVersion) return Task.FromResult<VersionedOperation?>(null);
            return Task.FromResult<VersionedOperation?>(_rows[key] = new(document, Guid.NewGuid().ToString("N")));
        }
        public async Task<VersionedOperation?> SaveProposalAsync(OperationDocument document, int revision, bool approved,
            string? expectedVersion, CancellationToken ct)
        {
            var row = await SaveAsync(document, expectedVersion, ct);
            if (row is not null)
                _summaries[(document.Kind, document.Id)] = new(document.Id, revision, approved, document.UpdatedUtc, row.Version);
            return row;
        }
        public void SimulateLegacyHead(string id)
        {
            var key = _summaries.Keys.Single(k => k.Item2 == id);
            _summaries[key] = _summaries[key] with { CurrentRevision = null, Approved = null };
        }
        public Task<ProposalSummaryPage> ListProposalSummariesAsync(string kind, string? afterPackageId, int limit, CancellationToken ct)
        {
            var items = _summaries.Where(kv => kv.Key.Item1 == kind && string.CompareOrdinal(kv.Key.Item2, afterPackageId) > 0)
                .Select(kv => kv.Value).OrderBy(s => s.PackageId, StringComparer.Ordinal).Take(limit + 1).ToArray();
            return Task.FromResult(new ProposalSummaryPage(items.Take(limit).ToArray(),
                items.Length > limit ? items[limit - 1].PackageId : null));
        }
        public Task<IReadOnlyList<VersionedOperation>> ListAsync(string kind, DateTimeOffset since, CancellationToken ct) =>
            throw new InvalidOperationException("A summary page must not enumerate private packages.");
    }
}
