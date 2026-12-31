using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Endpoints;

internal sealed record ReadinessScope(string TalkId, string VersionId, string Format, int DurationMinutes, string? AssetRevision)
{
    public string Key()
    {
        if (string.IsNullOrWhiteSpace(TalkId) || string.IsNullOrWhiteSpace(VersionId) || string.IsNullOrWhiteSpace(Format) ||
            TalkId.Length > 256 || VersionId.Length > 256 || Format.Length > 80 || DurationMinutes is < 1 or > 1440 ||
            AssetRevision is not null && (string.IsNullOrWhiteSpace(AssetRevision) || AssetRevision.Length > 1024))
            throw new ArgumentException("Supply an exact talk, version, format, duration and any relevant asset revision.");
        // Revising an asset should surface the prior assessment as needing review.
        return PlanningReadiness.Key(new { TalkId, VersionId, format = Format.Trim().ToUpperInvariant(), DurationMinutes });
    }
}

internal sealed record DeliveryLesson(string Source, string Provenance, DateOnly Date, string AudienceContext, string Feedback, bool? Inferred);
internal sealed record ReadinessFacts(string State, DateOnly AssessedOn, string? Confidence, string? EvidenceUrl,
    string? OwnerAttestation, string? RemainingWork, bool? ContentPrepared, DateOnly? RehearsedOn,
    DateOnly? DemoValidatedOn, string? DemoEnvironment, string? PreparationEffort, string? EffortBasis,
    string? EffortUncertainty, string? DeliveryId, bool? DeliveryVersionConfirmed, string? RecordingUrl, DeliveryLesson? Lesson);
internal sealed record ReadinessCommand(ReadinessScope Scope, ReadinessFacts Facts, string ExpectedGenerationId, string IdempotencyKey);

internal static class PlanningReadiness
{
    // Private partitions, deliberately excluded from /v1/operations.
    internal const string Current = "planning-readiness";
    internal const string History = "planning-readiness-history";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Entry(ReadinessScope Scope, ReadinessFacts Facts, string GenerationId, string SourceRevision,
        string Actor, DateTimeOffset RecordedAtUtc, string CommandId, string Fingerprint, string? PreviousId);

