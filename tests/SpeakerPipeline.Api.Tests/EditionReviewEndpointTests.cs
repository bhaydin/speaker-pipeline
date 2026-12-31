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

public sealed class EditionReviewEndpointTests
{
    private const string route = "/v1/planning/edition-reviews";

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory(
        TestWebApplicationFactory root, Store store, string owner, IPlanningLeadService leads)
    {
        var tenant = Guid.NewGuid().ToString();
        var client = Guid.NewGuid().ToString();
        return root.WithWebHostBuilder(builder => builder
            .UseSetting("Planning:Enabled", "true").UseSetting("Storage:OpportunitiesEnabled", "true")
            .UseSetting("Catalog:Enabled", "false")
            .UseSetting("Planning:Audience", Guid.NewGuid().ToString()).UseSetting("Planning:ClientId", client)
            .UseSetting("Dashboard:TenantId", tenant).UseSetting("Dashboard:OwnerObjectId", owner)
            .ConfigureServices(services =>
            {
                services.AddSingleton<IOperationsRepository>(store);
                services.AddSingleton<IPlanningLeadService>(leads);
                services.AddSingleton<IOpportunityRepository>(new OpportunityEndpointTests.ContractRepository());
                services.PostConfigure<JwtBearerOptions>(PlanningAuthentication.Scheme, options =>
                {
                    options.Events.OnMessageReceived = context =>
                    {
                        if (context.Request.Headers.Authorization != "Bearer owner")
                        {
                            context.NoResult();
                            return Task.CompletedTask;
                        }
                        context.Principal = new ClaimsPrincipal(new ClaimsIdentity([
                            new Claim("tid", tenant), new Claim("oid", owner), new Claim("azp", client), new Claim("scp", "Planning.Manage")
                        ], PlanningAuthentication.Scheme));
                        context.Success();
                        return Task.CompletedTask;
                    };
                });
            }));
    }

