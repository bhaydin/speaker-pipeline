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

public sealed class PlanningCatalogTests
{
    private const string Route = "/v1/planning/talks/evidence";
    private static readonly TalkRecord Legacy = new() { Slug = "legacy", CanonicalTitle = "Legacy title", Lane = Lane.AgentOps, CatalogTalkId = "old-id" };
    private static readonly CatalogSource Source = new("synthetic", "sample.yaml", "revision", "hash");
    private static readonly CatalogTalk Talk = new()
    {
        TalkId = "sample", CurrentVersionId = "new", Title = "Current title", PriorTitles = ["Earlier title"],
        Audiences = ["architects"], Formats = ["workshop"], DurationsMinutes = [45], Eligible = false, Source = Source
    };
    private static readonly CatalogDelivery Delivery = new()
    {
        TalkId = "sample", DeliveryId = "one", EventName = "Fictional Forum", SessionTitle = "Earlier title",
        Date = DateTimeOffset.UnixEpoch, Status = "completed", Source = Source
    };

    [Fact]
    public async Task Only_the_owner_can_read_reviewed_mappings_and_separate_delivery_from_readiness()
    {
        var snapshot = new CatalogSnapshot
        {
            GenerationId = "generation", SyncedAtUtc = DateTimeOffset.UnixEpoch,
            Talks = [Talk, Talk with { TalkId = "unmapped", CurrentVersionId = "other", Title = "Unmapped title", PriorTitles = [] }],
            LegacyTalkAliases = new Dictionary<string, string> { ["legacy"] = Talk.TalkId },
            Versions =
            [
                new() { TalkId = "sample", VersionId = "old", Title = "Earlier title", Source = Source },
                new() { TalkId = "sample", VersionId = "new", Title = Talk.Title, Abstract = "Proposal only", Source = Source },
                new() { TalkId = "unmapped", VersionId = "other", Title = "Unmapped title", Source = Source }
            ],
            Deliveries =
            [
                Delivery,
                Delivery with { DeliveryId = "two", Date = Delivery.Date!.Value.AddDays(1), Status = "planned" },
                Delivery with { DeliveryId = "unrelated", TalkId = null }
            ],
            PublicArtifacts =
            [
                new("sample.pdf", "https://example.org/sample.pdf", "one", false),
                new("private.pdf", "https://example.org/private.pdf", "unrelated", false)
            ]
        };
        await using var root = new TestWebApplicationFactory();
        await root.Talks.UpsertAsync(Legacy);
        await using var factory = root.WithWebHostBuilder(builder => Configure(builder, new Catalog(snapshot)));
        using var http = factory.CreateClient();
        using var anonymous = await http.GetAsync(Route);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        var search = await http.GetFromJsonAsync<JsonElement>(Route + "?text=earlier");
        var hit = Assert.Single(search.GetProperty("matches").GetProperty("items").EnumerateArray());
        Assert.Equal("sample", hit.GetProperty("talkId").GetString());
        Assert.Equal("legacy", Assert.Single(hit.GetProperty("legacySlugs").EnumerateArray()).GetString());
        var unmapped = await http.GetFromJsonAsync<JsonElement>(Route + "?text=unmapped");
        Assert.Empty(Assert.Single(unmapped.GetProperty("matches").GetProperty("items").EnumerateArray()).GetProperty("legacySlugs").EnumerateArray());
        using var response = await http.GetAsync(Route + "?talkSlug=legacy&limit=1");
        Assert.True(response.Headers.CacheControl?.NoStore);
        var detail = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("generation", detail.GetProperty("generationId").GetString());
        Assert.Equal(DateTimeOffset.UnixEpoch, detail.GetProperty("checkedAtUtc").GetDateTimeOffset());
        Assert.Equal("unknown", detail.GetProperty("readiness").GetString());
        var evidence = detail.GetProperty("evidence");
        Assert.Equal("draft", evidence.GetProperty("lifecycle").GetString());
        Assert.False(evidence.GetProperty("eligible").GetBoolean());
        Assert.Equal("architects", evidence.GetProperty("audiences")[0].GetString());
        Assert.Equal(45, evidence.GetProperty("durationsMinutes")[0].GetInt32());
        Assert.Equal("revision", evidence.GetProperty("source").GetProperty("commitSha").GetString());
        Assert.Equal(1, evidence.GetProperty("versions").GetProperty("nextOffset").GetInt32());
        Assert.Equal("new", SingleItem(evidence, "versions").GetProperty("versionId").GetString());
        Assert.Equal("planned", SingleItem(evidence, "deliveries").GetProperty("status").GetString());
        Assert.Equal("one", SingleItem(evidence, "artifacts").GetProperty("deliveryId").GetString());
        var next = (await http.GetFromJsonAsync<JsonElement>(Route + "?talkId=sample&offset=1&limit=1")).GetProperty("evidence");
        Assert.Equal("old", SingleItem(next, "versions").GetProperty("versionId").GetString());
        Assert.Equal("completed", SingleItem(next, "deliveries").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("deliveries").GetProperty("nextOffset").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(Route + "?limit=21")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(Route + "?talkSlug=legacy&talkId=sample")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Route + "?talkId=missing")).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_summary_still_works_when_catalog_is_empty_or_unavailable(bool unavailable)
    {
        await using var root = new TestWebApplicationFactory();
        await root.Talks.UpsertAsync(Legacy);
        await using var factory = root.WithWebHostBuilder(builder => Configure(builder, new Catalog(unavailable ? null : new())));
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", "owner");
        var summaries = await http.GetFromJsonAsync<JsonElement>("/v1/planning/talks");
        Assert.Equal("old-id", Assert.Single(summaries.EnumerateArray()).GetProperty("catalogTalkId").GetString());
        var result = await http.GetFromJsonAsync<JsonElement>(Route + "?talkSlug=legacy");
        Assert.Equal("unavailable", result.GetProperty("availability").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("evidence").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("checkedAtUtc").ValueKind);
        Assert.Equal("legacy", result.GetProperty("legacy")[0].GetProperty("slug").GetString());
        Assert.DoesNotContain("sensitive", result.ToString());
    }

