using Azure;
using SpeakerPipeline.Api.Auth;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Endpoints;

public static class InventoryEndpoints
{
    public static IEndpointRouteBuilder MapInventoryApi(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/v1/admin/data/inventory", async (InventoryRequest request, IConfiguration config, IServiceProvider services, CancellationToken ct) =>
        {
            if (!config.GetValue<bool>("Maintenance:Enabled")) return Results.NotFound();
            if (!config.GetValue<bool>("Storage:OpportunitiesEnabled") || (request.Apply && !config.GetValue<bool>("Maintenance:FreezeWrites")))
                return Results.Conflict(new { error = "Inventory writes require authoritative opportunities and frozen writers." });
            try { return Results.Ok(await services.GetRequiredService<IInventoryReconciliationService>().ExecuteAsync(request, ct)); }
            catch (ArgumentException e) { return Results.Problem(e.Message, statusCode: 400); }
            catch (InvalidOperationException e) { return Results.Problem(e.Message, statusCode: 409); }
            catch (RequestFailedException e) when (e.Status is 404 or 409 or 412)
            { return Results.Problem("Inventory changed. Inspect the private preview and receipts.", statusCode: 409); }
        }).RequireAuthorization(AuthExtensions.MaintenancePolicyName).ExcludeFromDescription();
        return routes;
    }
}
