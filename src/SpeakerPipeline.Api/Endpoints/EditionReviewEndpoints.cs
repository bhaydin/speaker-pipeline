using System.Security.Claims;
using System.Text.Json;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Endpoints;

internal static class EditionReviewEndpoints
{
    internal sealed record Choice(string ReviewId, string Action, string? TargetSlug, string? TargetETag, string IdempotencyKey);

    public static void MapEditionReviews(this RouteGroupBuilder group)
    {
        group.MapGet("/edition-reviews", async (int? offset, int? limit, IOperationsRepository store, CancellationToken ct) =>
        {
            if (offset < 0 || limit is < 1 or > 50) return Results.BadRequest();
            var pending = (await store.ListAsync(EditionReview.Kind, DateTimeOffset.UnixEpoch, ct))
                .Select(row => (row, review: EditionReview.Read(row))).Where(r => r.review.Resolution is null)
                .OrderBy(r => r.review.Deadline ?? DateTimeOffset.MaxValue).ThenBy(r => r.row.Document.Id).ToArray();
            return Results.Ok(new { total = pending.Length, items = pending.Skip(offset ?? 0).Take(limit ?? 20).Select(x => new
            {
                reviewId = x.row.Document.Id, etag = x.row.Version, x.review.Url, x.review.Name, x.review.Source,
                x.review.Start, x.review.End, x.review.Deadline, x.review.Matches, x.review.FirstSeenUtc,
                x.review.LastSeenUtc, x.review.Seen, canCreate = x.review.Proposed is not null,
                kind = x.review.Proposed?.Kind, route = x.review.Proposed?.Route,
                reviewBy = x.review.Proposed?.ReviewBy, reviewCadenceDays = x.review.Proposed?.ReviewCadenceDays,
            }) });
        });
        group.MapPost("/edition-reviews/resolve", ResolveAsync);
    }

    private static bool ConflictsWithStanding(EventRecord ev) =>
        ev.EventDateStart.HasValue || ev.EventDateEnd.HasValue || ev.Route == EngagementRoute.OpenCall ||
        ev.CfpDeadline.HasValue || ev.CfpEvidence is not null || !string.IsNullOrWhiteSpace(ev.CfpUrl) ||
        ev.CfpStatus is not (null or CfpStatus.Unknown);