    private static JsonElement SingleItem(JsonElement evidence, string section) =>
        Assert.Single(evidence.GetProperty(section).GetProperty("items").EnumerateArray());

    private static void Configure(IWebHostBuilder builder, ICatalogRepository catalog)
    {
        var tenant = Guid.NewGuid().ToString();
        var owner = Guid.NewGuid().ToString();
        var client = Guid.NewGuid().ToString();
        builder.UseSetting("Planning:Enabled", "true").UseSetting("Storage:OpportunitiesEnabled", "true")
            .UseSetting("Catalog:Enabled", "true")
            .UseSetting("Planning:Audience", Guid.NewGuid().ToString()).UseSetting("Planning:ClientId", client)
            .UseSetting("Dashboard:TenantId", tenant).UseSetting("Dashboard:OwnerObjectId", owner)
            .ConfigureServices(services =>
            {
                services.AddSingleton(catalog);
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
            });
    }

    private sealed class Catalog(CatalogSnapshot? snapshot) : ICatalogRepository
    {
        public Task<CatalogSnapshot> GetAsync(CancellationToken ct) => Task.FromResult(snapshot ?? throw new HttpRequestException("sensitive"));
        public Task<bool> EnqueueAsync(CatalogSyncRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogSyncJob?> ClaimAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task CompleteAsync(string id, CatalogJobCompletion request, CancellationToken ct) => throw new NotSupportedException();
        public Task PublishAsync(CatalogPublishRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<CatalogExtraction?> GetExtractionAsync(string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveExtractionAsync(CatalogExtraction extraction, CancellationToken ct) => throw new NotSupportedException();
    }
}
