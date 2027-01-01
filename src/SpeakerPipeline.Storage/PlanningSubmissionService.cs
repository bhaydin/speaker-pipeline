using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage;

internal sealed class PlanningSubmissionService(TableClient opportunities, TableClient submissions, IOpportunityRepository board,
    ISubmissionRepository records, ITalkRepository talks, ICatalogRepository? catalog, TimeProvider clock,
    IPlanningProposalValidator? proposals = null) : IPlanningSubmissionService
{
    private const string Pending = "PendingPlanningSubmission";
    private static readonly JsonSerializerOptions Json = OpportunityRepository.Json;

    public async Task<SubmissionReconciliation> ReconcileAsync(string eventSlug, string[] expectedIds, CancellationToken ct)
    {
        if (!SlugSanitizer.IsValid(eventSlug) || expectedIds.Length is < 1 or > 20 ||
            expectedIds.Any(id => !SlugSanitizer.IsValid(id) || id.Length > 500) ||
            expectedIds.Distinct(StringComparer.Ordinal).Count() != expectedIds.Length)
            throw new ArgumentException("Supply 1 to 20 distinct confirmed submission IDs for one edition.");
        _ = await board.GetAsync(eventSlug, ct) ?? throw new KeyNotFoundException();
        var row = (await opportunities.GetEntityAsync<TableEntity>(eventSlug, OpportunityRepository.CurrentRow, cancellationToken: ct)).Value;
        var submitted = await records.GetForEventAsync(eventSlug, ct);
        string? pending = null;
        if (row.GetString(Pending) is { } key)
        {
            var operation = (await opportunities.GetEntityAsync<TableEntity>(eventSlug, key, cancellationToken: ct)).Value;
            if (operation.GetString("State") != "Pending")
                throw new OpportunityConflictException("The submission records changed. Reconcile again.");
            pending = Read<SubmissionRecord>(operation, "Submission").SubmissionId;
        }
        var latest = (await opportunities.GetEntityAsync<TableEntity>(eventSlug, OpportunityRepository.CurrentRow, cancellationToken: ct)).Value;
        if (!latest.ETag.Equals(row.ETag))
            throw new OpportunityConflictException("The submission records changed. Reconcile again.");
        var found = submitted.Select(s => s.SubmissionId).ToHashSet(StringComparer.Ordinal);
        return new(expectedIds.Where(id => id != pending && found.Contains(id)).ToArray(),
            expectedIds.Where(id => id != pending && !found.Contains(id)).ToArray(), pending, OpportunityRepository.Read(row).ETag);
    }

    public async Task<PlanningSubmissionResult> RecordAsync(string eventSlug, PlanningSubmissionRequest request, string expectedETag,
        string actor, CancellationToken ct = default)
    {
        if (!SlugSanitizer.IsValid(eventSlug) || !SlugSanitizer.IsValid(request.TalkSlug) || !Enum.IsDefined(request.Status))
            throw new ArgumentException("Choose a valid edition, talk and submission status.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200 || string.IsNullOrWhiteSpace(actor))
            throw new ArgumentException("An idempotency key of at most 200 characters and authenticated actor are required.");
        if (string.IsNullOrWhiteSpace(expectedETag) || expectedETag == "*" || request.ExpectedSubmissionETag == "*")
            throw new ArgumentException("An exact observed version is required.");
        _ = await board.GetAsync(eventSlug, ct) ?? throw new KeyNotFoundException("Opportunity not found.");
        var commandKey = "submission-command-" + OpportunityRepository.Hash(request.IdempotencyKey);
        var fingerprint = OpportunityRepository.Hash(JsonSerializer.Serialize(new { request, actor }, Json));
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var operation = await opportunities.GetEntityIfExistsAsync<TableEntity>(eventSlug, commandKey, cancellationToken: ct);
            if (operation.HasValue)
            {
                var receipt = operation.Value!;
                if (receipt.GetString("Fingerprint") != fingerprint) throw new ArgumentException("That key already identifies a different submission command.");
                switch (receipt.GetString("State"))
                {
                    case "Complete": return Read<PlanningSubmissionResult>(receipt, "Result");
                    case "Conflict": throw new OpportunityConflictException("The submission changed. Review the current record before trying again.");
                    case "Pending": await FinishPendingAsync(receipt, ct); continue;
                    default: throw new InvalidOperationException("Unrecognized submission operation state.");
                }
            }
            var row = (await opportunities.GetEntityAsync<TableEntity>(eventSlug, OpportunityRepository.CurrentRow, cancellationToken: ct)).Value;
            if (row.GetString(Pending) is { } pending)
            {
                // Finish even a different interrupted request before accepting the next factual write on this edition.
                var prior = (await opportunities.GetEntityAsync<TableEntity>(eventSlug, pending, cancellationToken: ct)).Value;
                if (prior.GetString("State") == "Pending") await FinishPendingAsync(prior, ct);
                continue;
            }
            var opportunity = OpportunityRepository.Read(row);
            if (opportunity.ETag != expectedETag) throw new OpportunityConflictException("The opportunity changed. Review it before recording a submission.", opportunity);
            var desired = await PrepareAsync(opportunity, request, ct);
            await ReserveAsync(row, commandKey, fingerprint, actor, desired, request.ExpectedSubmissionETag, ct);
        }
        throw new InvalidOperationException("The edition changed repeatedly. Retry the same submission command.");
    }

    internal async Task<SubmissionRecord> PrepareAsync(OpportunityRecord opportunity, PlanningSubmissionRequest request, CancellationToken ct)
    {
        var talkSlug = request.TalkSlug;
        string? mappedCatalogId = null;
        if (request.ExpectedSubmissionETag is null)
            (talkSlug, mappedCatalogId) = await ResolveTalkAsync(talkSlug, request.Lineage, ct);
        var id = request.SubmissionId;
        if (id is null && request.ExpectedSubmissionETag is null && request.SubmittedOnUtc is { } submitted)
            id = FormattableString.Invariant($"{talkSlug}-{submitted.UtcDateTime:yyyy-MM-dd}");
        if (!SlugSanitizer.IsValid(id) || id!.Length > 500)
            throw new ArgumentException("Choose a valid recorded submission ID or supply its actual submission date.");
        var existing = await records.GetAsync(opportunity.Slug, id!, ct);
        if (request.ExpectedSubmissionETag is not null && existing is null || existing is not null && existing.ETag != request.ExpectedSubmissionETag)
            throw new OpportunityConflictException("The submission exists at a different version or no longer exists.", opportunity);
        if (existing is not null)
        {
            // Later catalog remaps cannot change which talk a recorded outcome belongs to.
            var sameTalk = existing.TalkSlug == talkSlug || (existing.Lineage?.CatalogTalkId is { } storedId
                ? storedId == talkSlug
                : existing.TalkSlug == (await ResolveTalkAsync(talkSlug, null, ct)).Slug);
            if (!sameTalk || (request.TalkTitleUsed is { } title && title != existing.TalkTitleUsed) ||
                (request.AbstractUsed is { } text && text != existing.AbstractUsed) ||
                (request.SubmittedOnUtc is { } date && date != existing.SubmittedOnUtc) ||
                (request.Lineage is not null && request.Lineage != existing.Lineage))
                throw new ArgumentException("The selected submission has a different talk, original copy, date or lineage.");
            var decision = request.DecisionReceivedUtc ?? (request.Status == existing.Status ? existing.DecisionReceivedUtc : null);
            ValidateDates(existing.SubmittedOnUtc, decision);
            return existing with { Status = request.Status, ETag = null, DecisionReceivedUtc = decision };
        }
        if (string.IsNullOrWhiteSpace(request.TalkTitleUsed) || string.IsNullOrWhiteSpace(request.AbstractUsed) ||
            request.SubmittedOnUtc is not { } actualDate || actualDate < new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero))
            throw new ArgumentException("Recording a submission requires the title, abstract and date actually submitted.");
        if (request.TalkTitleUsed.Length > 32000 || request.AbstractUsed.Length > 32000)
            throw new ArgumentException("The title and abstract must each fit in a submission text field (32000 characters).");
        ValidateDates(actualDate, request.DecisionReceivedUtc);
        if (request.Lineage is { } lineage && (lineage.ProposalRevision is not null || lineage.ProvisionalCandidate.HasValue))
        {
            if (proposals is null) throw new InvalidOperationException("Proposal validation is unavailable.");
            await proposals.ValidateAsync(opportunity.Slug, request, talkSlug, mappedCatalogId, ct);
        }
        var recorded = await records.GetForEventAsync(opportunity.Slug, ct);
        if (recorded.Any(s => s.TalkSlug == talkSlug && s.SubmittedOnUtc.UtcDateTime.Date == actualDate.UtcDateTime.Date &&
            s.TalkTitleUsed == request.TalkTitleUsed && s.AbstractUsed == request.AbstractUsed &&
            s.Lineage?.FormSelections == request.Lineage?.FormSelections &&
            s.Lineage?.PrivateFormSelections == request.Lineage?.PrivateFormSelections &&
            s.Lineage?.CatalogTalkId == request.Lineage?.CatalogTalkId &&
            s.Lineage?.CatalogVersionId == request.Lineage?.CatalogVersionId &&
            s.Lineage?.ProposalRevision == request.Lineage?.ProposalRevision))
            throw new OpportunityConflictException("This talk and submission already exist on this edition. Select the recorded submission.", opportunity);
        return new()
        {
            EventSlug = opportunity.Slug, EventName = opportunity.Event.Name, SubmissionId = id!, TalkSlug = talkSlug,
            TalkTitleUsed = request.TalkTitleUsed, AbstractUsed = request.AbstractUsed, SubmittedOnUtc = actualDate,
            Status = request.Status, DecisionReceivedUtc = request.DecisionReceivedUtc, Lineage = request.Lineage,
        };
    }

    private async Task<CatalogSnapshot?> ValidateLineageAsync(SubmissionLineage lineage, CancellationToken ct)
    {
        if (lineage.SubmittedPrecision is not (null or "Date" or "Instant") ||
            lineage.ConfirmationSource?.Length > 1000 || lineage.ProposalRevision?.Length > 256 ||
            JsonSerializer.Serialize(lineage).Length > 32000)
            throw new ArgumentException("Invalid precision or oversized submission evidence.");
        if (lineage.CatalogTalkId is null && lineage.CatalogVersionId is null && lineage.CatalogGenerationId is null) return null;
        if (catalog is null || string.IsNullOrWhiteSpace(lineage.CatalogTalkId) || string.IsNullOrWhiteSpace(lineage.CatalogVersionId) ||
            string.IsNullOrWhiteSpace(lineage.CatalogGenerationId))
            throw new ArgumentException("Catalog lineage requires an exact talk, version and observed generation.");
        var snapshot = await catalog.GetGenerationAsync(lineage.CatalogGenerationId, ct);
        if (snapshot is null || !snapshot.Versions.Any(v => v.TalkId == lineage.CatalogTalkId && v.VersionId == lineage.CatalogVersionId))
            throw new ArgumentException("The talk and version do not match that catalog generation.");
        return snapshot;
    }

    private void ValidateDates(DateTimeOffset submission, DateTimeOffset? decision)
    {
        var today = clock.GetUtcNow().UtcDateTime.Date;
        if (submission.UtcDateTime.Date > today || decision?.UtcDateTime.Date > today)
            throw new ArgumentException("A factual submission or decision date cannot be in the future.");
        if (decision?.UtcDateTime.Date < submission.UtcDateTime.Date)
            throw new ArgumentException("Decision date precedes the submission.");
    }

    private async Task<(string Slug, string? CatalogTalkId)> ResolveTalkAsync(string talkId, SubmissionLineage? lineage, CancellationToken ct)
    {
        // Resolve both the submission and its approved candidate against the same published generation.
        var generation = lineage is null ? null : await ValidateLineageAsync(lineage, ct);
        var forApproval = lineage?.ProposalRevision?.StartsWith("approved:", StringComparison.Ordinal) == true;
        var direct = await talks.GetAsync(talkId, ct);
        if (direct is not null && generation is null && !forApproval) return (direct.Slug, direct.CatalogTalkId);
        var snapshot = generation ?? (catalog is null ? null : await catalog.GetAsync(ct));
        if (direct is null)
        {
            if (generation is not null && talkId != lineage?.CatalogTalkId)
                throw new ArgumentException("The submitted catalog ID conflicts with the supplied lineage.");
            var legacy = await talks.GetAllAsync(ct);
            var matches = legacy.Where(t => (snapshot?.LegacyTalkAliases.GetValueOrDefault(t.Slug) ?? t.CatalogTalkId) == talkId).ToArray();
            if (matches.Length != 1)
                throw new ArgumentException(matches.Length > 1 ? "Several talk records map to this catalog ID. Choose the actual talk slug."
                    : "Choose an existing talk slug or map the catalog talk to its submission record.");
            direct = matches[0];
        }
        var alias = snapshot?.LegacyTalkAliases.GetValueOrDefault(direct.Slug);
        if (generation is not null && (alias ?? direct.CatalogTalkId) != lineage?.CatalogTalkId)
            throw new ArgumentException("The talk does not match that catalog generation.");
        if (generation is null && forApproval && alias is not null && direct.CatalogTalkId is not null && alias != direct.CatalogTalkId)
            throw new ArgumentException("Resolve the conflicting talk mappings before referencing this approval.");
        return (direct.Slug, alias ?? direct.CatalogTalkId);
    }

    // Reserve against the same physical ETag as a board action. Generic board/facts updates preserve the pending marker.
    private async Task ReserveAsync(TableEntity row, string key, string fingerprint, string actor, SubmissionRecord desired,
        string? expectedVersion, CancellationToken ct)
    {
        var marker = new TableEntity(row.PartitionKey, row.RowKey) { [Pending] = key };
        var operation = new TableEntity(row.PartitionKey, key)
        {
            ["Kind"] = "PlanningSubmission", ["State"] = "Pending", ["Fingerprint"] = fingerprint,
            ["Actor"] = actor, ["SubmissionETag"] = expectedVersion,
        };
        OpportunityRepository.WritePayload(operation, "Submission", JsonSerializer.Serialize(desired, Json));
        try
        {
            await opportunities.SubmitTransactionAsync([
                new(TableTransactionActionType.UpdateMerge, marker, row.ETag),
                new(TableTransactionActionType.Add, operation),
            ], ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412) { /* Re-read the winning version or receipt. */ }
    }

    private async Task FinishPendingAsync(TableEntity operation, CancellationToken ct)
    {
        var desired = Read<SubmissionRecord>(operation, "Submission");
        var row = (await opportunities.GetEntityAsync<TableEntity>(desired.EventSlug, OpportunityRepository.CurrentRow, cancellationToken: ct)).Value;
        if (row.GetString(Pending) != operation.RowKey) return; // Another request already completed it.
        var applied = await ApplySubmissionAsync(operation, desired, ct);
        IReadOnlyList<SubmissionRecord> all = [];
        if (applied is not null)
        {
            all = await records.GetForEventAsync(desired.EventSlug, ct);
            var latest = all.SingleOrDefault(s => s.SubmissionId == desired.SubmissionId);
            if (latest?.ETag != applied.ETag) applied = null;
        }
        var current = OpportunityRepository.Read(row);
        var actions = new List<TableTransactionAction>();
        if (applied is null)
        {
            operation["State"] = "Conflict";
        }
        else
        {
            var status = OpportunityRepository.SubmissionEvidence(all);
            current = current with { ETag = OpportunityRepository.NewVersion(), RecordedSubmissionStatus = status,
                ScoringInputRevision = current.ScoringInputRevision + (current.RecordedSubmissionStatus == status ? 0 : 1) };
            row = OpportunityRepository.Write(row, current);
            var now = clock.GetUtcNow();
            var entry = new OpportunityHistoryEntry
            {
                Id = OpportunityRepository.HistoryId(now, operation.RowKey), Kind = "Submission", AtUtc = now, Actor = operation.GetString("Actor")!,
                EventSlug = desired.EventSlug, EventName = current.Event.Name, Status = current.Status,
                Reason = $"{desired.TalkTitleUsed} · {desired.Status} ({desired.SubmissionId})",
            };
            var audit = new TableEntity(desired.EventSlug, entry.Id) { ["Kind"] = "History", ["IsFeedback"] = false };
            OpportunityRepository.WritePayload(audit, "Json", JsonSerializer.Serialize(entry, Json));
            actions.Add(new(TableTransactionActionType.Add, audit));
            operation["State"] = "Complete";
            foreach (var key in operation.Keys.Where(k => k == "Submission" || k.StartsWith("SubmissionChunk", StringComparison.Ordinal)).ToArray())
                operation.Remove(key);
            OpportunityRepository.WritePayload(operation, "Result", JsonSerializer.Serialize(new PlanningSubmissionResult(applied, current), Json));
        }
        row.Remove(Pending);
        actions.Add(new(TableTransactionActionType.UpdateReplace, row, row.ETag));
        actions.Add(new(TableTransactionActionType.UpdateReplace, operation, operation.ETag));
        try { await opportunities.SubmitTransactionAsync(actions, ct); }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412) { /* Resume from its durable receipt and current board state. */ }
    }

    private async Task<SubmissionRecord?> ApplySubmissionAsync(TableEntity operation, SubmissionRecord desired, CancellationToken ct)
    {
        var applied = await submissions.GetEntityIfExistsAsync<TableEntity>(desired.EventSlug, desired.SubmissionId, cancellationToken: ct);
        var existing = applied.HasValue ? applied.Value : null;
        if (existing?.GetString(SubmissionRepository.PlanningMarker) == operation.RowKey)
            return VerifyApplied(existing, operation.RowKey, desired);
        if (existing?.ETag.ToString() != operation.GetString("SubmissionETag")) return null;
        var record = existing ?? Mapping.ToEntity(desired);
        record[SubmissionRepository.PlanningMarker] = operation.RowKey;
        record["Status"] = desired.Status.ToString();
        if (desired.DecisionReceivedUtc is { } decisionDate) record["DecisionReceivedUtc"] = decisionDate.UtcDateTime;
        else record.Remove("DecisionReceivedUtc");
        try
        {
            if (existing is null) await submissions.AddEntityAsync(record, ct);
            else await submissions.UpdateEntityAsync(record, existing.ETag, TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412 or 404) { /* Check which conditional write won. */ }
        var saved = await submissions.GetEntityIfExistsAsync<TableEntity>(desired.EventSlug, desired.SubmissionId, cancellationToken: ct);
        return saved.HasValue ? VerifyApplied(saved.Value!, operation.RowKey, desired) : null;
    }

    private static SubmissionRecord? VerifyApplied(TableEntity entity, string commandKey, SubmissionRecord desired)
    {
        if (entity.GetString(SubmissionRepository.PlanningMarker) != commandKey) return null;
        var actual = SubmissionRepository.Read(entity);
        // Table emulators can persist datetimes at millisecond precision.
        var knownFacts = actual with { ETag = null, SubmittedOnUtc = desired.SubmittedOnUtc, DecisionReceivedUtc = desired.DecisionReceivedUtc };
        return knownFacts == desired && actual.SubmittedOnUtc.ToUnixTimeMilliseconds() == desired.SubmittedOnUtc.ToUnixTimeMilliseconds()
            && actual.DecisionReceivedUtc?.ToUnixTimeMilliseconds() == desired.DecisionReceivedUtc?.ToUnixTimeMilliseconds() ? actual : null;
    }

    private static T Read<T>(TableEntity entity, string property) =>
        JsonSerializer.Deserialize<T>(OpportunityRepository.ReadPayload(entity, property), Json)
        ?? throw new InvalidOperationException("Invalid submission command payload.");
}