    internal static string Key(object value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    private static Entry Decode(VersionedOperation row) =>
        JsonSerializer.Deserialize<Entry>(row.Document.Payload, Json) ?? throw new InvalidOperationException("Invalid assessment.");

    public static void MapPlanningReadiness(this RouteGroupBuilder group)
    {
        group.MapGet("/talks/readiness", ReadAsync);
        group.MapPost("/talks/readiness", SaveAsync);
    }

    private static async Task<IResult> ReadAsync([AsParameters] ReadinessScope scope, string? historyId, ICatalogRepository catalog,
        IOperationsRepository store, IConfiguration config, CancellationToken ct)
    {
        if (!config.GetValue<bool>("Catalog:Enabled")) return Results.StatusCode(503);
        var id = scope.Key();
        if (historyId is not null && (historyId.Length != 64 || !historyId.All(char.IsAsciiHexDigit))) return Results.BadRequest();
        var row = historyId is null ? await store.GetAsync(Current, id, ct) : await store.GetAsync(History, historyId, ct);
        var prior = row is null ? null : Decode(row);
        if (historyId is not null && prior?.Scope.Key() != id) return Results.NotFound();
        var snapshot = await catalog.GetAsync(ct);
        var (versionAvailable, source) = SourceRevision(snapshot, scope, prior?.Facts.DeliveryId);
        var reviewNeeded = prior is not null && (source != prior.SourceRevision || prior.Scope.AssetRevision != scope.AssetRevision);
        return Results.Ok(new
        {
            snapshot.GenerationId, versionAvailable, reviewNeeded,
            eTag = historyId is null ? row?.Version : null, state = reviewNeeded || historyId is not null ? "Unknown" : prior?.Facts.State ?? "Unknown",
            assessment = prior is null ? null : new { prior.Scope, prior.Facts, prior.GenerationId, prior.RecordedAtUtc,
                prior.Actor, previousAssessmentId = prior.PreviousId }
        });
    }

    private static (bool VersionAvailable, string? Revision) SourceRevision(CatalogSnapshot snapshot, ReadinessScope scope, string? deliveryId)
    {
        var talk = snapshot.Talks.FirstOrDefault(t => t.TalkId == scope.TalkId);
        var version = snapshot.Versions.FirstOrDefault(v => v.TalkId == scope.TalkId && v.VersionId == scope.VersionId);
        if (talk is null || version is null) return (false, null);
        // Short descriptions also set NeedsReview. Only retained, unreliable metadata invalidates the talk itself.
        if (snapshot.Issues.Any(issue => issue.SourcePath == talk.Source.Path && issue.Code is "SourceMissing" or "InvalidTalk"))
            return (true, null);
        var delivery = deliveryId is null ? null : snapshot.Deliveries.FirstOrDefault(d => d.TalkId == scope.TalkId &&
            d.DeliveryId == deliveryId && d.Status == "completed" && !d.NeedsReview);
        if (deliveryId is not null && delivery is null) return (true, null);
        if (snapshot.Issues.Any(issue =>
            version.Source.Path != talk.Source.Path && issue.SourcePath == version.Source.Path ||
            delivery is not null && (issue.SourcePath == delivery.Source.Path || issue.SourcePath == delivery.DeliveryId)))
            return (true, null);
        // Public URLs embed the repository head, which changes even when the assessed slides do not.
        var artifacts = PlanningCatalogQuery.LinkedArtifacts(snapshot, deliveryId is null ? [] : [deliveryId])
            .Select(a => new { a.RepositoryPath, a.ContentHash }).Distinct();
        return (true, Key(new { talk = talk.Source.ContentHash, talk.MaterialHash, version = version.Source.ContentHash,
            delivery = delivery?.Source.ContentHash, delivery?.ArtifactUrl, delivery?.Date, delivery?.DatePrecision,
            delivery?.City, delivery?.EventSeriesId, artifacts }));
    }

    private static async Task<IResult> SaveAsync(ReadinessCommand request, HttpContext context, ICatalogRepository catalog,
        IOperationsRepository store, IConfiguration config, TimeProvider clock, CancellationToken ct)
    {
        var headers = context.Request.Headers;
        var actor = context.User.FindFirstValue("oid")!;
        var create = headers.IfNoneMatch == "*";
        var expected = headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200 ||
            headers["Idempotency-Key"].ToString() != request.IdempotencyKey ||
            (create ? headers.IfMatch.Count != 0 : headers.IfNoneMatch.Count != 0 || string.IsNullOrWhiteSpace(expected) || expected == "*"))
            return Results.StatusCode(428);
        if (request.Scope is null || request.Facts is null) return Results.BadRequest();
        var id = request.Scope.Key();
        var commandId = Key(new { id, request.IdempotencyKey });
        var fingerprint = Key(new { request, expected, actor });
        var row = await store.GetAsync(Current, id, ct);
        var prior = row is null ? null : Decode(row);
        if (await ReplayAsync(prior, commandId, fingerprint, store, ct) is { } replay) return replay;
        if (create ? row is not null : row?.Version != expected) return Results.StatusCode(412);
        if (!config.GetValue<bool>("Catalog:Enabled")) return Results.StatusCode(503);
        var now = clock.GetUtcNow();
        Validate(request.Facts, request.Scope, DateOnly.FromDateTime(now.UtcDateTime));
        var snapshot = await catalog.GetAsync(ct);
        if (string.IsNullOrWhiteSpace(request.ExpectedGenerationId) || request.ExpectedGenerationId != snapshot.GenerationId)
            return Results.StatusCode(412);
        var (_, source) = SourceRevision(snapshot, request.Scope, request.Facts.DeliveryId);
        if (source is null) return Results.BadRequest(new { error = "Choose a known version with valid source metadata and verify any linked delivery." });
        var entry = new Entry(request.Scope, request.Facts, snapshot.GenerationId, source, actor, now, commandId, fingerprint, prior?.CommandId);
        var payload = JsonSerializer.Serialize(entry, Json);
        if (payload.Length > 30000 || Encoding.UTF8.GetByteCount(payload) > 60000)
            throw new ArgumentException("The assessment exceeds the evidence size limit.");
        // Only archive committed entries. A failed compare-and-swap leaves the existing assessment intact.
        if (row is not null)
            await store.SaveAsync(row.Document with { Kind = History, Id = prior!.CommandId }, null, ct);
        var saved = await store.SaveAsync(new(Current, id, payload, now), row?.Version, ct);
        if (saved is not null) return Receipt(entry);
        // A retry may have committed and already been archived by a later edit.
        var winner = await store.GetAsync(Current, id, ct);
        return await ReplayAsync(winner is null ? null : Decode(winner), commandId, fingerprint, store, ct)
            ?? Results.StatusCode(412);
    }

