using System.Security.Claims;
using System.Text;
using System.Text.Json;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Endpoints;

internal sealed record ProposalCandidate(string? TalkSlug, string? CatalogTalkId, string? ProvisionalConcept);
internal sealed record ProposalCopy(string Title, string Abstract, string? PublicFormValues);
// Only fields explicitly selected for sharing may enter this type.
internal sealed record ReviewerContext(string? Organizer, string? CfpUrl, string? ProgramUrl, string? Audience, string? Level,
    string? Format, int? DurationMinutes, string? LearningPromise, string? ReadinessEvidence, string? Alternatives,
    string? Questions, string? FieldConstraints, DateOnly? ResearchedOn, string? Coverage, string[]? SourceUrls,
    string? SourcedFacts, string? Inferences, string? Unknowns);
internal sealed record ProposalDraft(ProposalCandidate[] Candidates, ProposalCopy? Copy, ReviewerContext? ReviewerContext,
    string ChangeSummary, string? ChecksRerun, string? Unresolved, string? ResearchReferences, string? PrivateFormValues,
    string? OwnerStrategy, string? ClientDetails, string[]? AppliedFeedbackIds);
internal sealed record ProposalFeedback(string Issue, string? Reviewer, DateOnly? ReceivedOn, string? Reason, string? Severity);
internal sealed record ProposalCommand(string PackageId, string Action, string IdempotencyKey, int? Revision, ProposalDraft? Draft,
    ProposalFeedback? Feedback, string? FeedbackId, string? Disposition, string? Rationale, bool? OwnerConfirmed);

