using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpeakerPipeline.Api.Auth;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Endpoints;

internal static class PlanningEndpoints
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static void MapPlanning(this WebApplication app)
    {
        var group = app.MapGroup("/v1/planning").RequireAuthorization(PlanningAuthentication.Policy);
        group.AddEndpointFilter(async (context, next) =>
        {
            if (!app.Configuration.GetValue<bool>("Storage:OpportunitiesEnabled")) return Results.StatusCode(503);
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (OpportunityConflictException ex) { return Results.Json(new { error = ex.Message, currentVersion = ex.Current?.ETag }, statusCode: 412); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        group.MapGet("/session", (ClaimsPrincipal user) => new
        {
            connected = true,
            ownerId = user.FindFirstValue("oid"),
            accountLabel = DashboardAuthentication.AccountLabel(user),
        });
        group.MapGet("/opportunities", async ([AsParameters] PlanningSearch query, IOpportunityRepository repo, TimeProvider clock, CancellationToken ct) =>
            query.Execute(await repo.GetAllAsync(ct), clock.GetUtcNow()));
        group.MapGet("/opportunities/{slug}", async (string slug, IOpportunityRepository repo, ISubmissionRepository submissions, TimeProvider clock, CancellationToken ct) =>
        {
            var o = await repo.GetAsync(slug, ct);
            if (o == null) return Results.NotFound();
            var history = await repo.GetHistoryAsync(slug, ct);
            return Results.Ok(new { edition = PlanningSearch.Summary(o, TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"), clock.GetUtcNow()),
                o.UserNotes, pipelineNotes = o.Event.Notes, o.Event.SourceSeenOn, o.Event.EditionSourceUrls,
                o.DeclineReason, o.PlacementSource, o.DoNotResurface, o.RecordedSubmissionStatus, rationale = o.LatestDecision?.Rationale,
                suggestedTalks = o.LatestDecision?.MatchedTalks.Select(t => new { t.TalkId, t.Title }),
                submissions = await submissions.GetForEventAsync(slug, ct),
                history = history.Take(50).Select(h => new { h.Id, h.Kind, h.AtUtc, h.Actor, h.Status, h.Reason }) });
        });
        group.MapGet("/talks", async (ITalkRepository talks, CancellationToken ct) =>
            (await talks.GetAllAsync(ct)).Select(t => new { t.Slug, t.CanonicalTitle, t.CatalogTalkId, t.Retired }));
        group.MapGet("/talks/evidence", PlanningCatalogQuery.ReadAsync);
        group.MapPlanningReadiness();
        group.MapPlanningProposals();
        group.MapPost("/talks/register", async (PlanningTalkRequest request, HttpContext context, IPlanningTalkService service, CancellationToken ct) =>
        {
            var headers = context.Request.Headers;
            if (headers["Idempotency-Key"].ToString() != request.IdempotencyKey || string.IsNullOrWhiteSpace(request.IdempotencyKey))
                return Results.StatusCode(428);
            string? version = null;
            if (request.Operation == PlanningTalkOperation.Create)
            {
                if (headers.IfNoneMatch != "*" || headers.IfMatch.Count != 0) return Results.StatusCode(428);
            }
            else if (headers.IfNoneMatch.Count != 0 || !Conditional(context, request.IdempotencyKey, out version))
                return Results.StatusCode(428);
            try { return Results.Ok(await service.RegisterAsync(request, version, context.User.FindFirstValue("oid")!, ct)); }
            catch (PlanningTalkMatchException ex)
            {
                return Results.Conflict(new { error = ex.Message, ex.Slugs, ex.CatalogIds });
            }
        });
        group.MapGet("/opportunities/{slug}/submissions/reconcile",
            (string slug, string[] submissionId, IPlanningSubmissionService service, CancellationToken ct) =>
                service.ReconcileAsync(slug, submissionId, ct));
        group.MapPost("/opportunities/{slug}/actions", async (string slug, OpportunityActionRequest action, HttpContext context, IOpportunityRepository repo, CancellationToken ct) =>
        {
            if (!Conditional(context, action.IdempotencyKey, out var version)) return Results.StatusCode(428);
            if (action.Action is not (OpportunityAction.SetOwnerPlan or OpportunityAction.AppendNote or OpportunityAction.DeclineEdition or OpportunityAction.DeferEdition
                or OpportunityAction.CancelRevisit or OpportunityAction.SetStatus or OpportunityAction.Drop or OpportunityAction.Restore))
                return Results.BadRequest(new { error = "Unsupported planning action." });
            if (action.Status.HasValue && action.Action != OpportunityAction.SetStatus)
                return Results.BadRequest(new { error = "Use SetStatus to change the board status." });
            if (action.Action == OpportunityAction.SetStatus && action.Status is not (OpportunityStatus.New or OpportunityStatus.Monitor or OpportunityStatus.Outreach or OpportunityStatus.SubmitNow or OpportunityStatus.Drafting))
                return Results.BadRequest(new { error = "Use an edition decision or record a confirmed per-talk submission." });
            var saved = await repo.ApplyActionAsync(slug, action, version, context.User.FindFirstValue("oid")!, ct);
            return Results.Ok(new { saved.Slug, saved.ETag, saved.Status, saved.OwnerPriority, saved.OwnerNextAction, saved.ProposedTalkAngle,
                saved.UserNotes, saved.DeclineReason, saved.RevisitYear, saved.DoNotResurface });
        });
        group.MapPost("/opportunities/{slug}/submissions", async (string slug, PlanningSubmissionRequest submission, HttpContext context, IPlanningSubmissionService service, CancellationToken ct) =>
        {
            if (!Conditional(context, submission.IdempotencyKey, out var version)) return Results.StatusCode(428);
            if (submission.Lineage?.ProposalRevision is not null)
                await PlanningProposals.ValidateSubmissionAsync(slug, submission,
                    context.RequestServices.GetRequiredService<IOperationsRepository>(), ct);
            var result = await service.RecordAsync(slug, submission, version, context.User.FindFirstValue("oid")!, ct);
            return Results.Ok(new { result.Submission, result.Opportunity.ETag, result.Opportunity.Status, result.Opportunity.RecordedSubmissionStatus });
        });
        group.MapPost("/ingest", Ingest);
        group.MapEditionReviews();
        group.MapGet("/cadence", async (IOpportunityRepository board, IConfiguration config, IServiceProvider services,
            TimeProvider clock, int? offset, int? limit, CancellationToken ct) =>
        {
            if (offset < 0 || limit is < 1 or > 100) return Results.BadRequest();
            var catalog = config.GetValue<bool>("Catalog:Enabled")
                ? await services.GetRequiredService<ICatalogRepository>().GetAsync(ct) : null;
            var view = SpeakingCadence.Build(await board.GetAllAsync(ct), catalog, clock.GetUtcNow());
            return Results.Ok(new { view.Months, view.Yield, view.GenerationId, totalLinks = view.Links.Length,
                links = view.Links.Skip(offset ?? 0).Take(limit ?? 25) });
        });
    }

    private static bool Conditional(HttpContext context, string key, out string version)
    {
        version = context.Request.Headers.IfMatch.ToString();
        return version.Length > 0 && version != "*" && !string.IsNullOrWhiteSpace(key) && key.Length <= 200
            && context.Request.Headers["Idempotency-Key"].ToString() == key;
    }

    private static async Task<IResult> Ingest(PlanningLeadRequest request, HttpContext context, IHttpClientFactory factory, IConfiguration config,
        IPlanningLeadService leads, CancellationToken ct)
    {
        var key = context.Request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 160) return Results.StatusCode(428);
        if (request.RequiredNewSlug is not null || !Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 ||
            request.Note?.Length > 8000 || request.Selection is { } selected && (!SlugSanitizer.IsValid(selected.Slug) ||
                string.IsNullOrWhiteSpace(selected.ETag) || selected.ETag == "*"))
            return Results.BadRequest(new { error = "Supply an event URL and an optional note up to 8000 characters." });
        try
        {
            var saved = await leads.RecordLeadAsync(request, key, context.User.FindFirstValue("oid")!, Prepare, ct);
            var result = saved.Ingest;
            return Results.Ok(new { result.Status, result.Message, result.Slug, result.EventName, result.CandidateSlugs, saved.ETag });
        }
        catch (PlanningLeadKeyConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        catch (IntakeConfigurationException) { return Results.Problem("URL intake is not configured.", statusCode: 503); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or HttpRequestException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Results.Problem("The discovery service could not prepare this lead.", statusCode: 502);
        }

        async Task<PreparedIngest> Prepare(CancellationToken token)
        {
            if (!Uri.TryCreate(config["Planning:IngestEndpoint"], UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https" ||
                endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0 ||
                string.IsNullOrWhiteSpace(config["Planning:IngestFunctionKey"])) throw new IntakeConfigurationException();
            var path = endpoint.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/discovery/ingest", StringComparison.Ordinal)) path += "/prepare";
            if (!path.EndsWith("/discovery/ingest/prepare", StringComparison.Ordinal)) throw new IntakeConfigurationException();
            using var message = new HttpRequestMessage(HttpMethod.Post, new UriBuilder(endpoint) { Path = path }.Uri)
            {
                Content = JsonContent.Create(new { mode = "prepare", request.Url, request.Selection }),
            };
            message.Headers.Add("x-functions-key", config["Planning:IngestFunctionKey"]);
            using var client = factory.CreateClient("planning-ingest");
            using var response = await client.SendAsync(message, token);
            response.EnsureSuccessStatusCode();
            var plan = await response.Content.ReadFromJsonAsync<PreparedIngest>(Wire, token);
            if (plan?.Result is null) throw new InvalidDataException("Missing prepared intake result.");
            if (request.Kind is null && request.Route is null && request.ReviewBy is null && request.ReviewCadenceDays is null) return plan;
            if (plan.Result.Status is IngestStatus.AlreadyTracked or IngestStatus.Updated &&
                (request.Selection is null || request.Selection.Slug != plan.Result.Slug || request.Selection.ETag != plan.ExpectedETag))
                throw new OpportunityConflictException("Confirm the existing edition and its current ETag before reclassifying it.");
            if (plan.Facts is null && plan.Result.Status == IngestStatus.AlreadyTracked && plan.Result.Slug is { } slug)
            {
                var board = context.RequestServices.GetRequiredService<IOpportunityRepository>();
                var item = await board.GetAsync(slug, token);
                if (item is null || item.DoNotResurface || plan.ExpectedETag != item.ETag)
                    throw new OpportunityConflictException("Refresh the target before reclassifying it.", item);
                plan = plan with
                {
                    Facts = item.Event with { ETag = item.ETag },
                    Result = plan.Result with { Status = IngestStatus.Updated, Message = "Updated reviewed opportunity classification." }
                };
            }
            if (plan.Facts is null) return plan;
            var classified = plan.Facts with
            {
                Kind = request.Kind ?? plan.Facts.Kind, Route = request.Route ?? plan.Facts.Route,
                ReviewBy = request.ReviewBy ?? (request.Route == EngagementRoute.OpenCall ? null : plan.Facts.ReviewBy),
                ReviewCadenceDays = request.ReviewCadenceDays ?? (request.Route == EngagementRoute.OpenCall ? null : plan.Facts.ReviewCadenceDays),
            };
            if (!classified.HasValidRoute()) throw new ArgumentException("Check the engagement route, date and review cadence.");
            return plan with { Facts = classified };
        }
    }

    private sealed class IntakeConfigurationException : Exception;
}
