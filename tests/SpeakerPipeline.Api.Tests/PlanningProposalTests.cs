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

public sealed class PlanningProposalTests
{
    private const string Route = "/v1/planning/opportunities/fictional/proposals";
    private const string Detail = Route + "?packageId=one";
    private const string Brief = Route + "/brief?packageId=one&revision=1";

    [Fact]
    public async Task Approval_and_review_stay_on_the_exact_revision_and_only_requested_copy_leaves_the_package()
    {
        var store = new Store();
        var owner = Guid.NewGuid().ToString();
        var tenant = Guid.NewGuid().ToString();
        var client = Guid.NewGuid().ToString();
        await using var root = new TestWebApplicationFactory();
        await root.Talks.UpsertAsync(new() { Slug = "story", CanonicalTitle = "Fictional story", Lane = Lane.Unclassified });
        await using var factory = root.WithWebHostBuilder(builder => builder
            .UseSetting("Planning:Enabled", "true").UseSetting("Storage:OpportunitiesEnabled", "true")
            .UseSetting("Planning:Audience", Guid.NewGuid().ToString()).UseSetting("Planning:ClientId", client)
            .UseSetting("Dashboard:TenantId", tenant).UseSetting("Dashboard:OwnerObjectId", owner)
            .ConfigureServices(services =>
            {
                services.AddSingleton<IOperationsRepository>(store);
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
        using var http = factory.CreateClient();
        async Task<JsonElement> Write(object command, string? etag = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            var body = JsonSerializer.SerializeToElement(command);
            using var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", body.GetProperty("idempotencyKey").GetString());
            request.Headers.TryAddWithoutValidation(etag is null ? "If-None-Match" : "If-Match", etag ?? "*");
            using var response = await http.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            return expected == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<JsonElement>() : default;
        }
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
        Task Check(string slug, PlanningSubmissionRequest request) =>
            Endpoints.PlanningProposals.ValidateSubmissionAsync(slug, request, store, default);
        await Check("fictional", submission);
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

    private sealed class Store : IOperationsRepository
    {
        private readonly Dictionary<(string, string), VersionedOperation> _rows = [];
        public Task<VersionedOperation?> GetAsync(string kind, string id, CancellationToken ct) =>
            Task.FromResult(_rows.GetValueOrDefault((kind, id)));
        public Task<VersionedOperation?> SaveAsync(OperationDocument document, string? expectedVersion, CancellationToken ct)
        {
            var key = (document.Kind, document.Id);
            if (_rows.GetValueOrDefault(key)?.Version != expectedVersion) return Task.FromResult<VersionedOperation?>(null);
            return Task.FromResult<VersionedOperation?>(_rows[key] = new(document, Guid.NewGuid().ToString("N")));
        }
        public Task<IReadOnlyList<VersionedOperation>> ListAsync(string kind, DateTimeOffset since, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VersionedOperation>>(_rows.Values.Where(r => r.Document.Kind == kind).ToArray());
    }
}
