using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Agents.Discovery;

namespace SpeakerPipeline.Hosting.Functions.Functions;

/// <summary>Checks one configured discovery query from the deployed network and identity.</summary>
public sealed class DiscoverySearchCheck(ISearchAdapter search, IOptions<SearchOptions> options, DiscoveryDiagnostics diagnostics)
{
    [Function(nameof(DiscoverySearchCheck))]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "discovery/search-check")] HttpRequestData request,
        CancellationToken ct)
    {
        var response = request.CreateResponse(HttpStatusCode.OK);
        await response.WriteAsJsonAsync(await CheckAsync(ct), ct);
        return response;
    }

    internal async Task<string> CheckAsync(CancellationToken ct)
    {
        var config = options.Value;
        if (!config.Enabled || config.MaxQueriesPerRun < 1) return "disabled";
        var query = config.Queries.FirstOrDefault(q => !string.IsNullOrWhiteSpace(q));
        if (query is null) return "no_configured_query";

        var hits = await search.SearchAsync(query, 1, ct);
        // The adapter logs its allowlisted provider reason for this invocation. No result URLs leave the host.
        return diagnostics.Snapshot().FirstOrDefault(i => i.Source == "search")?.Code
            ?? (hits.Count == 0 ? "successful_empty" : "successful_hit");
    }
}
