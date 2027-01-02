using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Migrate;

internal sealed record InventorySelection(string Row, string Action, string Reason, string? Slug = null,
    OpportunityStatus? Status = null, int? RevisitYear = null, string? NextAction = null, EventType? EventType = null, CfpEvidenceRecord? VerifiedCfp = null, string? DeclineReason = null,
    InventoryEditionDates? EditionDates = null, string? SubmissionUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EditionName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventoryClassification? Classification = null);
internal sealed record InventorySelections(string WorkbookHash, List<InventorySelection> Decisions);
internal sealed record InventoryReview(PlanningRow Source, string Disposition, string Reason, string[] Candidates, OpportunityRecord? Before);
internal sealed record InventoryPreview(string ApiOrigin, string PlanHash, InventoryPlan Plan, List<InventoryReview> Rows, string[] LiveOnly)
{
    public bool HasReviewedInventory() => Plan.ReviewChecksum == ReviewChecksum(Rows, LiveOnly) &&
        Rows.All(r => r.Disposition is "retained" or "create" or "update") &&
        Rows.Select(r => r.Source.Reference).Distinct().Count() == Rows.Count &&
        Rows.Where(r => r.Disposition is "create" or "update").Select(r => r.Source.Reference).Order(StringComparer.Ordinal)
            .SequenceEqual(Plan.Changes.Select(c => c.SourceRow).Order(StringComparer.Ordinal));

