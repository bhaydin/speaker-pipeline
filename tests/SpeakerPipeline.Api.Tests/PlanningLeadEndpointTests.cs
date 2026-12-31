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

public class PlanningLeadEndpointTests
{
    [Fact]
    public async Task Intake_requests_read_only_preparation_and_rejects_legacy_responses_and_key_reuse()
    {
        var tenant = Guid.NewGuid().ToString();
        var owner = Guid.NewGuid().ToString();
        var client = Guid.NewGuid().ToString();
        var leads = new LeadService();
        var upstream = new MockFunction();
        await using var root = new TestWebApplicationFactory();
        await using var factory = root.WithWebHostBuilder(builder => builder
            .UseSetting("Planning:Enabled", "true").UseSetting("Storage:OpportunitiesEnabled", "true")
            .UseSetting("Planning:Audience", Guid.NewGuid().ToString()).UseSetting("Planning:ClientId", client)
            .UseSetting("Dashboard:TenantId", tenant).UseSetting("Dashboard:OwnerObjectId", owner)
            .UseSetting("Planning:IngestEndpoint", "https://agents.example.test/api/discovery/ingest")
            .UseSetting("Planning:IngestFunctionKey", "test-key")
            .ConfigureServices(services =>
            {
                services.AddSingleton<IPlanningLeadService>(leads);
                services.AddSingleton<IOpportunityRepository>(new OpportunityEndpointTests.ContractRepository());
                services.AddHttpClient("planning-ingest").ConfigurePrimaryHttpMessageHandler(() => upstream);
                services.PostConfigure<JwtBearerOptions>(PlanningAuthentication.Scheme, options =>
                {
                    options.Events.OnMessageReceived = context =>
                    {
                        context.Principal = new ClaimsPrincipal(new ClaimsIdentity([
                            new Claim("tid", tenant), new Claim("oid", owner), new Claim("azp", client), new Claim("scp", "Planning.Manage"),
                        ], PlanningAuthentication.Scheme));
                        context.Success();
                        return Task.CompletedTask;
                    };
                });
            }));
        using var http = factory.CreateClient();
        var request = new PlanningLeadRequest("https://fictional.example.test/cfp", "A personal note", null);
        using var noKey = await http.PostAsJsonAsync("/v1/planning/ingest", request);
        Assert.Equal(428, (int)noKey.StatusCode);
        http.DefaultRequestHeaders.Add("Idempotency-Key", "lead-one");
        using var invalid = await http.PostAsJsonAsync("/v1/planning/ingest", request with { RequiredNewSlug = "reserved" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(0, upstream.Calls);
        using var saved = await http.PostAsJsonAsync("/v1/planning/ingest", request);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(owner, leads.Actor);
        Assert.Equal("lead-one", leads.Key);
        Assert.Equal(request, leads.Request);
        Assert.Equal("version", (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("eTag").GetString());
        Assert.Equal("/api/discovery/ingest/prepare", upstream.Path);
        Assert.Equal("prepare", upstream.Body.GetProperty("mode").GetString());
        Assert.False(upstream.Body.TryGetProperty("note", out _));
        Assert.Equal("test-key", upstream.Key);
        upstream.ReturnLegacy = true;
        using var legacy = await http.PostAsJsonAsync("/v1/planning/ingest", request);
        Assert.Equal(HttpStatusCode.BadGateway, legacy.StatusCode);
        leads.Conflict = true;
        using var reused = await http.PostAsJsonAsync("/v1/planning/ingest", request);
        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal(2, upstream.Calls);
        upstream.ReturnLegacy = leads.Conflict = false;
        var classified = request with { Kind = OpportunityKind.CommunityCall, Route = EngagementRoute.StandingApplication,
            ReviewBy = new(2030, 2, 1), ReviewCadenceDays = 30 };
        foreach (var changed in new[] { false, true })
        {
            upstream.Changed = changed;
            using var unselected = await http.PostAsJsonAsync("/v1/planning/ingest", classified);
            Assert.Equal(HttpStatusCode.PreconditionFailed, unselected.StatusCode);
            using var selected = await http.PostAsJsonAsync("/v1/planning/ingest",
                classified with { Selection = new("fictional", "\"revision-1\"") });
            Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
            Assert.Equal(classified.ReviewBy, leads.Prepared?.Facts?.ReviewBy);
            Assert.Equal(IngestStatus.Updated, leads.Prepared?.Result.Status);
        }
    }

    private sealed class LeadService : IPlanningLeadService
    {
        public string? Actor { get; private set; }
        public string? Key { get; private set; }
        public PlanningLeadRequest? Request { get; private set; }
        public bool Conflict { get; set; }
        public PreparedIngest? Prepared { get; private set; }
        public async Task<PlanningLeadResult> RecordLeadAsync(PlanningLeadRequest request, string key, string actor,
            Func<CancellationToken, Task<PreparedIngest>> prepare, CancellationToken ct = default)
        {
            if (Conflict) throw new PlanningLeadKeyConflictException();
            (Actor, Key, Request) = (actor, key, request);
            var plan = await prepare(ct);
            Prepared = plan;
            return new(plan.Result, "version");
        }
    }

    private sealed class MockFunction : HttpMessageHandler
    {
        public bool ReturnLegacy { get; set; }
        public bool Changed { get; set; }
        public int Calls { get; private set; }
        public JsonElement Body { get; private set; }
        public string? Path { get; private set; }
        public string? Key { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Calls++;
            Body = await message.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Path = message.RequestUri!.AbsolutePath;
            Key = message.Headers.GetValues("x-functions-key").Single();
            var result = new IngestResult { Status = Changed ? IngestStatus.Updated : IngestStatus.AlreadyTracked, Message = "Matched.", Slug = "fictional" };
            var facts = (await new OpportunityEndpointTests.ContractRepository().GetAsync("fictional", ct))!;
            return new(HttpStatusCode.OK) { Content = ReturnLegacy ? JsonContent.Create(result) :
                JsonContent.Create(new PreparedIngest(result, Changed ? facts.Event with { ETag = facts.ETag } : null, facts.ETag)) };
        }
    }
}
