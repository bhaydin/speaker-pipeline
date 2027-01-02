using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SpeakerPipeline.Api.Auth;
using SpeakerPipeline.Catalog;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Tests;

public sealed class PlanningReadinessTests
{
    private const string Route = "/v1/planning/talks/readiness";
    private const string ScopeQuery = Route + "?talkId=river&versionId=first&format=Workshop&durationMinutes=30&assetRevision=demo-a";

    private static HttpClient CreateClient(TestWebApplicationFactory root, MemoryStore store, string? owner = null)
    {
        owner ??= Guid.NewGuid().ToString();
        var tenant = Guid.NewGuid().ToString();
        var client = Guid.NewGuid().ToString();
        var factory = root.WithWebHostBuilder(builder => builder
            .UseSetting("Planning:Enabled", "true").UseSetting("Storage:OpportunitiesEnabled", "true")
            .UseSetting("Catalog:Enabled", "true").UseSetting("Planning:Audience", Guid.NewGuid().ToString())
            .UseSetting("Planning:ClientId", client).UseSetting("Dashboard:TenantId", tenant).UseSetting("Dashboard:OwnerObjectId", owner)
            .ConfigureServices(services =>
            {
                services.AddSingleton<ICatalogRepository>(store);
                services.AddSingleton<IOperationsRepository>(store);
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
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        return http;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string key, object facts,
        string? etag = null, string generation = "original", string versionId = "first")
    {
        var scope = new { talkId = "river", versionId, format = "Workshop", durationMinutes = 30, assetRevision = "demo-a" };
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = JsonContent.Create(new { scope, facts, idempotencyKey = key, expectedGenerationId = generation })
        };
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.TryAddWithoutValidation(etag is null ? "If-None-Match" : "If-Match", etag ?? "*");
        return await http.SendAsync(request);
    }

    [Fact]
    public async Task Scoped_assessments_survive_resync_and_retries_but_never_transfer_to_other_material()
    {
        var store = new MemoryStore();
        var owner = Guid.NewGuid().ToString();
        await using var root = new TestWebApplicationFactory();
        using var http = CreateClient(root, store, owner);
        var concept = new { state = "Concept", assessedOn = "2025-06-01", ownerAttestation = "Proposal only", contentPrepared = false };
        async Task<HttpStatusCode> Write(string key, object facts, string? etag = null)
        {
            using var response = await SendAsync(http, key, facts, etag);
            return response.StatusCode;
        }
        http.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, await Write("initial", concept));
        http.DefaultRequestHeaders.Authorization = new("Bearer", "dev");
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/v1/operations/planning-readiness")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        Assert.Equal(HttpStatusCode.OK, await Write("initial", concept));
        Assert.Equal(HttpStatusCode.OK, await Write("initial", concept));
        Assert.Equal(HttpStatusCode.Conflict, await Write("initial", concept with { state = "Prepared" }));
        var current = await http.GetFromJsonAsync<JsonElement>(ScopeQuery);
        Assert.Equal("Concept", current.GetProperty("state").GetString());
        Assert.Equal(owner, current.GetProperty("assessment").GetProperty("actor").GetString());
        var token = current.GetProperty("eTag").GetString();
        var delivered = new
        {
            state = "Delivered", assessedOn = "2025-06-02", ownerAttestation = "Delivered demo-a",
            deliveryId = "completed", deliveryVersionConfirmed = true, demoValidatedOn = "2025-06-01",
            demoEnvironment = "Synthetic runtime 1", recordingUrl = "https://example.org/recording",
            lesson = new { source = "Attendee", provenance = "Survey", date = "2025-06-02", audienceContext = "Beginners",
                feedback = "Add a diagram", inferred = false }
        };
        Assert.Equal(HttpStatusCode.BadRequest, await Write("unverified", delivered with { deliveryVersionConfirmed = false }, token));
        Assert.Equal(HttpStatusCode.BadRequest, await Write("planned", delivered with { deliveryId = "planned" }, token));
        Assert.Equal(HttpStatusCode.BadRequest, await Write("unknown-env", delivered with { demoEnvironment = "" }, token));
        Assert.Equal(HttpStatusCode.OK, await Write("second", delivered, token));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Write("stale", concept, token));
        store.Generation = "resync";
        Assert.Equal(HttpStatusCode.OK, await Write("initial", concept));
        var latest = await http.GetFromJsonAsync<JsonElement>(ScopeQuery);
        Assert.Equal("Delivered", latest.GetProperty("state").GetString());
        var priorId = latest.GetProperty("assessment").GetProperty("previousAssessmentId").GetString();
        var historical = await http.GetFromJsonAsync<JsonElement>(ScopeQuery + "&historyId=" + priorId);
        Assert.Equal("Concept", historical.GetProperty("assessment").GetProperty("facts").GetProperty("state").GetString());
        foreach (var query in new[] { ScopeQuery.Replace("first", "latest"), ScopeQuery.Replace("30", "45"), ScopeQuery.Replace("demo-a", "demo-b") })
        {
            var changed = await http.GetFromJsonAsync<JsonElement>(query);
            Assert.Equal("Unknown", changed.GetProperty("state").GetString());
            if (query.Contains("demo-b")) Assert.True(changed.GetProperty("reviewNeeded").GetBoolean());
        }
        store.Issues = [new("InvalidTalk", "sample", "Retained prior material")];
        Assert.Equal("Unknown", (await http.GetFromJsonAsync<JsonElement>(ScopeQuery)).GetProperty("state").GetString());
        store.Issues = [];
        store.City = "Corrected city";
        Assert.True((await http.GetFromJsonAsync<JsonElement>(ScopeQuery)).GetProperty("reviewNeeded").GetBoolean());
        store.City = null;
        store.Hash = "updated-demo";
        Assert.True((await http.GetFromJsonAsync<JsonElement>(ScopeQuery)).GetProperty("reviewNeeded").GetBoolean());
    }

