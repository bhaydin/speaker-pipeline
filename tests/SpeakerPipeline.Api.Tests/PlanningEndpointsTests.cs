using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SpeakerPipeline.Api.Auth;
using SpeakerPipeline.Api.Endpoints;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Tests;

public sealed class PlanningEndpointsTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Owner = "22222222-2222-2222-2222-222222222222";
    private const string Client = "33333333-3333-3333-3333-333333333333";
    private const string Audience = "44444444-4444-4444-4444-444444444444";
    private const string Issuer = "https://login.microsoftonline.com/" + Tenant + "/v2.0";

    [Theory]
    [InlineData(Owner, Client, Audience, "Planning.Manage", 200, null)]
    [InlineData(Owner, Client, Audience, "Planning.Manage", 200, "speaker@example.org")]
    [InlineData(Client, Client, Audience, "Planning.Manage", 403)]
    [InlineData(Owner, Owner, Audience, "Planning.Manage", 403)]
    [InlineData(Owner, Client, Client, "Planning.Manage", 401)]
    [InlineData(Owner, Client, Audience, "User.Read", 403)]
    public async Task Planning_routes_require_the_signed_delegated_owner_and_registered_client(string oid, string azp, string aud, string scope, int status, string? username = null)
    {
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa) { KeyId = "planning-test" };
        var repository = new OpportunityEndpointTests.ContractRepository();
        await using var root = new TestWebApplicationFactory();
        await using var factory = root.WithWebHostBuilder(builder => builder
            .UseSetting("Planning:Enabled", "true").UseSetting("Storage:OpportunitiesEnabled", "true")
            .UseSetting("Planning:Audience", Audience).UseSetting("Planning:ClientId", Client)
            .UseSetting("Dashboard:TenantId", Tenant).UseSetting("Dashboard:OwnerObjectId", Owner)
            .ConfigureServices(services => services.AddSingleton<IOpportunityRepository>(repository)
            .PostConfigure<JwtBearerOptions>(PlanningAuthentication.Scheme, opt =>
            {
                var metadata = new OpenIdConnectConfiguration { Issuer = Issuer };
                metadata.SigningKeys.Add(signingKey);
                opt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
            })));
        using var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/planning/session")).StatusCode);
        var claims = new List<Claim> { new("tid", Tenant), new("oid", oid), new("azp", azp), new("scp", scope) };
        if (username is not null) claims.Add(new("preferred_username", username));
        var token = new JwtSecurityToken(Issuer, aud, claims, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5), new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256));
        http.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        using var result = await http.GetAsync("/v1/planning/session");
        Assert.Equal(status, (int)result.StatusCode);
        if (status != 200) return;
        var session = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Owner, session.GetProperty("ownerId").GetString());
        Assert.Equal(username, session.GetProperty("accountLabel").GetString());
        var page = await http.GetFromJsonAsync<JsonElement>("/v1/planning/opportunities");
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        var slug = item.GetProperty("slug").GetString();
        using var mixed = new HttpRequestMessage(HttpMethod.Post, $"/v1/planning/opportunities/{slug}/actions")
        {
            Content = JsonContent.Create(new { action = "SetOwnerPlan", status = "Drafting", ownerPriority = 1, idempotencyKey = "rank-and-status" })
        };
        mixed.Headers.TryAddWithoutValidation("If-Match", item.GetProperty("eTag").GetString());
        mixed.Headers.Add("Idempotency-Key", "rank-and-status");
        using var rejected = await http.SendAsync(mixed);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Null(repository.LastActor);
        using var update = new HttpRequestMessage(HttpMethod.Post, $"/v1/planning/opportunities/{slug}/actions")
        {
            Content = JsonContent.Create(new { action = "SetOwnerPlan", ownerPriority = 1, note = "Ask about audience fit.", idempotencyKey = "rank-one" })
        };
        update.Headers.TryAddWithoutValidation("If-Match", item.GetProperty("eTag").GetString());
        update.Headers.Add("Idempotency-Key", "rank-one");
        using var saved = await http.SendAsync(update);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var plan = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, plan.GetProperty("ownerPriority").GetInt32());
        Assert.Equal("Ask about audience fit.", plan.GetProperty("userNotes").GetString());
        Assert.Equal(Owner, repository.LastActor);
    }

    [Fact]
    public void Normal_backlog_surfaces_the_follow_up_and_searches_legacy_fields()
    {
        var now = new DateTimeOffset(2028, 2, 10, 18, 0, 0, TimeSpan.Zero);
        var source = new OpportunityRecord { UserStatus = OpportunityStatus.NotPursuing, RevisitYear = 2029,
            Event = new() { Slug = "spring-2028", Name = "Spring 2028", EventType = EventType.Conference, Category = EventCategory.Monitor,
                Priority = Priority.NA, Notes = "legacy interest", StatusDetail = "awaiting speaker brief", NextAction = "check announcement" } };
        var pass = source with { RevisitYear = null, Event = source.Event with { Slug = "summer-2028" } };
        foreach (var text in new[] { "legacy interest", "speaker brief", "announcement" })
        {
            var results = JsonSerializer.SerializeToElement(new PlanningSearch(null, text, null, null, null, null).Execute([source, pass], now),
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
            Assert.Equal(source.Slug, Assert.Single(results.GetProperty("items").EnumerateArray()).GetProperty("slug").GetString());
            var followUp = Assert.Single(results.GetProperty("followUps").EnumerateArray());
            Assert.Equal("AwaitingEdition", followUp.GetProperty("state").GetString());
            Assert.Equal(2029, followUp.GetProperty("revisitYear").GetInt32());
            Assert.Equal(JsonValueKind.Null, followUp.GetProperty("target").ValueKind);
        }
    }

    [Fact]
    public void Open_search_honors_verified_time_and_preserves_uncertainty()
    {
        var now = new DateTimeOffset(2028, 2, 10, 18, 0, 0, TimeSpan.Zero);
        OpportunityRecord Row(string name, DateTimeOffset? cutoff, CfpStatus state = CfpStatus.Open, bool official = true) => new()
        {
            Event = new() { Slug = name, Name = name, EventType = EventType.Conference, Category = EventCategory.Monitor, Priority = Priority.NA,
                CfpStatus = state, CfpDeadline = cutoff, CfpEvidence = new("https://example.org/cfp", now, state, cutoff,
                    cutoff.HasValue ? CfpDeadlinePrecision.ZonedTime : CfpDeadlinePrecision.Rolling, null, official) }
        };
        var rows = new[] { Row("open", now.AddDays(4)), Row("past", now.AddMinutes(-1)), Row("later", now.AddDays(16)),
            Row("rolling", null), Row("unverified", now.AddDays(1), official: false), Row("conflict", now.AddDays(-1), CfpStatus.RevalidateLive),
            Row("owner-pass", now.AddDays(3)) with { UserStatus = OpportunityStatus.NotPursuing } };
        var page = JsonSerializer.SerializeToElement(new PlanningSearch("open", null, null, null, null, 14).Execute(rows, now), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(2, page.GetProperty("confirmedOpen").GetInt32());
        var results = page.GetProperty("items").EnumerateArray().ToDictionary(e => e.GetProperty("slug").GetString()!);
        Assert.Equal(4, results.Count);
        Assert.Equal("2028-02-14 12:00 -06:00", results["open"].GetProperty("localDeadline").GetString());
        Assert.False(results["conflict"].GetProperty("confirmedOpen").GetBoolean());
        Assert.False(results["unverified"].GetProperty("confirmedOpen").GetBoolean());
    }
}
