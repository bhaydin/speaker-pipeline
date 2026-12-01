using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Hosting.Functions.Functions;

/// <summary>
/// The manual ingestion endpoint (BUILD_PLAN.GO_FORWARD A2). Fetches a single
/// human-supplied URL, extracts + reconciles it at the human-vouched floor, and
/// returns the outcome. Auth required (function key). Both the MCP
/// <c>ingest_event</c> tool and the Telegram <c>/track</c> command reach the one
/// ingest implementation through this endpoint (MCP over HTTP, Telegram
/// in-process via the same <see cref="IEventIngestService"/>).
/// </summary>
public sealed class IngestHttpTrigger(IEventIngestService ingest, ILogger<IngestHttpTrigger> logger)
{
    [Function("IngestHttpTrigger")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "discovery/ingest/{operation?}")] HttpRequestData request,
        CancellationToken ct)
    {
        IngestRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<IngestRequest>(ct);
        }
        catch (System.Text.Json.JsonException ex)
        {
            logger.LogWarning(ex, "Ingest: unparseable request body.");
            var bad = request.CreateResponse(HttpStatusCode.BadRequest);
            await bad.WriteAsJsonAsync(new { error = "Body must be valid JSON and include a non-empty 'url'." }, ct);
            return bad;
        }
        if (body is null || string.IsNullOrWhiteSpace(body.Url))
        {
            var bad = request.CreateResponse(HttpStatusCode.BadRequest);
            await bad.WriteAsJsonAsync(new { error = "Body must include a non-empty 'url'." }, ct);
            return bad;
        }

        // Only the new package serves the /prepare subroute. A caller requiring a read-only
        // plan must use it so an older Function can never interpret its request as legacy intake.
        var operation = ResolveOperation(request.Url, body.Mode);
        if (operation is null)
        {
            var bad = request.CreateResponse(HttpStatusCode.BadRequest);
            await bad.WriteAsJsonAsync(new { error = "Unknown or conflicting intake operation." }, ct);
            return bad;
        }
        if (operation == "prepare")
        {
            var planned = await ingest.PrepareAsync(body.Url, body.Note, body.Selection, ct);
            var preparedResponse = request.CreateResponse(HttpStatusCode.OK);
            await preparedResponse.WriteAsJsonAsync(planned, ct);
            return preparedResponse;
        }
        var result = body.Selection is null ? await ingest.IngestAsync(body.Url, body.Note, ct) :
            await ingest.IngestReviewedAsync(body.Url, body.Note, body.Selection, ct);

        // The URL was well-formed but not usable — report as 422 so callers can distinguish
        // a bad request from a page that simply wasn't an event.
        var status = result.Status is IngestStatus.FetchFailed or IngestStatus.NotAnEvent or IngestStatus.LowConfidence
            ? HttpStatusCode.UnprocessableEntity
            : HttpStatusCode.OK;

        var response = request.CreateResponse(status);
        await response.WriteAsJsonAsync(result, ct);
        return response;
    }

    internal static string? ResolveOperation(Uri requestUrl, string? requestedMode)
        => (requestUrl.Segments.Last().TrimEnd('/'), requestedMode) switch
        {
            ("prepare", null or "prepare") or ("ingest", "prepare") => "prepare",
            ("ingest", null or "apply") => "apply",
            _ => null,
        };

    private sealed record IngestRequest(string Url, string? Note, IngestSelection? Selection, string? Mode);
}
