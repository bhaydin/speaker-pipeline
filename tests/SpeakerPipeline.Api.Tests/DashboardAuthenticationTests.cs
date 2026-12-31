using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using SpeakerPipeline.Api.Auth;

namespace SpeakerPipeline.Api.Tests;

public sealed class DashboardAuthenticationTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Owner = "22222222-2222-2222-2222-222222222222";
    private const string SiteOrigin = "https://planning.example.org";

    [Theory]
    [InlineData(null, null)]
    [InlineData(SiteOrigin, SiteOrigin)]
    [InlineData(SiteOrigin + "/", SiteOrigin)]
    [InlineData("http://planning.example.org", null)]
    [InlineData("https://user@planning.example.org", null)]
    [InlineData("https://planning.example.org/connect", null)]
    [InlineData("https://planning.example.org/?next=elsewhere", null)]
    [InlineData("https://planning.example.org/#here", null)]
    public void Only_a_configured_HTTPS_origin_becomes_a_navigation_link(string? value, string? expected)
        => Assert.Equal(expected, DashboardAuthentication.IntegrationOrigin(value));

    [Theory]
    [InlineData("speaker@example.org", "other@example.org", "Fictional speaker", "speaker@example.org")]
    [InlineData(" ", "other@example.org", "Fictional speaker", "other@example.org")]
    [InlineData(null, null, "Fictional speaker", "Fictional speaker")]
    [InlineData(null, null, Owner, null)]
    [InlineData(null, null, null, null)]
    public void Account_label_uses_only_display_claims(string? username, string? email, string? name, string? expected)
    {
        var identity = new ClaimsIdentity([new Claim("oid", Owner)], "test", "oid", "roles");
        if (username is not null) identity.AddClaim(new Claim("preferred_username", username));
        if (email is not null) identity.AddClaim(new Claim("email", email));
        if (name is not null) identity.AddClaim(new Claim("name", name));
        Assert.Equal(expected, DashboardAuthentication.AccountLabel(new ClaimsPrincipal(identity)));
    }

    [Theory]
    [InlineData(Tenant, Owner, true, true)]
    [InlineData("33333333-3333-3333-3333-333333333333", Owner, true, false)]
    [InlineData(Tenant, "33333333-3333-3333-3333-333333333333", true, false)]
    [InlineData(Tenant, Owner, false, false)]
    public void Exact_authenticated_tenant_and_owner_are_required(string tenant, string owner, bool authenticated, bool expected)
    {
        var identity = new ClaimsIdentity([new Claim("tid", tenant), new Claim("oid", owner)], authenticated ? "test" : null);
        Assert.Equal(expected, DashboardAuthentication.IsOwner(new ClaimsPrincipal(identity), Tenant, Owner));
    }

    [Theory]
    [InlineData("/dashboard/logout", false)]
    [InlineData("/dashboard/logout/", true)]
    public async Task Cookie_mutations_require_csrf_and_logout_clears_the_session(string logoutPath, bool freezeWrites)
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis, freezeWrites);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var initial = await client.GetFromJsonAsync<Session>("/v1/dashboard/session");
        Assert.Equal(new Session(false, null, null, null), initial);
        using var login = await client.GetAsync("/dashboard/login");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var session = await client.GetFromJsonAsync<Session>("/v1/dashboard/session");
        Assert.True(session!.Authenticated);
        Assert.Equal(SiteOrigin, session.IntegrationOrigin);
        Assert.Equal("Local owner", session.AccountLabel);
        Assert.False(string.IsNullOrWhiteSpace(session.RequestToken));
        using var rejected = await client.PostAsync(logoutPath, null);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.True((await client.GetFromJsonAsync<Session>("/v1/dashboard/session"))!.Authenticated);
        if (freezeWrites)
        {
            using var write = new HttpRequestMessage(HttpMethod.Post, "/v1/events") { Content = JsonContent.Create(new { }) };
            write.Headers.Add("X-CSRF-TOKEN", session.RequestToken);
            using var frozen = await client.SendAsync(write);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, frozen.StatusCode);
        }
        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, logoutPath);
        logoutRequest.Headers.Add("X-CSRF-TOKEN", session.RequestToken);
        using var logout = await client.SendAsync(logoutRequest);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(initial, await client.GetFromJsonAsync<Session>("/v1/dashboard/session"));
    }

    [Fact]
    public async Task Existing_machine_bearer_api_keeps_working_with_dashboard_enabled()
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IClaimsTransformation, OwnerBearerClaims>()));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "dev");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/events");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var session = await client.GetAsync("/v1/dashboard/session");
        Assert.True(session.Headers.CacheControl?.NoStore);
        Assert.Equal(new Session(false, null, null, null), await session.Content.ReadFromJsonAsync<Session>());
    }

    [Theory]
    [InlineData(true, "https")]
    [InlineData(false, "http")]
    public async Task Proxied_oidc_challenge_preserves_https_without_trusting_forwarded_host(bool forwarding, string expectedScheme)
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = basis.WithWebHostBuilder(builder => builder
            .UseSetting("ForwardedHeaders_Enabled", forwarding.ToString())
            .UseSetting("Dashboard:Enabled", "true")
            .UseSetting("Dashboard:AllowLocalSignIn", "false")
            .UseSetting("Dashboard:TenantId", Tenant)
            .UseSetting("Dashboard:OwnerObjectId", Owner)
            .UseSetting("Dashboard:ClientId", "synthetic-client")
            .UseSetting("Dashboard:ClientSecret", "synthetic-secret")
            .ConfigureServices(services => services.PostConfigure<OpenIdConnectOptions>(DashboardAuthentication.OidcScheme, options =>
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(new()
                {
                    Issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0",
                    AuthorizationEndpoint = "https://identity.example.org/authorize",
                    TokenEndpoint = "https://identity.example.org/token",
                }))));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://pipeline.example.org"), AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/dashboard/login");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "attacker.example.org");
        request.Headers.Add("X-Forwarded-For", "198.51.100.10");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var authorization = response.Headers.Location!;
        Assert.Equal("identity.example.org", authorization.Host);
        var query = QueryHelpers.ParseQuery(authorization.Query);
        Assert.Equal($"{expectedScheme}://pipeline.example.org/signin-dashboard", query["redirect_uri"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal("select_account", query["prompt"].ToString());
        if (forwarding)
        {
            var options = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
            Assert.Equal(ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
            Assert.Equal(1, options.ForwardLimit);
        }
    }

    [Fact]
    public async Task Anonymous_dashboard_api_never_exposes_pipeline_data()
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/v1/opportunities");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(true, "")]
    [InlineData(true, "*.example.org")]
    [InlineData(false, "backstage.example.org")]
    public async Task Root_redirect_requires_an_enabled_dashboard_and_explicit_hostname(bool enabled, string host)
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis).WithWebHostBuilder(builder => builder
            .UseSetting("Dashboard:Enabled", enabled.ToString())
            .UseSetting("Dashboard:RootHost", host));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("https://backstage.example.org/");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task Dashboard_host_root_redirects_locally_and_leaves_the_API_host_unchanged(string method)
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis).WithWebHostBuilder(builder =>
            builder.UseSetting("Dashboard:RootHost", "backstage.example.org"));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://backstage.example.org/?returnUrl=https://other.example.org");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/dashboard/", response.Headers.Location?.OriginalString);

        using var landing = await client.GetAsync("https://backstage.example.org/dashboard/");
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        using var originalRequest = new HttpRequestMessage(new HttpMethod(method), "https://api.example.org/");
        using var original = await client.SendAsync(originalRequest);
        Assert.Equal(HttpStatusCode.NotFound, original.StatusCode);
        using var originalDashboard = await client.GetAsync("https://api.example.org/dashboard/");
        Assert.Equal(HttpStatusCode.OK, originalDashboard.StatusCode);
        using var data = await client.GetAsync("https://backstage.example.org/v1/opportunities");
        Assert.Equal(HttpStatusCode.Unauthorized, data.StatusCode);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("OPTIONS")]
    public async Task Unsupported_root_methods_return_405_only_on_the_dashboard_host(string method)
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis).WithWebHostBuilder(builder =>
            builder.UseSetting("Dashboard:RootHost", "backstage.example.org"));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var dashboardRequest = new HttpRequestMessage(new HttpMethod(method), "https://backstage.example.org/");
        using var dashboard = await client.SendAsync(dashboardRequest);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, dashboard.StatusCode);
        Assert.Equal(["GET", "HEAD"], dashboard.Content.Headers.Allow);

        using var apiRequest = new HttpRequestMessage(new HttpMethod(method), "https://api.example.org/");
        using var api = await client.SendAsync(apiRequest);
        Assert.Equal(HttpStatusCode.NotFound, api.StatusCode);
        Assert.Empty(api.Content.Headers.Allow);
    }

    [Theory]
    [InlineData("/dashboard")]
    [InlineData("/dashboard/")]
    public async Task Dashboard_shell_does_not_redirect_to_itself(string path)
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("<base href=\"/dashboard/\"", page);
        Assert.Contains("Speaker Pipeline — Dashboard", page);
        Assert.DoesNotContain(SiteOrigin, page);
    }

    [Fact]
    public async Task Denied_page_offers_dashboard_account_chooser_without_private_details()
    {
        await using var basis = new TestWebApplicationFactory();
        await using var app = Configure(basis);
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/dashboard/access-denied");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("Speaker Pipeline — Dashboard", page);
        Assert.Contains("href=\"/dashboard/login\"", page);
        Assert.DoesNotContain(SiteOrigin, page);
        Assert.DoesNotContain(Tenant, page);
        Assert.DoesNotContain(Owner, page);
    }

    private static WebApplicationFactory<Program> Configure(TestWebApplicationFactory basis, bool freezeWrites = false)
        => basis.WithWebHostBuilder(builder => builder
            .UseSetting("Maintenance:FreezeWrites", freezeWrites.ToString())
            .UseSetting("Dashboard:Enabled", "true")
            .UseSetting("Dashboard:AllowLocalSignIn", "true")
            .UseSetting("Dashboard:TenantId", Tenant)
            .UseSetting("Dashboard:OwnerObjectId", Owner)
            .UseSetting("Dashboard:IntegrationOrigin", SiteOrigin));

    private sealed record Session(bool Authenticated, string? RequestToken, string? AccountLabel, string? IntegrationOrigin);

    private sealed class OwnerBearerClaims : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            if (principal.Identity is ClaimsIdentity { AuthenticationType: "Bearer" } identity && !identity.HasClaim("tid", Tenant))
                identity.AddClaims([new Claim("tid", Tenant), new Claim("oid", Owner), new Claim("preferred_username", "speaker@example.org")]);
            return Task.FromResult(principal);
        }
    }
}
