using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SpeakerPipeline.Api.Auth;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Tests;

public sealed class PlanningReadinessTests
{
    private const string Route = "/v1/planning/talks/readiness";
    private const string ScopeQuery = Route + "?talkId=river&versionId=first&format=Workshop&durationMinutes=30&assetRevision=demo-a";

    [Fact]
    public async Task Scoped_assessments_survive_resync_and_retries_but_never_transfer_to_other_material()
    {
        var store = new MemoryStore();
        var owner = Guid.NewGuid().ToString();
        var tenant = Guid.NewGuid().ToString();
        var client = Guid.NewGuid().ToString();
        await using var root = new TestWebApplicationFactory();
        await using var factory = root.WithWebHostBuilder(builder => builder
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
        using var http = factory.CreateClient();
        var scope = new { talkId = "river", versionId = "first", format = "Workshop", durationMinutes = 30, assetRevision = "demo-a" };
        var concept = new { state = "Concept", assessedOn = "2025-06-01", ownerAttestation = "Proposal only", contentPrepared = false };
        async Task<HttpStatusCode> Write(string key, object facts, string? etag = null, string generation = "original")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Route)
            {
                Content = JsonContent.Create(new { scope, facts, idempotencyKey = key, expectedGenerationId = generation })
            };
            request.Headers.Add("Idempotency-Key", key);
            request.Headers.TryAddWithoutValidation(etag is null ? "If-None-Match" : "If-Match", etag ?? "*");
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }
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
        store.Hash = "updated-demo";
        Assert.True((await http.GetFromJsonAsync<JsonElement>(ScopeQuery)).GetProperty("reviewNeeded").GetBoolean());
    }

    private sealed class MemoryStore : IOperationsRepository, ICatalogRepository
    {
        public string Generation { get; set; } = "original";
        public string Hash { get; set; } = "initial";
        private readonly Dictionary<(string, string), VersionedOperation> _rows = [];
        public Task<VersionedOperation?> GetAsync(string kind, string id, CancellationToken ct) =>
            Task.FromResult(_rows.GetValueOrDefault((kind, id)));
        public Task<VersionedOperation?> SaveAsync(OperationDocument document, string? expectedVersion, CancellationToken ct)
        {
            var key = (document.Kind, document.Id);
            if (_rows.GetValueOrDefault(key)?.Version != expectedVersion) return Task.FromResult<VersionedOperation?>(null);
            return Task.FromResult<VersionedOperation?>(_rows[key] = new(document, Guid.NewGuid().ToString("N")));
        }
        public Task<IReadOnlyList<VersionedOperation>> ListAsync(string kind, DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogSnapshot> GetAsync(CancellationToken ct)
        {
            var source = new CatalogSource("synthetic", "sample", "revision", Hash);
            return Task.FromResult(new CatalogSnapshot
            {
                GenerationId = Generation,
                Talks = [new() { TalkId = "river", CurrentVersionId = "latest", Title = "River", Source = source }],
                Versions = new[] { "first", "latest" }.Select(id => new CatalogTalkVersion { TalkId = "river", VersionId = id, Title = "River", Source = source }).ToArray(),
                Deliveries = new[] { "completed", "planned" }.Select(id => new CatalogDelivery { TalkId = "river", DeliveryId = id, Status = id,
                    EventName = "Fictional forum", Source = source }).ToArray()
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