    [Theory]
    [InlineData("Prepared", "revised demo", "slides-a")]
    [InlineData("Delivered", "revised demo", "slides-a")]
    [InlineData("Delivered", "original demo", "slides-b")]
    public async Task Resync_checks_current_material_independently_of_version_provenance(string state, string demo, string slides)
    {
        static CatalogSnapshot Build(CatalogSnapshot previous, string head, string body, string deck)
        {
            var text = "## Abstract\nA detailed introduction to rivers and their ecosystems.\n## Demo\n" + body;
            return CatalogBuilder.Build(new("private", head, [
                new("talks/river/talk.yaml", "metadata", "id: river\ntitle: River"),
                new("talks/river/content/talk.md", CatalogBuilder.ContentHash(text), text),
                new("engagements/forum/engagement.yaml", "event",
                    "id: forum\nevent: Forum\ntalk_id: river\ndate: 2025-05-11\nstatus: completed\nslides_url: https://example.org/2025/River/deck.pdf")
            ]), new("public", head, [new("2025/River/deck.pdf", deck, null), new("other/deck.pdf", head, null)]),
                previous, new Dictionary<string, CatalogExtraction>(), DateTimeOffset.UtcNow);
        }
        var original = Build(new(), "first", "original demo", "slides-a");
        var version = Assert.Single(original.Versions);
        var store = new MemoryStore { Snapshot = original };
        await using var root = new TestWebApplicationFactory();
        using var http = CreateClient(root, store);
        var facts = new { state, assessedOn = "2025-06-01", ownerAttestation = "Original demo",
            deliveryId = state == "Delivered" ? "forum" : null, deliveryVersionConfirmed = state == "Delivered" };
        using var saved = await SendAsync(http, "initial", facts, generation: original.GenerationId, versionId: version.VersionId);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var query = ScopeQuery.Replace("first", version.VersionId);
        store.Snapshot = Build(original, "unrelated", "original demo", "slides-a");
        Assert.Equal(state, (await http.GetFromJsonAsync<JsonElement>(query)).GetProperty("state").GetString());

        store.Snapshot = Build(store.Snapshot, "changed", demo, slides);
        Assert.Equal(version, Assert.Single(store.Snapshot.Versions));
        Assert.Equal("metadata", Assert.Single(store.Snapshot.Talks).Source.ContentHash);
        var result = await http.GetFromJsonAsync<JsonElement>(query);
        Assert.True(result.GetProperty("versionAvailable").GetBoolean());
        Assert.True(result.GetProperty("reviewNeeded").GetBoolean());
        Assert.Equal("Unknown", result.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("first", false)]
    [InlineData("second", true)]
    [InlineData("repeat", true)]
    [InlineData("canonical", true)]
    public async Task Deck_changes_affect_only_deliveries_linked_to_that_file_including_aliases(string deliveryId, bool needsReview)
    {
        static RepositoryFile Event(string id, string? slides = null)
        {
            var yaml = $"id: {id}\nevent: Forum\ntalk_id: river\ndate: 2025-05-11\nstatus: completed\nslides_url: {slides}";
            return new($"engagements/{id}/engagement.yaml", CatalogBuilder.ContentHash(yaml), yaml);
        }
        static CatalogSnapshot Build(CatalogSnapshot previous, string head, string deck) =>
            CatalogBuilder.Build(new("private", "stable", [
                new("talks/river/talk.yaml", "metadata", "id: river\ntitle: River\ndescription: A detailed introduction to rivers and their ecosystems."),
                Event("first", "https://example.org/2025/River/a.pdf?next=/2025/River/b%20deck.pdf"),
                Event("second", "https://example.org/2025/River/b%20deck.pdf?download=1"),
                Event("repeat", "https://github.com/demo/public/blob/main/2025/River/b%20deck.pdf#page=2"),
                Event("canonical"),
                Event("alias", "https://example.org/2025/River/b%20deck.pdf")
            ]), new("demo/public", head, [
                new("2025/River/a.pdf", "fixed", null), new("2025/River/b deck.pdf", deck, null),
                new("2025/River/unrelated.pdf", head, null)
            ]), previous, new Dictionary<string, CatalogExtraction>(), DateTimeOffset.UtcNow);

        var initial = Build(new(), "original", "deck-one");
        var reviewed = CatalogReview.Apply(initial, new()
        {
            ExpectedGenerationId = initial.GenerationId, Delivery = new("alias", "canonical", null, null, null, null, null)
        });
        var version = Assert.Single(reviewed.Versions);
        var store = new MemoryStore { Snapshot = reviewed };
        await using var root = new TestWebApplicationFactory();
        using var http = CreateClient(root, store);
        var facts = new { state = "Delivered", assessedOn = "2025-06-01", ownerAttestation = "Presented", deliveryId, deliveryVersionConfirmed = true };
        using var saved = await SendAsync(http, "initial", facts, generation: reviewed.GenerationId, versionId: version.VersionId);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var query = ScopeQuery.Replace("first", version.VersionId);
        store.Snapshot = Build(reviewed, "unrelated", "deck-one");
        Assert.Equal("Delivered", (await http.GetFromJsonAsync<JsonElement>(query)).GetProperty("state").GetString());

        store.Snapshot = Build(store.Snapshot, "changed", "deck-two");
        Assert.Equal(version, Assert.Single(store.Snapshot.Versions));
        var result = await http.GetFromJsonAsync<JsonElement>(query);
        Assert.Equal(needsReview, result.GetProperty("reviewNeeded").GetBoolean());
        Assert.Equal(needsReview ? "Unknown" : "Delivered", result.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("SourceMissing")]
    [InlineData("InvalidTalk")]
    public async Task Incomplete_concepts_are_valid_but_retained_metadata_requires_review(string issue)
    {
        var store = new MemoryStore();
        var catalog = await store.GetAsync();
        var talk = Assert.Single(catalog.Talks) with { NeedsReview = true };
        store.Snapshot = catalog with { Talks = [talk], Issues = [new(issue, "unrelated", "Another talk")] };
        await using var root = new TestWebApplicationFactory();
        using var http = CreateClient(root, store);
        var concept = new { state = "Concept", assessedOn = "2025-06-01", ownerAttestation = "Early idea" };
        using var saved = await SendAsync(http, "initial", concept);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var current = await http.GetFromJsonAsync<JsonElement>(ScopeQuery);
        Assert.Equal("Concept", current.GetProperty("state").GetString());

        store.Snapshot = store.Snapshot with { Issues = [new(issue, talk.Source.Path, "Retained prior material")] };
        var retained = await http.GetFromJsonAsync<JsonElement>(ScopeQuery);
        Assert.True(retained.GetProperty("versionAvailable").GetBoolean());
        Assert.True(retained.GetProperty("reviewNeeded").GetBoolean());
        Assert.Equal("Unknown", retained.GetProperty("state").GetString());
        using var rejected = await SendAsync(http, "replacement", concept, current.GetProperty("eTag").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("cancelled")]
    [InlineData("review")]
    public async Task Invalidated_delivery_evidence_does_not_hide_a_known_version(string change)
    {
        var store = new MemoryStore();
        var catalog = await store.GetAsync();
        var completed = catalog.Deliveries.Single(d => d.Status == "completed");
        await using var root = new TestWebApplicationFactory();
        using var http = CreateClient(root, store);
        var facts = new { state = "Delivered", assessedOn = "2025-06-01", ownerAttestation = "Presented",
            deliveryId = completed.DeliveryId, deliveryVersionConfirmed = true };
        using var saved = await SendAsync(http, "initial", facts);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        store.Snapshot = catalog with
        {
            Deliveries = change switch
            {
                "missing" => [],
                "cancelled" => [completed with { Status = "cancelled" }],
                _ => [completed with { NeedsReview = true }]
            }
        };
        var result = await http.GetFromJsonAsync<JsonElement>(ScopeQuery);
        Assert.Equal("Unknown", result.GetProperty("state").GetString());
        Assert.True(result.GetProperty("reviewNeeded").GetBoolean());
        Assert.True(result.GetProperty("versionAvailable").GetBoolean());
        store.Snapshot = catalog with { Versions = [] };
        Assert.False((await http.GetFromJsonAsync<JsonElement>(ScopeQuery)).GetProperty("versionAvailable").GetBoolean());
    }

    [Theory]
    [InlineData("initial", "Concept", HttpStatusCode.OK)]
    [InlineData("initial", "Prepared", HttpStatusCode.Conflict)]
    [InlineData("different", "Concept", HttpStatusCode.PreconditionFailed)]
    public async Task Lost_conditional_write_checks_a_winner_already_in_history(string key, string state, HttpStatusCode expected)
    {
        var store = new MemoryStore();
        await using var root = new TestWebApplicationFactory();
        using var http = CreateClient(root, store);
        var concept = new { state = "Concept", assessedOn = "2025-06-01", ownerAttestation = "Early idea" };
        string? receipt = null;
        store.BeforeCurrentSave = async () =>
        {
            using var winner = await SendAsync(http, "initial", concept);
            Assert.Equal(HttpStatusCode.OK, winner.StatusCode);
            receipt = await winner.Content.ReadAsStringAsync();
            var current = await http.GetFromJsonAsync<JsonElement>(ScopeQuery);
            using var next = await SendAsync(http, "next", concept with { state = "Prepared" }, current.GetProperty("eTag").GetString());
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        };
        using var retry = await SendAsync(http, key, concept with { state = state });
        Assert.Equal(expected, retry.StatusCode);
        if (expected == HttpStatusCode.OK) Assert.Equal(receipt, await retry.Content.ReadAsStringAsync());
        Assert.Equal("Prepared", (await http.GetFromJsonAsync<JsonElement>(ScopeQuery)).GetProperty("state").GetString());
    }

    private sealed class MemoryStore : IOperationsRepository, ICatalogRepository
    {
        public CatalogSnapshot? Snapshot { get; set; }
        public Func<Task>? BeforeCurrentSave { get; set; }
        public string Generation { get; set; } = "original";
        public string Hash { get; set; } = "initial";
        public CatalogIssue[] Issues { get; set; } = [];
        public string? City { get; set; }
        private readonly Dictionary<(string, string), VersionedOperation> _rows = [];
        public Task<VersionedOperation?> GetAsync(string kind, string id, CancellationToken ct) =>
            Task.FromResult(_rows.GetValueOrDefault((kind, id)));
        public async Task<VersionedOperation?> SaveAsync(OperationDocument document, string? expectedVersion, CancellationToken ct)
        {
            if (document.Kind == "planning-readiness" && BeforeCurrentSave is { } before)
            {
                BeforeCurrentSave = null;
                await before();
            }
            var key = (document.Kind, document.Id);
            if (_rows.GetValueOrDefault(key)?.Version != expectedVersion) return null;
            return _rows[key] = new(document, Guid.NewGuid().ToString("N"));
        }
        public Task<IReadOnlyList<VersionedOperation>> ListAsync(string kind, DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogSnapshot> GetAsync(CancellationToken ct = default)
        {
            if (Snapshot is not null) return Task.FromResult(Snapshot);
            var source = new CatalogSource("synthetic", "sample", "revision", Hash);
            return Task.FromResult(new CatalogSnapshot
            {
                GenerationId = Generation, Issues = Issues,
                Talks = [new() { TalkId = "river", CurrentVersionId = "latest", Title = "River", Source = source }],
                Versions = new[] { "first", "latest" }.Select(id => new CatalogTalkVersion { TalkId = "river", VersionId = id, Title = "River", Source = source }).ToArray(),
                Deliveries = new[] { "completed", "planned" }.Select(id => new CatalogDelivery { TalkId = "river", DeliveryId = id, Status = id,
                    EventName = "Fictional forum", Source = source, City = City }).ToArray()
            });
        }
        public Task<bool> EnqueueAsync(CatalogSyncRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogSyncJob?> ClaimAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task CompleteAsync(string id, CatalogJobCompletion request, CancellationToken ct) => throw new NotSupportedException();
        public Task PublishAsync(CatalogPublishRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogExtraction?> GetExtractionAsync(string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveExtractionAsync(CatalogExtraction extraction, CancellationToken ct) => throw new NotSupportedException();
    }
}
