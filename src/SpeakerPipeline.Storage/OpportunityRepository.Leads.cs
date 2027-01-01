using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Storage;

internal sealed partial class OpportunityRepository
{
    private const string LeadBindingPartition = "__planning_leads";
    private const string LeadResultPrefix = "planning-lead-result-";

    public async Task<PlanningLeadResult> RecordLeadAsync(PlanningLeadRequest request, string key, string actor,
        Func<CancellationToken, Task<PreparedIngest>> prepare, CancellationToken ct = default)
    {
        ValidateKey(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await EnsureReadyAsync(ct);
        var fingerprint = Hash(JsonSerializer.Serialize(new { request, actor }, Json));
        var bindingKey = "lead-" + Hash(key);
        PreparedIngest? plan;
        try { plan = await FindLeadBindingAsync(bindingKey, fingerprint, ct); }
        catch (PlanningLeadKeyConflictException) when (request.RequiredNewSlug is not null)
        {
            // Older review commands included the slug in the command key only. Resume an
            // interrupted binding only if the original actor, request and new edition agree.
            fingerprint = Hash(JsonSerializer.Serialize(new { request = request with { RequiredNewSlug = null }, actor }, Json));
            plan = await FindLeadBindingAsync(bindingKey, fingerprint, ct);
            if (plan?.Result is { Status: IngestStatus.Updated, Slug: { } winner })
                return new(Review(plan, [winner]).Result, null);
            if (plan?.Result.Status != IngestStatus.Created || plan.Result.Slug != request.RequiredNewSlug)
                throw;
        }
        if (plan is null)
        {
            var candidate = await prepare(ct);
            ValidateLeadPreparation(candidate, request.Selection);
            if (request.RequiredNewSlug is { } slug && (candidate.Result.Status != IngestStatus.Created || candidate.Result.Slug != slug))
                throw new OpportunityConflictException("The reviewed creation must use the selected new slug.");
            if (candidate.Result.Status is IngestStatus.Created or IngestStatus.Updated or IngestStatus.AlreadyTracked)
                plan = await BindEditionAsync(bindingKey, fingerprint, candidate, request.Url, request.Note, actor, ct,
                    requireNew: request.RequiredNewSlug is not null);
            else
            {
                // A concurrent caller may already have established a successful plan.
                plan = await FindLeadBindingAsync(bindingKey, fingerprint, ct);
                if (plan is null) return new(candidate.Result, null);
            }
        }

        if (plan.Result.Status == IngestStatus.NeedsReview) return new(plan.Result, null);
        return await FinishLeadAsync(plan, bindingKey, fingerprint, request.Note, actor, ct);
    }

    private async Task<PlanningLeadResult> FinishLeadAsync(PreparedIngest plan, string bindingKey, string fingerprint,
        string? note, string actor, CancellationToken ct)
    {
        // The global binding is immutable. Its destination never changes even when discovery,
        // the source page, or a reviewed selection changes after the first successful preparation.
        var slug = plan.Result.Slug!;
        var saved = await ReplayAsync(slug, bindingKey, fingerprint, ct, LeadResultPrefix);
        if (saved is not null) return new(plan.Result, saved.ETag);

        var response = await client.GetEntityIfExistsAsync<TableEntity>(slug, CurrentRow, cancellationToken: ct);
        var original = response.HasValue ? response.Value : null;
        var current = original is null ? null : Read(original);
        if (current?.ETag != plan.ExpectedETag)
        {
            // A competing commit can land between the receipt and current-row reads.
            saved = await ReplayAsync(slug, bindingKey, fingerprint, ct, LeadResultPrefix);
            if (saved is not null) return new(plan.Result, saved.ETag);
            throw new OpportunityConflictException("The prepared edition changed. Review it before starting a new intake command.", current);
        }

        var withFacts = current is null ? NewFromFacts(plan.Facts!)
            : plan.Facts is null ? current : MergeFacts(current, plan.Facts);
        var now = clock.GetUtcNow();
        var action = new OpportunityActionRequest { Action = OpportunityAction.RecordLead, IdempotencyKey = bindingKey, Note = note };
        var updated = OpportunityTransitions.Apply(withFacts, action, now);
        var history = new OpportunityHistoryEntry
        {
            Id = HistoryId(now, bindingKey), Kind = "Action", AtUtc = now, Actor = actor,
            Action = action.Action, Status = updated.Status, Reason = DescribeAction(action, updated),
            EventSlug = slug, EventName = updated.Event.Name, EventSnapshot = updated.Event,
        };
        saved = await CommitAsync(original, updated, history, bindingKey, fingerprint, ct, LeadResultPrefix);
        return new(plan.Result, saved.ETag);
    }

    private async Task<PreparedIngest?> FindLeadBindingAsync(string rowKey, string fingerprint, CancellationToken ct)
    {
        var receipt = await client.GetEntityIfExistsAsync<TableEntity>(LeadBindingPartition, rowKey, cancellationToken: ct);
        if (!receipt.HasValue) return null;
        if (receipt.Value!.GetString("Fingerprint") != fingerprint) throw new PlanningLeadKeyConflictException();
        return Deserialize<PreparedIngest>(ReadPayload(receipt.Value, "Prepared"));
    }

    private async Task<PreparedIngest> BindEditionAsync(string rowKey, string fingerprint, PreparedIngest candidate,
        string sourceUrl, string? note, string? ownerActor, CancellationToken ct, bool requireNew = false)
    {
        var identityKeys = candidate.Result.Status == IngestStatus.Created
            ? EditionResolver.CreateIdentityKeys(candidate.Facts!, sourceUrl).Distinct(StringComparer.Ordinal)
                .Select(key => "identity-" + Hash(key)).ToArray()
            : [];
        if (identityKeys.Length > 99) throw new InvalidDataException("Too many identities in the prepared edition.");
        // All identity reservations and the immutable command binding share a Table partition.
        // Each collision either installs this request's binding or reduces the set of missing keys.
        for (var attempt = 0; attempt <= identityKeys.Length + 1; attempt++)
        {
            var reservations = await Task.WhenAll(identityKeys.Select(k => client.GetEntityIfExistsAsync<TableEntity>(LeadBindingPartition, k, cancellationToken: ct)));
            var claimed = reservations.Where(r => r.HasValue).Select(r => r.Value!).ToArray();
            if (claimed.Length > 0 && await FindLeadBindingAsync(rowKey, fingerprint, ct) is { } bound) return bound;
            var anchors = claimed.Select(r => r.GetString("FirstCommand")!).Distinct(StringComparer.Ordinal).ToArray();
            // A reviewed Create must not resume or write through another command's reservation.
            if (anchors.Length > 1 || requireNew && anchors.Length != 0)
                return Review(candidate, claimed.Select(r => r.GetString("Edition")!).Distinct(StringComparer.Ordinal).ToArray());
            var firstCommand = anchors.SingleOrDefault() ?? rowKey;
            var accepted = candidate;
            if (anchors.Length == 1)
            {
                accepted = await ResolveReservedLeadAsync(firstCommand, candidate, sourceUrl, ownerActor is not null, ct);
                if (accepted.Result.Status == IngestStatus.NeedsReview) return accepted;
            }
            var binding = new TableEntity(LeadBindingPartition, rowKey)
            {
                ["Kind"] = ownerActor is null ? "EditionFactsCreate" : "PlanningLeadBinding",
                ["Fingerprint"] = fingerprint, ["Actor"] = ownerActor, ["Note"] = note,
            };
            WritePayload(binding, "Prepared", JsonSerializer.Serialize(accepted, Json));
            var transactions = new List<TableTransactionAction> { new(TableTransactionActionType.Add, binding) };
            for (var i = 0; i < identityKeys.Length; i++)
                if (!reservations[i].HasValue)
                    transactions.Add(new(TableTransactionActionType.Add, new TableEntity(LeadBindingPartition, identityKeys[i])
                    {
                        ["Kind"] = "PlanningLeadIdentity", ["FirstCommand"] = firstCommand, ["Edition"] = accepted.Result.Slug,
                    }));
            try
            {
                await client.SubmitTransactionAsync(transactions, ct);
                return accepted;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                var prior = await FindLeadBindingAsync(rowKey, fingerprint, ct);
                if (prior is not null) return prior;
            }
        }
        throw new InvalidOperationException("Edition reservations changed repeatedly. Resume with this command key.");
    }

    private async Task<PreparedIngest> ResolveReservedLeadAsync(string firstCommand, PreparedIngest candidate, string inputUrl,
        bool mayBindAlias, CancellationToken ct)
    {
        var receipt = (await client.GetEntityAsync<TableEntity>(LeadBindingPartition, firstCommand, cancellationToken: ct)).Value;
        var initial = Deserialize<PreparedIngest>(ReadPayload(receipt, "Prepared"));
        var slug = initial.Result.Slug!;
        try
        {
            // Either normal intake lane may resume the original authorized creation after an interrupted reservation.
            if (receipt.GetString("Kind") == "EditionFactsCreate")
                await FinishFactsCreateAsync(initial.Facts!, firstCommand, ct);
            else
                await FinishLeadAsync(initial, firstCommand, receipt.GetString("Fingerprint")!, receipt.GetString("Note"), receipt.GetString("Actor")!, ct);
        }
        catch (OpportunityConflictException) { return Review(candidate, [slug]); }
        // Existing callers of PUT /events/{slug} require the exact requested slug; let them reread the winning edition.
        if (!mayBindAlias) return Review(candidate, [slug]);
        var target = await GetAsync(slug, ct);
        if (target is null) return Review(candidate, [slug]);
        var facts = candidate.Facts!;
        var incoming = new EditionCandidate(facts.Name, facts.EventDateStart, facts.Location, facts.EventUrl, facts.CfpUrl,
            facts.EditionSourceUrls?.FirstOrDefault() ?? inputUrl);
        if (EditionResolver.Resolve(incoming, [target.Event]).Kind != EditionMatchKind.Matched) return Review(candidate, [slug]);
        var prior = OpportunityMapping.Project(target);
        // Preserve the winner's observed facts. Associate this independently verified name and source with that edition.
        var aliases = (prior.EditionNameAliases ?? []).Append(facts.Name).Where(name =>
            !string.Equals(name, prior.Name, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var urls = (prior.EditionSourceUrls ?? []).Concat(facts.EditionSourceUrls ?? []).Concat([facts.EventUrl, facts.CfpUrl, inputUrl])
            .Select(EditionResolver.PageKey).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var updated = prior with { EditionNameAliases = aliases, EditionSourceUrls = urls };
        return new(candidate.Result with { Status = IngestStatus.Updated, Slug = slug, EventName = target.Event.Name,
            Message = "Matched the lead to the existing edition." }, updated, target.ETag);
    }

    private static PreparedIngest Review(PreparedIngest candidate, string[] slugs) => new(candidate.Result with
    {
        Status = IngestStatus.NeedsReview, Message = "Review the overlapping editions before saving this lead.", Slug = null, CandidateSlugs = slugs,
    }, null, null);

    private async Task<OpportunityRecord> ReserveFactsCreateAsync(EventRecord record, string sourceUrl, CancellationToken ct)
    {
        var fingerprint = Hash(JsonSerializer.Serialize(record, Json));
        var key = "facts-" + fingerprint;
        var candidate = new PreparedIngest(new IngestResult
        {
            Status = IngestStatus.Created, Message = "Discovered event edition.", Slug = record.Slug,
        }, record, null);
        var plan = await BindEditionAsync(key, fingerprint, candidate, sourceUrl, null, null, ct);
        if (plan.Result.Status != IngestStatus.Created)
        {
            var other = plan.Result.CandidateSlugs.Count == 1 ? await GetAsync(plan.Result.CandidateSlugs[0], ct) : null;
            throw new OpportunityConflictException("Another intake reserved an overlapping edition. Review the current inventory.", other);
        }
        return await FinishFactsCreateAsync(plan.Facts!, key, ct);
    }

    private static void ValidateLeadPreparation(PreparedIngest plan, IngestSelection? selection)
    {
        if (plan?.Result is not { } result || !Enum.IsDefined(result.Status) || string.IsNullOrWhiteSpace(result.Message))
            throw new InvalidDataException("Invalid response from the intake preparation service.");
        bool existing = result.Status is IngestStatus.Updated or IngestStatus.AlreadyTracked;
        bool actionable = existing || result.Status == IngestStatus.Created;
        bool requiresFacts = result.Status is IngestStatus.Updated or IngestStatus.Created;
        if (actionable && (!SlugSanitizer.IsValid(result.Slug) || result.Slug!.StartsWith("__", StringComparison.Ordinal)) ||
            existing && (string.IsNullOrWhiteSpace(plan.ExpectedETag) || plan.ExpectedETag == "*") ||
            !existing && plan.ExpectedETag is not null || requiresFacts != (plan.Facts is not null) ||
            plan.Facts is { } facts && (facts.Slug != result.Slug || string.IsNullOrWhiteSpace(facts.Name) || facts.ETag != plan.ExpectedETag) ||
            selection is not null && actionable && (!existing || result.Slug != selection.Slug || selection.ETag != plan.ExpectedETag))
            throw new InvalidDataException("The prepared facts, edition or version do not match the intake command.");
    }
}