    private static async Task<IResult?> ReplayAsync(Entry? current, string commandId, string fingerprint,
        IOperationsRepository store, CancellationToken ct)
    {
        var previous = current?.CommandId == commandId ? current :
            await store.GetAsync(History, commandId, ct) is { } archived ? Decode(archived) : null;
        if (previous is null) return null;
        return previous.Fingerprint == fingerprint ? Receipt(previous) : Results.Conflict();
    }

    private static IResult Receipt(Entry saved) => Results.Ok(new { saved.Scope, saved.Facts.State, saved.RecordedAtUtc });

    private static void Validate(ReadinessFacts facts, ReadinessScope scope, DateOnly today)
    {
        static bool Link(string? value) => value is null || Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;
        if (facts.State is not ("Unknown" or "Concept" or "Prepared" or "Delivered" or "AdaptationRequired") ||
            facts.Confidence is not (null or "Low" or "Medium" or "High") || facts.AssessedOn == default || facts.AssessedOn > today ||
            facts.RehearsedOn > facts.AssessedOn || facts.DemoValidatedOn > facts.AssessedOn ||
            !Link(facts.EvidenceUrl) || !Link(facts.RecordingUrl) || facts.EvidenceUrl is null && string.IsNullOrWhiteSpace(facts.OwnerAttestation))
            throw new ArgumentException("Supply a dated assessment with an HTTPS evidence link or owner attestation.");
        if (facts.DemoValidatedOn is not null && (scope.AssetRevision is null || string.IsNullOrWhiteSpace(facts.DemoEnvironment)))
            throw new ArgumentException("Demo validation requires the tested asset revision, environment and dependency assumptions.");
        if (facts.PreparationEffort is not null && (string.IsNullOrWhiteSpace(facts.EffortBasis) || string.IsNullOrWhiteSpace(facts.EffortUncertainty)))
            throw new ArgumentException("An effort estimate requires its basis and uncertainty.");
        if (facts.DeliveryId is null ? facts.State == "Delivered" || facts.Lesson is not null || facts.RecordingUrl is not null :
            facts.DeliveryVersionConfirmed != true)
            throw new ArgumentException("Confirm the version actually delivered before linking a delivery, recording or lesson.");
        if (facts.Lesson is { } lesson && (lesson.Source is not ("Attendee" or "Organizer" or "Owner") ||
            lesson.Date == default || lesson.Date > facts.AssessedOn || string.IsNullOrWhiteSpace(lesson.Provenance) ||
            string.IsNullOrWhiteSpace(lesson.AudienceContext) || string.IsNullOrWhiteSpace(lesson.Feedback) || lesson.Inferred is null))
            throw new ArgumentException("Record feedback source, provenance, date, audience context and whether the lesson was inferred.");
    }
}