    private static async Task<IResult> ResolveAsync(Choice choice, HttpContext context, IOperationsRepository store,
        IPlanningLeadService leads, IOpportunityRepository board, TimeProvider clock, CancellationToken ct)
    {
        var version = context.Request.Headers.IfMatch.ToString();
        var actor = context.User.FindFirstValue("oid");
        if (string.IsNullOrWhiteSpace(actor)) return Results.Forbid();
        if (version is "" or "*" || string.IsNullOrWhiteSpace(choice.IdempotencyKey) || choice.IdempotencyKey.Length > 160 ||
            context.Request.Headers["Idempotency-Key"].ToString() != choice.IdempotencyKey) return Results.StatusCode(428);
        if (choice.ReviewId is not { Length: 64 } || !choice.ReviewId.All(char.IsAsciiHexDigit)
            || choice.Action is not ("Dismiss" or "Attach" or "Create")
            || (choice.Action == "Dismiss" ? choice.TargetSlug is not null : !SlugSanitizer.IsValid(choice.TargetSlug) || choice.TargetSlug!.StartsWith("__", StringComparison.Ordinal))
            || (choice.Action == "Attach" ? string.IsNullOrWhiteSpace(choice.TargetETag) || choice.TargetETag == "*" : choice.TargetETag is not null))
            return Results.BadRequest();

        var row = await store.GetAsync(EditionReview.Kind, choice.ReviewId, ct) ?? throw new KeyNotFoundException();
        var review = EditionReview.Read(row);
        var command = EditionReview.Key(JsonSerializer.Serialize(new { choice, actor, version }));
        if (review.Command == command && review.Resolution is not null)
            return Results.Ok(new { review.Resolution, review.Target });
        if (review.Command is not null ? review.Command != command : row.Version != version) return Results.StatusCode(412);
        if (choice.Action == "Attach" && !review.Matches.Contains(choice.TargetSlug)) return Results.BadRequest();

        var now = clock.GetUtcNow();
        if (choice.Action != "Dismiss")
        {
            if (review.Proposed is not { } facts) return Results.BadRequest(new { error = "No usable edition evidence. Review the URL manually." });
            if (!facts.HasValidRoute() || facts.IsStanding && (ConflictsWithStanding(facts) ||
                review.Start.HasValue || review.End.HasValue || review.Deadline.HasValue))
                return Results.BadRequest(new { error = "Check the proposed engagement route, dates and CFP evidence." });
            var slug = choice.TargetSlug!;
            var selection = choice.Action == "Attach" ? new IngestSelection(slug, choice.TargetETag!) : null;
            if (review.Command is null)
            {
                var target = await board.GetAsync(slug, ct);
                if (target?.ETag != choice.TargetETag || target?.DoNotResurface == true) return Results.StatusCode(412);
                // Claim before acting. Only the same actor and command may resume after a lost response.
                var claimed = await store.SaveAsync((review with { Actor = actor, Command = command }).Document(now), version, ct);
                if (claimed is null) return Results.StatusCode(412);
                row = claimed;
            }
            try
            {
                var request = new PlanningLeadRequest(review.Url, null, selection) { RequiredNewSlug = selection is null ? slug : null };
                var saved = await leads.RecordLeadAsync(request, "review-" + command, actor, async token =>
                {
                    var prior = await board.GetAsync(slug, token);
                    if (prior?.ETag != choice.TargetETag || prior?.DoNotResurface == true)
                        throw new OpportunityConflictException("Target edition changed.", prior);
                    var ev = prior?.Event ?? new EventRecord { Slug = slug, Name = review.Name, Category = EventCategory.Monitor,
                        Priority = Priority.Low, EventType = facts.EventType, EventDateStart = review.Start,
                        EventDateEnd = review.End, EventUrl = facts.EventUrl, Location = facts.Location,
                        Kind = facts.Kind, Route = facts.Route,
                        CfpUrl = facts.CfpUrl, CfpDeadline = facts.CfpDeadline, Format = facts.Format, SourceSeenOn = facts.SourceSeenOn,
                        DiscoverySource = facts.DiscoverySource ?? review.Source, DiscoveryDirectory = facts.DiscoveryDirectory,
                        DiscoveryFirstSeenUtc = review.FirstSeenUtc, DiscoveryListingUrl = facts.DiscoveryListingUrl ?? review.Url };
                    if (facts.IsStanding && ConflictsWithStanding(ev) || ev.IsStanding && ConflictsWithStanding(facts))
                        throw new OpportunityConflictException("A standing route conflicts with a dated event or CFP. Review the target.", prior);
                    if (facts.IsStanding)
                        ev = ev with { Kind = facts.Kind ?? ev.Kind, Route = facts.Route,
                            ReviewBy = ev.ReviewBy ?? facts.ReviewBy, ReviewCadenceDays = facts.ReviewCadenceDays };
                    if (facts.CfpEvidence is { IsOrganizerSource: true } evidence &&
                        (ev.CfpEvidence is null || evidence.CheckedAtUtc >= ev.CfpEvidence.CheckedAtUtc))
                        ev = ev with { CfpEvidence = evidence, CfpUrl = evidence.SourceUrl, CfpStatus = evidence.Status,
                            CfpDeadline = evidence.Deadline, LastVerifiedUtc = evidence.CheckedAtUtc };
                    ev = ev with { ETag = choice.TargetETag, EditionSourceUrls = (ev.EditionSourceUrls ?? []).Append(review.Url).Distinct().ToArray() };
                    return new PreparedIngest(new IngestResult { Status = prior is null ? IngestStatus.Created : IngestStatus.Updated,
                        Message = "Owner reviewed discovery evidence.", Slug = slug, EventName = ev.Name }, ev, choice.TargetETag);
                }, ct);
                if (saved.Ingest.Status == IngestStatus.NeedsReview)
                {
                    var matches = review.Matches.Union(saved.Ingest.CandidateSlugs, StringComparer.Ordinal).ToArray();
                    var pending = review with { Actor = null, Command = null, Matches = matches };
                    var updated = await store.SaveAsync(pending.Document(now), row.Version, ct);
                    if (updated is null) return Results.StatusCode(412);
                    return Results.Conflict(new { error = saved.Ingest.Message, candidateSlugs = matches, etag = updated.Version });
                }
                if (saved.Ingest.Slug != slug)
                    throw new OpportunityConflictException("Edition identity requires another review.");
            }
            catch (PlanningLeadKeyConflictException ex)
            {
                await store.SaveAsync((review with { Actor = null, Command = null }).Document(now), row.Version, ct);
                return Results.Conflict(new { error = ex.Message });
            }
            catch (OpportunityConflictException)
            {
                await store.SaveAsync((review with { Actor = null, Command = null }).Document(now), row.Version, ct);
                throw;
            }
        }
        var resolved = review with { Actor = actor, Command = command, Resolution = choice.Action, Target = choice.TargetSlug, ResolvedAtUtc = now };
        var result = await store.SaveAsync(resolved.Document(now), row.Version, ct);
        return result is null ? Results.StatusCode(412) : Results.Ok(new { resolved.Resolution, resolved.Target });
    }
}