    private static string ReviewChecksum(List<InventoryReview> rows, string[] liveOnly) => InventoryPlan.Hash(new { Rows = rows, LiveOnly = liveOnly });
    public static InventoryPreview Build(Uri api, PlanningWorkbook workbook, IReadOnlyDictionary<string, OpportunityRecord> inventory,
        InventorySelections? decisions = null, MaintenanceSnapshot? snapshot = null)
    {
        var originalRows = workbook.Rows.Select(r => r.Reference).ToHashSet();
        if (originalRows.Count != workbook.Rows.Count || decisions is not null && (decisions.WorkbookHash != workbook.Hash ||
            decisions.Decisions.Any(d => !originalRows.Contains(d.Row) || string.IsNullOrWhiteSpace(d.Reason) || d.Action is not ("match" or "review" or "facts" or "use" or "new" or "keep")) ||
            decisions.Decisions.Select(d => d.Row).Distinct().Count() != decisions.Decisions.Count))
            throw new ArgumentException("Decisions must identify unique source rows in this exact workbook and include a reason.");
        var selected = decisions?.Decisions.ToDictionary(d => d.Row) ?? [];
        var proposals = new List<InventoryChange>();
        var review = new List<InventoryReview>();
        var pool = inventory.Values.Select(o => o.Event).ToList();
        var associated = new HashSet<string>();
        // Keep exact original source receipts. Re-previewing after a newer user edit must never undo it.
        var imported = new Dictionary<string, string>();
        var recordedFacts = new HashSet<(string Row, string Slug, string Facts)>();
        if (snapshot is not null)
        {
            var rows = snapshot.Tables["Opportunities"];
            var restores = rows.Where(r => r.RowKey.EndsWith("-restore", StringComparison.Ordinal)).Select(r => (r.PartitionKey, r.RowKey)).ToHashSet();
            foreach (var r in rows.Where(r => r.RowKey.StartsWith("history-inventory-", StringComparison.Ordinal) && !r.RowKey.EndsWith("-restore", StringComparison.Ordinal)))
                if (!restores.Contains((r.PartitionKey, r.RowKey + "-restore")) && r.Properties.TryGetValue("SourceFingerprint", out var hash))
                {
                    imported[hash.Value] = r.PartitionKey;
                    if (r.Properties.TryGetValue("OrganizerFactsFingerprint", out var facts))
                        recordedFacts.Add((hash.Value, r.PartitionKey, facts.Value));
                }
        }

        foreach (var row in workbook.Rows)
        {
            var fingerprint = InventoryPlan.Hash(row with { Row = 0 });
            var choice = selected.GetValueOrDefault(row.Reference);
            if (choice?.EditionName is not null && (choice.Action != "new" || string.IsNullOrWhiteSpace(choice.EditionName) || !SlugSanitizer.IsValid(choice.Slug)))
                throw new ArgumentException("An editionName requires a reviewed new decision with a nonblank title and an explicit valid slug.");
            var editionName = choice?.EditionName?.Trim() ?? row.Name;
            if (choice?.Classification is not null && choice.Action != "facts")
                throw new ArgumentException("Use a reviewed facts decision for classification.");
            var newFacts = choice?.Action == "facts" ? InventoryChange.OrganizerFactsFingerprint(choice.VerifiedCfp, choice.EditionDates, choice.SubmissionUrl, choice.Classification) : null;
            if (choice?.Action == "facts" && (choice.Slug is null || choice.Status is not null || choice.RevisitYear is not null || choice.NextAction is not null ||
                choice.EventType is not null || choice.DeclineReason is not null || newFacts is null))
                throw new ArgumentException("A facts decision names the existing edition and supplies only reviewed organizer facts.");
            if (imported.TryGetValue(fingerprint, out var known))
            {
                if (!inventory.TryGetValue(known, out var knownRecord)) throw new ArgumentException("An imported edition is missing its current record. Inspect the snapshot.");
                associated.Add(known);
                if (choice?.EditionName is not null && choice.Slug != known)
                    throw new ArgumentException("The reviewed new edition must match the slug previously imported from this source row.");
                if (newFacts is not null && choice!.Slug != known) throw new ArgumentException("The organizer correction must target the edition previously imported from this source row.");
                if (newFacts is null || recordedFacts.Contains((fingerprint, known, newFacts)))
                {
                    review.Add(new(row, "retained", "Previously imported. Subsequent decisions are preserved.", [known], knownRecord));
                    continue;
                }
            }
            var url = EditionResolver.PageKey(row.SourceLink);
            var start = ParseDate(row.EventDates);
            var match = EditionResolver.Resolve(new(editionName, start, row.Location, SourceUrl: url), pool);
            var candidates = match.Candidates.Select(e => e.Slug).ToArray();
            foreach (var slug in candidates.Where(inventory.ContainsKey)) associated.Add(slug);
            var slugKey = choice?.Slug ?? match.Slug;
            var before = slugKey is null ? null : inventory.GetValueOrDefault(slugKey);
            if (choice?.Action is "keep" or "review")
            {
                if (choice.Slug is not null && before is null) throw new ArgumentException("A retained target must exist in the snapshot.");
                if (before is not null) associated.Add(before.Slug);
                review.Add(new(row, choice.Action == "keep" ? "retained" : "review", choice.Reason, candidates, before)); continue;
            }
            if (choice?.Action is "use" or "match" or "facts" && before is null || choice?.Action == "new" && (slugKey is null || before is not null || !SlugSanitizer.IsValid(slugKey)))
                throw new ArgumentException("A reviewed match requires an existing slug; a reviewed addition requires an available slug.");
            if (choice?.Action == "match" && (choice.Status is not null || choice.RevisitYear is not null || choice.NextAction is not null || choice.EventType is not null || choice.VerifiedCfp is not null || choice.DeclineReason is not null || choice.EditionDates is not null || choice.SubmissionUrl is not null))
                throw new ArgumentException("An identity-only match cannot override owner fields.");
            if (choice is null && (match.Kind == EditionMatchKind.NeedsReview || slugKey is null))
            {
                review.Add(new(row, "review", "Edition identity is uncertain. Review the dates, URLs and location.", candidates, before)); continue;
            }
            if (before is not null) associated.Add(before.Slug);
            var evidence = JsonSerializer.Serialize(new { Source = row, Decision = choice }, PrivateFiles.Json);
            if (choice?.Action == "facts")
            {
                var correction = new InventoryChange(row.Reference, fingerprint, before!.Slug, before.ETag, evidence,
                    null, null, null, null, null, null, null, null, VerifiedCfp: choice.VerifiedCfp, EditionDates: choice.EditionDates,
                    SubmissionUrl: choice.SubmissionUrl, Classification: choice.Classification);
                var projected = correction.Project(before);
                if (choice.Classification is not null && InventoryPlan.Hash(projected) == InventoryPlan.Hash(before))
                {
                    review.Add(new(row, "retained", "Reviewed facts already match.", candidates, before));
                    continue;
                }
                proposals.Add(correction);
                review.Add(new(row, "update", choice.Reason, candidates, before));
                continue;
            }
            var status = choice?.Status ?? row.Sheet switch
            {
                "Submit" => OpportunityStatus.SubmitNow, "Outreach" => OpportunityStatus.Outreach,
                "Passed" => OpportunityStatus.NotPursuing, "Watch and deferred" => OpportunityStatus.Monitor, _ => (OpportunityStatus?)null
            };
            var closed = row.Sheet == "Closed";
            // A scheduling tab alone cannot establish an engagement, and an unknown follow-up year is never guessed.
            var timedDeferral = (row.Status ?? "").Contains("next year", StringComparison.OrdinalIgnoreCase) ||
                (IsDeferred(row.Status) && (row.Status!.Contains("until ", StringComparison.OrdinalIgnoreCase) || row.Status.Contains(" to ", StringComparison.OrdinalIgnoreCase)));
            var sourceDecision = System.Text.RegularExpressions.Regex.IsMatch(row.Status ?? "", @"\b(submitted|accepted|delivered|rejected|scheduled|confirmed)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            var hold = (choice is null || choice.Action == "match") && (row.Sheet == "Scheduled" || timedDeferral || sourceDecision ||
                before is not null && ((before.PlacementSource == PlacementSource.User || before.RecordedSubmissionStatus is not null || before.DoNotResurface ||
                    before.UserStatus is OpportunityStatus.NotPursuing or OpportunityStatus.Dropped or OpportunityStatus.Accepted or OpportunityStatus.Delivered or OpportunityStatus.Submitted or OpportunityStatus.Rejected ||
                    before.DeclineReason is not null || before.SnoozedUntilUtc is not null || before.RevisitYear is not null)
                    && status.HasValue && (status != before.Status || before.DoNotResurface) ||
                    closed && before.Event.CfpStatus is CfpStatus.Open or CfpStatus.NotYetOpen ||
                    row.Priority.HasValue && before.OwnerPriority.HasValue && row.Priority != before.OwnerPriority ||
                    status == OpportunityStatus.NotPursuing && Differs(row.Notes ?? row.Status, before.DeclineReason) ||
                    Differs(row.Angle, before.ProposedTalkAngle) || Differs(row.Notes, before.UserNotes) ||
                    before.RevisitYear.HasValue && status is not null));
            if (hold)
            {
                review.Add(new(row, "review", "Historical intent, timing or a live decision needs an explicit disposition.", candidates, before)); continue;
            }
            if ((row.Sheet == "Scheduled" || sourceDecision) && choice?.Status is null || timedDeferral && choice?.RevisitYear is null && choice?.Status is null)
                throw new ArgumentException("A reviewed engagement/deferral requires an explicit owner status or revisit year.");
            if (choice?.RevisitYear is not null) status = OpportunityStatus.NotPursuing;
            var create = before is not null ? null : new EventRecord
            {
                Slug = slugKey!, Name = editionName, EventType = choice?.EventType ?? EventType.Conference, Priority = Priority.NA,
                Category = EventCategory.Monitor, SourceSeenOn = SourceSeenOn.Manual, EventUrl = url, Location = row.Location,
                EventDateStart = start, StatusDetail = row.Status, CfpStatus = closed ? CfpStatus.Closed : CfpStatus.Unknown
            };
            var note = row.Notes;
            if (Differs(note, before?.UserNotes)) note = before!.UserNotes + Environment.NewLine + note;
            var sourceReason = choice?.DeclineReason ?? row.Notes ?? row.Status;
            var reason = sourceReason ?? before?.DeclineReason ?? choice?.Reason ?? "Owner pass recorded in the planning workbook.";
            var replaceReason = choice?.Action == "use" && status == OpportunityStatus.NotPursuing && choice.RevisitYear is null &&
                !string.IsNullOrWhiteSpace(sourceReason);
            // An unspecified deferral is still history. Keep it actionable without inventing a year.
            var nextAction = choice?.NextAction ?? (IsDeferred(row.Status) && choice?.RevisitYear is null && before?.OwnerNextAction is null
                ? "Review the deferred opportunity and choose when to revisit. " + row.Status : null);
            var change = new InventoryChange(row.Reference, fingerprint, slugKey!, before?.ETag, evidence, create, status, row.Priority, row.Angle,
                note, nextAction, reason, choice?.RevisitYear, editionName, url, closed, choice?.VerifiedCfp, replaceReason, choice?.EditionDates, choice?.SubmissionUrl);
            _ = change.Project(before);
            proposals.Add(change);
            if (create is not null && pool.All(e => e.Slug != create.Slug)) pool.Add(create);
            review.Add(new(row, before is null ? "create" : "update", choice?.Reason ?? "Workbook baseline", candidates, before));
        }
        // If more than one workbook row identifies the same edition, neither gets an implicit last-write win.
        var repeated = proposals.GroupBy(c => c.Slug, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g).Select(c => c.SourceRow).ToHashSet();
        foreach (var pending in review.Where(r => r.Disposition == "review" && r.Candidates.Length > 0))
            foreach (var c in proposals.Where(c => c.Create is not null && pending.Candidates.Contains(c.Slug))) repeated.Add(c.SourceRow);
        proposals.RemoveAll(c => repeated.Contains(c.SourceRow));
        for (var i = 0; i < review.Count; i++)
            if (repeated.Contains(review[i].Source.Reference)) review[i] = review[i] with { Disposition = "review", Reason = "Multiple workbook rows may be the same edition. Select one or resolve separate editions." };
        var liveOnly = inventory.Keys.Except(associated).Order().ToArray();
        var plan = new InventoryPlan(workbook.Hash, snapshot?.Checksum ?? "", proposals.ToArray(), ReviewChecksum(review, liveOnly));
        return new(api.AbsoluteUri, plan.Fingerprint(), plan, review, liveOnly);
    }

    private static bool IsDeferred(string? status) => status is not null && (status.Contains("defer", StringComparison.OrdinalIgnoreCase) || status.Contains("next year", StringComparison.OrdinalIgnoreCase));
    private static bool Differs(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && a != b;
    private static DateTimeOffset? ParseDate(string? text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
        ? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)) : null;
}
