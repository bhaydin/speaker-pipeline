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
                services.AddSingleton<IOpportunityRepository>(leads as IOpportunityRepository ?? new OpportunityEndpointTests.ContractRepository());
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
    public async Task Attaching_standing_facts_preserves_the_owner_and_reopens_only_for_material_changes()
    {
        var store = new Store();
        var owner = Guid.NewGuid().ToString();
        var intake = new StandingIntake();
        await using var root = new TestWebApplicationFactory();
        await using var factory = Factory(root, store, owner, intake);
        using var http = factory.CreateClient();
        var now = DateTimeOffset.UtcNow;
        var facts = intake.Current.Event with { Slug = "review", Notes = null, Kind = OpportunityKind.CommunityCall,
            Route = EngagementRoute.StandingApplication, ReviewBy = new(2033, 3, 1), ReviewCadenceDays = 30 };
        var review = new EditionReview("https://example.org/forum", "hash", "Forum", "Standing",
            null, null, null, ["forum", "second"], facts, now, now, 1);
        var original = (await store.SaveAsync(review.Document(now), null, default))!;
        var reviewId = original.Document.Id;
        async Task<HttpStatusCode> Attach()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route + "/resolve")
            {
                Content = JsonContent.Create(new { reviewId, action = "Attach", targetSlug = intake.Current.Slug,
                    targetETag = intake.Current.ETag, idempotencyKey = "attach" })
            };
            request.Headers.Authorization = new("Bearer", "owner");
            request.Headers.TryAddWithoutValidation("If-Match", store.Row!.Version);
            request.Headers.Add("Idempotency-Key", "attach");
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }
        async Task<HttpStatusCode> Observe(EditionReview next, string version)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"/v1/operations/{EditionReview.Kind}/{reviewId}")
                { Content = JsonContent.Create(next.Document(now)) };
            request.Headers.Authorization = new("Bearer", "dev");
            request.Headers.TryAddWithoutValidation("If-Match", version);
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }

        var target = intake.Current;
        intake.Current = target with { Event = target.Event with { CfpDeadline = now.AddDays(1) } };
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Attach());
        Assert.Null(EditionReview.Read(store.Row!).Command);
        Assert.Null(intake.Saved);
        intake.Current = target;
        Assert.Equal(HttpStatusCode.OK, await Attach());
        var saved = Assert.IsType<EventRecord>(intake.Saved);
        Assert.Equal(target.Event.Notes, saved.Notes);
        Assert.Equal(target.Event.Category, saved.Category);
        Assert.Equal(target.ETag, saved.ETag);
        Assert.Equal(facts.Kind, saved.Kind);
        Assert.Equal(facts.Route, saved.Route);
        Assert.Equal(facts.ReviewBy, saved.ReviewBy);
        Assert.Equal(facts.ReviewCadenceDays, saved.ReviewCadenceDays);
        Assert.Contains(review.Url, saved.EditionSourceUrls!);

        var resolved = store.Row!;
        var same = review with { PageHash = "new", Proposed = facts with { ReviewBy = new(2033, 4, 1) } };
        var changed = same with { Proposed = same.Proposed! with { Route = EngagementRoute.SponsorOnly } };
        Assert.Equal(HttpStatusCode.Conflict, await Observe(same, resolved.Version));
        Assert.Equal(HttpStatusCode.Conflict, await Observe(changed, original.Version));
        Assert.Equal(resolved, store.Row);
        Assert.Equal(HttpStatusCode.OK, await Observe(changed, resolved.Version));
        Assert.Null(EditionReview.Read(store.Row!).Resolution);
        intake.Current = target with { Event = saved, ETag = "revision-2" };
        Assert.Equal(HttpStatusCode.OK, await Attach());
        Assert.Equal(EngagementRoute.SponsorOnly, intake.Saved!.Route);
        Assert.Equal(facts.ReviewBy, intake.Saved.ReviewBy);
    }

    private sealed class StandingIntake : IPlanningLeadService, IOpportunityRepository
    {
        public OpportunityRecord Current { get; set; } = new()
        {
            ETag = "revision-1", Event = new() { Slug = "forum", Name = "Forum", EventType = EventType.UserGroup,
                Category = EventCategory.Outreach, Priority = Priority.Low, Notes = "Keep this note." }
        };
        public EventRecord? Saved { get; private set; }
        public Task<OpportunityRecord?> GetAsync(string slug, CancellationToken ct) =>
            Task.FromResult<OpportunityRecord?>(slug == Current.Slug ? Current : null);
        public async Task<PlanningLeadResult> RecordLeadAsync(PlanningLeadRequest request, string key, string actor,
            Func<CancellationToken, Task<PreparedIngest>> prepare, CancellationToken ct)
        {
            Assert.Equal(new IngestSelection(Current.Slug, Current.ETag), request.Selection);
            var plan = await prepare(ct);
            Saved = plan.Facts;
            return new(plan.Result, "updated");
        }
        public Task<IReadOnlyList<OpportunityRecord>> GetAllAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetHistoryAsync(string slug, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetFeedbackAsync(int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<OpportunityRecord> ApplyActionAsync(string slug, OpportunityActionRequest request, string expectedETag, string actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<OpportunityRecord> ApplyDecisionAsync(OpportunityScoringRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<OpportunityRecord> UpsertFactsAsync(EventRecord record, CancellationToken ct) => throw new NotSupportedException();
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