internal static class PlanningProposals
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string History = "planning-proposal-history";
    private static string Partition(string slug) => "planning-proposals-" + PlanningReadiness.Key(slug);
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 80 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private sealed record Entry(ProposalCommand Command, string Actor, DateTimeOffset AtUtc, string EventName, string Fingerprint);
    private sealed record Step(string Id, int Revision, string Action, string? FeedbackId, string? Disposition);
    private sealed record Package(Step[] Steps, Entry Latest)
    {
        public int CurrentRevision => Steps.Max(s => s.Revision);
        public bool Approved(int revision) => Steps.Any(s => s.Revision == revision && s.Action == "Approve");
        public Dictionary<string, string> Decisions() => Steps.Where(s => s.FeedbackId is not null)
            .GroupBy(s => s.FeedbackId!).ToDictionary(g => g.Key, g => g.Last().Disposition ?? "Open");
    }

    public static void MapPlanningProposals(this RouteGroupBuilder group)
    {
        const string route = "/opportunities/{slug}/proposals";
        group.MapGet(route, ReadAsync);
        group.MapPost(route, SaveAsync);
        group.MapGet(route + "/brief", BriefAsync);
    }

    private static T Decode<T>(VersionedOperation row) =>
        JsonSerializer.Deserialize<T>(row.Document.Payload, Json) ?? throw new InvalidOperationException("Invalid proposal record.");

    private static async Task<Entry> EntryAsync(Package package, Step step, IOperationsRepository store, CancellationToken ct) =>
        step == package.Steps[^1] ? package.Latest : Decode<Entry>(await store.GetAsync(History, step.Id, ct)
            ?? throw new InvalidOperationException("Incomplete proposal history."));

    private static async Task<(Package Package, string Version)> GetAsync(string slug, string packageId,
        IOperationsRepository store, CancellationToken ct)
    {
        if (!ValidId(packageId)) throw new ArgumentException("Supply an exact package ID.");
        var row = await store.GetAsync(Partition(slug), packageId, ct) ?? throw new KeyNotFoundException();
        return (Decode<Package>(row), row.Version);
    }

    private static Step DraftStep(Package package, int revision) =>
        package.Steps.FirstOrDefault(s => s.Revision == revision && s.Action == "Draft") ?? throw new KeyNotFoundException();

    // Approval is scoped to a historical revision. Later drafts cannot change what it authorized.
    internal sealed class SubmissionValidator(IProposalRepository store) : IPlanningProposalValidator
    {
        public async Task ValidateAsync(string eventSlug, PlanningSubmissionRequest request, string resolvedSlug,
            string? mappedCatalogId, CancellationToken ct)
        {
            if (request.Lineage is not { } lineage) return;
            var reference = lineage.ProposalRevision;
            if (reference is null || reference.StartsWith("external:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(reference[9..]))
            {
                if (lineage.ProvisionalCandidate is not null)
                    throw new ArgumentException("A provisional selection requires an approved proposal revision.");
                return;
            }
            var parts = reference.Split(':');
            if (parts is not ["approved", _, _] || !int.TryParse(parts[2], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var revision) || revision <= 0)
                throw new ArgumentException("Use approved:<package>:<revision> or external:<owner reference>.");
            var (package, _) = await GetAsync(eventSlug, parts[1], store, ct);
            if (!package.Approved(revision)) throw new ArgumentException("The exact revision must have an owner approval.");
            var draft = (await EntryAsync(package, DraftStep(package, revision), store, ct)).Command.Draft!;
            if (draft.Copy is not { } copy || copy.Title != request.TalkTitleUsed || copy.Abstract != request.AbstractUsed ||
                lineage.FormSelections is { } values && values != copy.PublicFormValues ||
                lineage.PrivateFormSelections is { } privateValues && privateValues != draft.PrivateFormValues)
                throw new ArgumentException("The submitted copy and form selections must match this approved revision.");

            // A one-based position binds the recorded talk to an immutable provisional candidate, never to a later draft.
            if (lineage.ProvisionalCandidate is { } position)
            {
                if (position < 1 || position > draft.Candidates.Length || draft.Candidates[position - 1].ProvisionalConcept is null)
                    throw new ArgumentException("Select a provisional candidate on this approved revision.");
                return;
            }
            if (!draft.Candidates.Any(c => c.TalkSlug == resolvedSlug || c.CatalogTalkId is not null && c.CatalogTalkId == mappedCatalogId)
                && !draft.Candidates.All(c => c.ProvisionalConcept is not null))
                throw new ArgumentException("Choose an approved talk or explicitly select the provisional candidate it represents.");
        }
    }

    private static async Task<IResult> ReadAsync(string slug, string? packageId, int? revision, int? offset, int? limit,
        string? afterPackageId, IProposalRepository store, CancellationToken ct)
    {
        var start = offset ?? 0;
        var count = limit ?? 5;
        if (start < 0 || count is < 1 or > 10) return Results.BadRequest();
        if (packageId is null)
        {
            if (revision.HasValue || start != 0 || afterPackageId is not null && !ValidId(afterPackageId)) return Results.BadRequest();
            var partition = Partition(slug);
            var page = await store.ListProposalSummariesAsync(partition, afterPackageId, count, ct);
            var items = new List<ProposalSummary>();
            foreach (var summary in page.Items)
            {
                if (summary.CurrentRevision.HasValue && summary.Approved.HasValue) items.Add(summary);
                else
                {
                    // Legacy heads get projected on their next write. Only point-read those on this page.
                    var row = await store.GetAsync(partition, summary.PackageId, ct) ?? throw new KeyNotFoundException();
                    var legacy = Decode<Package>(row);
                    items.Add(new(summary.PackageId, legacy.CurrentRevision, legacy.Approved(legacy.CurrentRevision),
                        row.Document.UpdatedUtc, row.Version));
                }
            }
            return Results.Ok(new ProposalSummaryPage(items, page.NextAfterPackageId));
        }
        if (afterPackageId is not null) return Results.BadRequest();
        var (package, version) = await GetAsync(slug, packageId, store, ct);
        var number = revision ?? package.CurrentRevision;
        var draft = await EntryAsync(package, DraftStep(package, number), store, ct);
        var timeline = package.Steps.Where(s => s.Revision == number && s.Action != "Draft").ToArray();
        var history = new List<object>();
        foreach (var step in timeline.Skip(start).Take(count))
        {
            var entry = await EntryAsync(package, step, store, ct);
            history.Add(new { step.Action, step.FeedbackId, entry.Command.Feedback, step.Disposition,
                entry.Command.Rationale, entry.Actor, entry.AtUtc });
        }
        return Results.Ok(new { slug, packageId, revision = number, package.CurrentRevision, eTag = version,
            approved = package.Approved(number), draft.Command.Draft, draft.Actor, draft.AtUtc, draft.EventName,
            total = timeline.Length, history, openFeedbackIds = package.Decisions().Where(d => d.Value == "Open").Select(d => d.Key) });
    }

    private static async Task<IResult> BriefAsync(string slug, string packageId, int revision, string? scope,
        IProposalRepository store, CancellationToken ct)
    {
        if (scope is not (null or "Public" or "Reviewer")) return Results.BadRequest();
        var (package, _) = await GetAsync(slug, packageId, store, ct);
        var entry = await EntryAsync(package, DraftStep(package, revision), store, ct);
        var draft = entry.Command.Draft!;
        if (draft.Copy is null) return Results.BadRequest(new { error = "This revision only identifies candidate topics." });
        // Never serialize the package, private research, candidate identities, feedback or owner strategy.
        return scope == "Reviewer"
            ? Results.Ok(new { packageId, revision, slug, entry.EventName, draft.Copy, draft.ReviewerContext })
            : Results.Ok(new { packageId, revision, draft.Copy });
    }

    private static async Task<IResult> SaveAsync(string slug, ProposalCommand request, HttpContext context,
        IProposalRepository store, IOpportunityRepository opportunities, TimeProvider clock, CancellationToken ct)
    {
        if (!ValidId(request.PackageId) || request.Action is not ("Draft" or "Feedback" or "Decide" or "Approve"))
            throw new ArgumentException("Choose a package ID and a single proposal action.");
        var headers = context.Request.Headers;
        var create = headers.IfNoneMatch == "*";
        var expected = headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200 ||
            headers["Idempotency-Key"].ToString() != request.IdempotencyKey ||
            (create ? headers.IfMatch.Count != 0 : headers.IfNoneMatch.Count != 0 || string.IsNullOrWhiteSpace(expected) || expected == "*"))
            return Results.StatusCode(428);
        var actor = context.User.FindFirstValue("oid")!;
        var id = PlanningReadiness.Key(new { slug, request.PackageId, request.IdempotencyKey });
        var fingerprint = PlanningReadiness.Key(new { slug, request, actor, expected });
        IResult Receipt(Step s) => Results.Ok(new { slug, request.PackageId, s.Revision, s.Action, s.FeedbackId, s.Disposition });
        var partition = Partition(slug);
        var row = await store.GetAsync(partition, request.PackageId, ct);
        var current = row is null ? null : Decode<Package>(row);
        if (current?.Steps.FirstOrDefault(s => s.Id == id) is { } prior)
            return (await EntryAsync(current, prior, store, ct)).Fingerprint == fingerprint ? Receipt(prior) : Results.Conflict();
        if (create ? row is not null : row?.Version != expected) return Results.StatusCode(412);
        var opportunity = await opportunities.GetAsync(slug, ct) ?? throw new KeyNotFoundException();
        var step = await ValidateAsync(current, id, request, store, context.RequestServices, ct);
        var now = clock.GetUtcNow();
        var entry = new Entry(request, actor, now, opportunity.Event.Name, fingerprint);
        var package = new Package([.. current?.Steps ?? [], step], entry);
        var payload = JsonSerializer.Serialize(package, Json);
        if (payload.Length > 30000 || Encoding.UTF8.GetByteCount(payload) > 60000)
            throw new ArgumentException("The package limit was reached. Shorten the draft or reference private research files.");

        // Persist the previous committed entry before replacing the head. The index only exposes committed history.
        if (current is not null)
            await store.SaveAsync(new(History, current.Steps[^1].Id, JsonSerializer.Serialize(current.Latest, Json), current.Latest.AtUtc), null, ct);
        var saved = await store.SaveProposalAsync(new(partition, request.PackageId, payload, now),
            package.CurrentRevision, package.Approved(package.CurrentRevision), row?.Version, ct);
        if (saved is not null) return Receipt(step);
        var (winner, _) = await GetAsync(slug, request.PackageId, store, ct);
        var replay = winner.Steps.FirstOrDefault(s => s.Id == id);
        return replay is not null && (await EntryAsync(winner, replay, store, ct)).Fingerprint == fingerprint
            ? Receipt(replay) : Results.StatusCode(412);
    }

    private static async Task<Step> ValidateAsync(Package? package, string id, ProposalCommand command,
        IOperationsRepository store, IServiceProvider services, CancellationToken ct)
    {
        var revision = command.Revision ?? 0;
        if (package is null ? command.Action != "Draft" || revision != 0 : revision <= 0 || revision > package.CurrentRevision)
            throw new ArgumentException("Identify an existing revision or create a new package with a draft.");
        if ((command.Action == "Draft") != (command.Draft is not null) || (command.Action == "Feedback") != (command.Feedback is not null) ||
            command.Action != "Decide" && (command.Disposition is not null || command.Rationale is not null || command.FeedbackId is not null) ||
            command.Action != "Approve" && command.OwnerConfirmed is not null)
            throw new ArgumentException("Do not mix proposal actions.");
        switch (command.Action)
        {
            case "Draft":
                if (package is not null && revision != package.CurrentRevision)
                    throw new OpportunityConflictException("Use the latest revision for a new pass.");
                await ValidateDraftAsync(command.Draft!, package, services, ct);
                return new(id, revision + 1, command.Action, null, null);
            case "Feedback":
                if (string.IsNullOrWhiteSpace(command.Feedback!.Issue)) throw new ArgumentException("Supply the original feedback.");
                return new(id, revision, command.Action, id, "Open");
            case "Decide":
                if (command.Disposition is not ("Accepted" or "Modified" or "Declined" or "Open") || string.IsNullOrWhiteSpace(command.Rationale) ||
                    !package!.Steps.Any(s => s.Action == "Feedback" && s.Revision == revision && s.FeedbackId == command.FeedbackId))
                    throw new ArgumentException("Identify a suggestion on the reviewed revision and give a decision with its rationale.");
                return new(id, revision, command.Action, command.FeedbackId, command.Disposition);
            default:
                if (command.OwnerConfirmed != true || revision != package!.CurrentRevision || package.Approved(revision) ||
                    (await EntryAsync(package, DraftStep(package, revision), store, ct)).Command.Draft!.Copy is null)
                    throw new ArgumentException("Only the owner can explicitly approve the current draft with public copy.");
                return new(id, revision, command.Action, null, null);
        }
    }

    private static async Task ValidateDraftAsync(ProposalDraft draft, Package? current, IServiceProvider services, CancellationToken ct)
    {
        if (draft.Candidates is not { Length: >= 1 and <= 8 } || string.IsNullOrWhiteSpace(draft.ChangeSummary) ||
            draft.Copy is { } copy && (string.IsNullOrWhiteSpace(copy.Title) || string.IsNullOrWhiteSpace(copy.Abstract)))
            throw new ArgumentException("Identify the talk candidates, changes and any exact public copy.");
        if (draft.ReviewerContext is { } context)
        {
            var links = new[] { context.CfpUrl, context.ProgramUrl }.Concat(context.SourceUrls ?? []);
            if (context.DurationMinutes <= 0 || context.SourceUrls?.Length > 20 ||
                links.Any(url => url is not null && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0)))
                throw new ArgumentException("Use a positive duration and public source links without credentials.");
        }
        if (draft.AppliedFeedbackIds is { Length: > 0 } ids)
        {
            var decisions = current?.Decisions();
            if (ids.Any(id => string.IsNullOrWhiteSpace(id) || decisions?.GetValueOrDefault(id) is not ("Accepted" or "Modified")))
                throw new ArgumentException("Only accepted or modified feedback may be marked applied.");
        }
        CatalogSnapshot? catalog = null;
        foreach (var candidate in draft.Candidates)
        {
            if (candidate is null || candidate.ProvisionalConcept is not null && string.IsNullOrWhiteSpace(candidate.ProvisionalConcept)
                || new[] { candidate.TalkSlug, candidate.CatalogTalkId, candidate.ProvisionalConcept }
                .Count(value => !string.IsNullOrWhiteSpace(value)) != 1)
                throw new ArgumentException("Specify one identity or an explicitly provisional concept per candidate.");
            if (candidate.TalkSlug is { } slug && (!SlugSanitizer.IsValid(slug) ||
                await services.GetRequiredService<ITalkRepository>().GetAsync(slug, ct) is null))
                throw new ArgumentException("Unknown talk slug.");
            if (candidate.CatalogTalkId is not { } talkId) continue;
            if (!services.GetRequiredService<IConfiguration>().GetValue<bool>("Catalog:Enabled"))
                throw new ArgumentException("Catalog lookups are unavailable.");
            catalog ??= await services.GetRequiredService<ICatalogRepository>().GetAsync(ct);
            if (!catalog.Talks.Any(t => t.TalkId == talkId)) throw new ArgumentException("Unknown catalog talk.");
        }
    }
}