    [Fact]
    public async Task Only_the_owner_can_dismiss_a_current_review_and_retry_the_same_choice()
    {
        var store = new Store();
        var owner = Guid.NewGuid().ToString();
        await using var root = new TestWebApplicationFactory();
        await using var factory = Factory(root, store, owner, new NoIntake());
        using var http = factory.CreateClient();
        var now = DateTimeOffset.UtcNow;
        var review = new EditionReview("https://example.org/fictional", "hash", "Fictional", "directory",
            null, null, null, ["fictional"], null, now, now, 1);
        var reviewId = review.Document(now).Id;
        var observations = $"/v1/operations/{EditionReview.Kind}/{reviewId}";
        async Task<HttpStatusCode> Dismiss(string version, string key = "dismiss")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route + "/resolve")
            {
                Content = JsonContent.Create(new { reviewId, action = "Dismiss", idempotencyKey = key })
            };
            request.Headers.TryAddWithoutValidation("If-Match", version);
            request.Headers.Add("Idempotency-Key", key);
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(route)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "dev");
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync(observations,
            (review with { Resolution = "Dismiss", Actor = owner }).Document(now))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsJsonAsync(observations, review.Document(now))).StatusCode);
        var original = store.Row!.Version;
        Assert.Equal(HttpStatusCode.Unauthorized, await Dismiss(original));
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        var list = await http.GetFromJsonAsync<JsonElement>(route);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(reviewId, item.GetProperty("reviewId").GetString());
        Assert.Equal(original, item.GetProperty("etag").GetString());
        Assert.Equal((HttpStatusCode)428, await Dismiss("*"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Dismiss("stale"));
        Assert.Equal(original, store.Row!.Version);
        Assert.Equal(HttpStatusCode.OK, await Dismiss(original));
        var saved = store.Row!;
        Assert.Equal(owner, EditionReview.Read(saved).Actor);
        Assert.Equal("Dismiss", EditionReview.Read(saved).Resolution);
        Assert.Equal(HttpStatusCode.OK, await Dismiss(original));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Dismiss(original, "different"));
        Assert.Equal(saved, store.Row);
        Assert.Empty((await http.GetFromJsonAsync<JsonElement>(route)).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/v1/planning/cadence?offset=-1")).StatusCode);
        var page = await http.GetFromJsonAsync<JsonElement>("/v1/planning/cadence?offset=100&limit=1");
        Assert.Empty(page.GetProperty("links").EnumerateArray());
    }

    [Fact]
    public async Task Overlapping_creation_releases_the_review_with_the_winning_candidate_for_explicit_attachment()
    {
        var store = new Store();
        var owner = Guid.NewGuid().ToString();
        await using var root = new TestWebApplicationFactory();
        await using var factory = Factory(root, store, owner, new Overlap());
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        var now = DateTimeOffset.UtcNow;
        var facts = new EventRecord { Slug = "new", Name = "Fictional", EventType = EventType.Conference,
            Category = EventCategory.Monitor, Priority = Priority.Low };
        var review = new EditionReview("https://example.org/fictional", "hash", "Fictional", "directory",
            null, null, null, ["prior"], facts, now, now, 1);
        var original = await store.SaveAsync(review.Document(now), null, default);

        async Task<HttpResponseMessage> Resolve(string action, string targetSlug, string? targetETag = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route + "/resolve")
            {
                Content = JsonContent.Create(new { reviewId = original!.Document.Id, action, targetSlug, targetETag, idempotencyKey = action })
            };
            request.Headers.TryAddWithoutValidation("If-Match", store.Row!.Version);
            request.Headers.Add("Idempotency-Key", action);
            return await http.SendAsync(request);
        }

        using var invalid = await Resolve("Create", "__new");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(original, store.Row);
        using var conflict = await Resolve("Create", "new");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var result = await conflict.Content.ReadFromJsonAsync<JsonElement>();
        var pending = EditionReview.Read(store.Row!);
        Assert.Equal(store.Row!.Version, result.GetProperty("etag").GetString());
        var candidates = result.GetProperty("candidateSlugs").Deserialize<string[]>();
        Assert.NotNull(candidates);
        Assert.Equal(["prior", "fictional"], candidates);
        Assert.Null(pending.Command);
        Assert.Null(pending.Actor);
        Assert.Null(pending.Resolution);
        using var attached = await Resolve("Attach", "fictional", "\"revision-1\"");
        Assert.Equal(HttpStatusCode.OK, attached.StatusCode);
        Assert.Equal("fictional", EditionReview.Read(store.Row!).Target);
    }

    private sealed class Overlap : IPlanningLeadService
    {
        public async Task<PlanningLeadResult> RecordLeadAsync(PlanningLeadRequest request, string key, string actor,
            Func<CancellationToken, Task<PreparedIngest>> prepare, CancellationToken ct = default)
        {
            var plan = await prepare(ct);
            if (request.Selection is null)
            {
                Assert.Equal("new", request.RequiredNewSlug);
                Assert.Equal(IngestStatus.Created, plan.Result.Status);
                return new(plan.Result with { Status = IngestStatus.NeedsReview, Slug = null, CandidateSlugs = ["fictional"] }, null);
            }
            Assert.Null(request.RequiredNewSlug);
            Assert.Equal(new IngestSelection("fictional", "\"revision-1\""), request.Selection);
            Assert.Equal(IngestStatus.Updated, plan.Result.Status);
            return new(plan.Result, "updated");
        }
    }

    private sealed class NoIntake : IPlanningLeadService
    {
        public Task<PlanningLeadResult> RecordLeadAsync(PlanningLeadRequest request, string key, string actor,
            Func<CancellationToken, Task<PreparedIngest>> prepare, CancellationToken ct = default) =>
            throw new InvalidOperationException("Dismiss must never write an edition.");
    }

    private sealed class Store : IOperationsRepository
    {
        public VersionedOperation? Row { get; private set; }
        public Task<VersionedOperation?> GetAsync(string kind, string id, CancellationToken ct) =>
            Task.FromResult(Row?.Document.Kind == kind && Row.Document.Id == id ? Row : null);
        public Task<VersionedOperation?> SaveAsync(OperationDocument document, string? expectedVersion, CancellationToken ct)
        {
            if (Row?.Version != expectedVersion) return Task.FromResult<VersionedOperation?>(null);
            Row = new(document, Guid.NewGuid().ToString("N"));
            return Task.FromResult<VersionedOperation?>(Row);
        }
        public Task<IReadOnlyList<VersionedOperation>> ListAsync(string kind, DateTimeOffset since, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VersionedOperation>>(Row?.Document.Kind == kind ? [Row] : []);
    }
}
