using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace SpeakerPipeline.Api.Auth;

/// <summary>Delegated access for a private planning client in the dashboard owner's tenant.</summary>
internal static class PlanningAuthentication
{
    public const string Scheme = "PlanningBearer";
    public const string Policy = "PlanningOwner";
    public const string Scope = "Planning.Manage";

    public static void AddPlanningAuthentication(this IServiceCollection services, IConfiguration config)
    {
        var tenant = RequiredGuid(config, "Dashboard:TenantId");
        var owner = RequiredGuid(config, "Dashboard:OwnerObjectId");
        var audience = RequiredGuid(config, "Planning:Audience");
        var client = RequiredGuid(config, "Planning:ClientId");
        var issuer = $"https://login.microsoftonline.com/{tenant}/v2.0";
        services.AddAuthentication().AddJwtBearer(Scheme, options =>
        {
            options.Authority = issuer;
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidAudience = audience, ValidIssuer = issuer,
                ValidateAudience = true, ValidateIssuer = true, ValidateLifetime = true,
                ValidateIssuerSigningKey = true, NameClaimType = "oid",
            };
        });
        services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme).RequireAuthenticatedUser()
            .RequireAssertion(context => CanManage(context.User, tenant, owner, client))));
    }

    internal static bool CanManage(ClaimsPrincipal user, string tenant, string owner, string client)
        => DashboardAuthentication.IsOwner(user, tenant, owner)
           && string.Equals(user.FindFirstValue("azp"), client, StringComparison.OrdinalIgnoreCase)
           && (user.FindFirstValue("scp") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(Scope, StringComparer.Ordinal);

    private static string RequiredGuid(IConfiguration config, string key)
        => Guid.TryParse(config[key], out var value) && value != Guid.Empty
            ? value.ToString() : throw new InvalidOperationException($"{key} must identify the registered owner or planning application.");
}
