using System.IO.Compression;
using SpeakerPipeline.Core;
using SpeakerPipeline.Migrate;

namespace SpeakerPipeline.Migrate.Tests;

public sealed class InventoryPreviewTests
{
    private static readonly Uri Origin = new("https://fictional.example/");

    [Fact]
    public void Reviewed_classification_preserves_owner_state_and_repeat_preview_is_empty()
    {
        var original = Live("oak", "Oak Community 2028") with
        {
            UserStatus = OpportunityStatus.Outreach, PlacementSource = PlacementSource.User, OwnerPriority = 2
        };
        Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<InventoryClassification>("{}"));
        var book = new PlanningWorkbook(InventoryPlan.Hash("classification"), [Row("Outreach", 6, original.Event.Name)]);
        var classification = new InventoryClassification(OpportunityKind.CommunityCall, EngagementRoute.StandingApplication,
            EventFormat.Virtual, new(2028, 1, 28), 30, "Search");
        var choices = new InventorySelections(book.Hash, [new("Outreach!A6", "facts", "Verified rolling form", "oak", Classification: classification)]);
        var preview = InventoryPreview.Build(Origin, book, new Dictionary<string, OpportunityRecord> { ["oak"] = original }, choices);
        Assert.Null(original.Event.Kind);
        var change = Assert.Single(preview.Plan.Changes);
        var updated = change.Project(original);
        Assert.True(updated.Event.IsStanding);
        Assert.Equal(classification.ReviewBy, updated.Event.ReviewBy);
        Assert.Equal(original.UserStatus, updated.UserStatus);
        Assert.Equal(original.OwnerPriority, updated.OwnerPriority);
        Assert.Equal(original.PlacementSource, updated.PlacementSource);
        Assert.Equal(OpportunityStatus.Accepted, change.Project(original with { UserStatus = OpportunityStatus.Accepted }).Status);
        Assert.Throws<ArgumentException>(() => change.Project(original with { UserStatus = OpportunityStatus.Delivered }));
        Assert.Throws<ArgumentException>(() => change.Project(original with { ETag = "newer" }));
        Assert.Empty(InventoryPreview.Build(Origin, book,
            new Dictionary<string, OpportunityRecord> { ["oak"] = updated }, choices).Plan.Changes);
    }

    [Fact]
    public void Workbook_passes_override_pipeline_placements_and_newer_explicit_decisions_and_live_only_rows_survive()
    {
        var match = Live("summit", "Oak Summit 2028");
        var protectedRecord = Live("forum", "Pine Forum 2028") with { UserStatus = OpportunityStatus.Drafting, PlacementSource = PlacementSource.User };
        var liveOnly = Live("separate", "Spruce Day 2028");
        var rows = new[] { Row("Passed", 6, match.Event.Name), Row("Passed", 7, protectedRecord.Event.Name),
            Row("Closed", 6, "Fir Conf 2028"), Row("Scheduled", 6, "Cedar Forum 2028") };
        var book = new PlanningWorkbook(InventoryPlan.Hash("source"), rows);
        var records = new[] { match, protectedRecord, liveOnly }.ToDictionary(r => r.Slug);
        var preview = InventoryPreview.Build(Origin, book, records);
        Assert.Equal(new[] { "update", "review", "create", "review" }, preview.Rows.Select(r => r.Disposition));
        Assert.Equal(["separate"], preview.LiveOnly);
        var projected = preview.Plan.Changes[0].Project(match);
        Assert.Equal(OpportunityStatus.NotPursuing, projected.Status);
        Assert.Equal(3, projected.OwnerPriority);
        Assert.False(projected.DoNotResurface);
        Assert.Equal("angle", projected.ProposedTalkAngle);
        var closed = preview.Plan.Changes[1].Project(null);
        Assert.Equal(CfpStatus.Closed, closed.Event.CfpStatus);
        Assert.Null(closed.UserStatus);
        var selected = new InventorySelections(book.Hash, [new("Passed!A7", "keep", "Later explicit decision", "forum"),
            new("Scheduled!A6", "new", "Confirmed invitation", "cedar-2028", OpportunityStatus.Accepted)]);
        var reviewed = InventoryPreview.Build(Origin, book, records, selected);
        Assert.True(reviewed.HasReviewedInventory());
        Assert.False((reviewed with { Rows = [] }).HasReviewedInventory());
        Assert.False(preview.HasReviewedInventory());
        Assert.DoesNotContain(reviewed.Rows, r => r.Disposition == "review");
        Assert.DoesNotContain(reviewed.Plan.Changes, c => c.Slug == protectedRecord.Slug);
        Assert.Equal(OpportunityStatus.Accepted, reviewed.Plan.Changes[^1].OwnerStatus);
        Assert.Throws<ArgumentException>(() => InventoryPreview.Build(Origin, book, records, selected with { WorkbookHash = InventoryPlan.Hash("changed") }));
    }

    [Fact]
    public void Reviewed_new_edition_uses_its_selected_name_and_slug_and_retains_workbook_title_in_the_receipt()
    {
        var otherEdition = Live("oak-forum-north-2028", "Oak Forum North 2028");
        var row = Row("Outreach", 6, otherEdition.Event.Name);
        var book = new PlanningWorkbook(InventoryPlan.Hash("workbook"), [row]);
        var records = new Dictionary<string, OpportunityRecord> { [otherEdition.Slug] = otherEdition };
        var decision = new InventorySelection(row.Reference, "new", "Owner selected the southern edition", "oak-forum-south-2028",
            EditionName: "Oak Forum South 2028");
        InventoryPreview Preview(InventorySelection d, MaintenanceSnapshot? snapshot = null) =>
            InventoryPreview.Build(Origin, book, records, new(book.Hash, [d]), snapshot);
        var preview = Preview(decision);
        var change = Assert.Single(preview.Plan.Changes);
        var created = change.Project(null);
        Assert.Equal(decision.Slug, created.Slug);
        Assert.Equal(decision.EditionName, created.Event.Name);
        Assert.DoesNotContain(row.Name, created.Event.EditionNameAliases ?? []);
        Assert.Equal(row.Name, Assert.Single(preview.Rows).Source.Name);
        Assert.Contains(otherEdition.Slug, preview.LiveOnly);
        using var evidence = System.Text.Json.JsonDocument.Parse(change.Evidence);
        Assert.Equal(row.Name, evidence.RootElement.GetProperty("source").GetProperty("name").GetString());
        Assert.Equal(decision.EditionName, evidence.RootElement.GetProperty("decision").GetProperty("editionName").GetString());
        Assert.Equal(InventoryPlan.Hash(row with { Row = 0 }), change.SourceFingerprint);

        records[created.Slug] = created with { UserStatus = OpportunityStatus.Drafting };
        Assert.Throws<ArgumentException>(() => Preview(decision));
        var receipt = new MaintenanceEntity { PartitionKey = created.Slug, RowKey = "history-inventory-original", ETag = "token",
            Properties = new() { ["SourceFingerprint"] = new(MaintenanceValueType.String, change.SourceFingerprint) } };
        var snapshot = new MaintenanceSnapshot { SnapshotId = "fixture", Checksum = "fixture", Target = new() { TableEndpoint = "fixture" },
            Tables = new() { ["Opportunities"] = [receipt] } };
        var repeated = Preview(decision, snapshot);
        Assert.Empty(repeated.Plan.Changes);
        var retained = Assert.Single(repeated.Rows);
        Assert.Equal("retained", retained.Disposition);
        Assert.Equal(created.Slug, Assert.Single(retained.Candidates));
        Assert.Equal(OpportunityStatus.Drafting, retained.Before!.UserStatus);
        Assert.Throws<ArgumentException>(() => Preview(decision with { Slug = otherEdition.Slug }, snapshot));
        foreach (var action in new[] { "keep", "review", "match", "use", "facts" })
            Assert.Throws<ArgumentException>(() => Preview(decision with { Action = action }, snapshot));
        Assert.Throws<ArgumentException>(() => Preview(decision with { Slug = null }));
        Assert.Throws<ArgumentException>(() => Preview(decision with { EditionName = "  " }));
    }

    [Fact]
    public void Duplicate_source_rows_and_ambiguous_editions_are_held_and_previous_import_preserves_newer_decisions()
    {
        var row = Row("Passed", 6, "Oak Summit 2028");
        var duplicate = row with { Row = 7 };
        var book = new PlanningWorkbook(InventoryPlan.Hash("workbook"), [row, duplicate]);
        var preview = InventoryPreview.Build(Origin, book, new Dictionary<string, OpportunityRecord>());
        Assert.Empty(preview.Plan.Changes);
        Assert.All(preview.Rows, r => Assert.Equal("review", r.Disposition));
        var live = Live("oak-summit-2028", row.Name) with { OwnerPriority = 1, UserStatus = OpportunityStatus.Accepted };
        var fp = InventoryPlan.Hash(row with { Row = 0 });
        var snap = new MaintenanceSnapshot { SnapshotId = "fixture", Checksum = "fixture", Target = new() { TableEndpoint = "fixture" },
            Tables = new() { ["Opportunities"] = [new() { PartitionKey = live.Slug, RowKey = "history-inventory-previous", ETag = "token",
                Properties = new() { ["SourceFingerprint"] = new(MaintenanceValueType.String, fp) } }] } };
        var repeat = InventoryPreview.Build(Origin, book with { Rows = [row] }, new Dictionary<string, OpportunityRecord> { [live.Slug] = live }, snapshot: snap);
        Assert.Empty(repeat.Plan.Changes);
        Assert.Equal("retained", Assert.Single(repeat.Rows).Disposition);
    }

    [Theory]
    [InlineData(OpportunityStatus.NotPursuing)]
    [InlineData(OpportunityStatus.Accepted)]
    [InlineData(OpportunityStatus.Delivered)]
    [InlineData(OpportunityStatus.Submitted)]
    [InlineData(OpportunityStatus.Rejected)]
    public void Legacy_historical_placement_wins_over_automatic_reopening(OpportunityStatus historical)
    {
        var edition = Live("oak-2028", "Oak 2028") with { UserStatus = historical, PlacementSource = PlacementSource.Migration, SystemVerdict = null };
        var row = Row("Submit", 6, edition.Event.Name);
        var book = new PlanningWorkbook(InventoryPlan.Hash("source"), [row]);
        var live = new Dictionary<string, OpportunityRecord> { [edition.Slug] = edition };
        var match = new InventorySelections(book.Hash, [new(row.Reference, "match", "Identical edition", edition.Slug)]);
        var preview = InventoryPreview.Build(Origin, book, live, match);
        Assert.Empty(preview.Plan.Changes);
        Assert.Equal("review", Assert.Single(preview.Rows).Disposition);
        var reviewed = InventoryPreview.Build(Origin, book, live, new(book.Hash, [new(row.Reference, "keep", "Retain historical decision", edition.Slug)]));
        Assert.Empty(reviewed.Plan.Changes);
        Assert.Equal("retained", Assert.Single(reviewed.Rows).Disposition);
    }

    [Fact]
    public void Reads_excel_shared_strings_sparse_cells_numeric_dates_links_and_private_review_location()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".xlsx");
        try
        {
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
            {
                const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
                Part(zip, "xl/workbook.xml", $"<workbook xmlns='{ns}' xmlns:r='{rel}'><sheets><sheet name='Passed' r:id='a'/></sheets></workbook>");
                Part(zip, "xl/_rels/workbook.xml.rels", "<Relationships><Relationship Id='a' Target='/xl/worksheets/sheet1.xml'/></Relationships>");
                Part(zip, "xl/sharedStrings.xml", $"<sst xmlns='{ns}'><si><t>Oak Summit 2028</t></si></sst>");
                var headers = new[] { "Opportunity", "Owner priority", "Current status", "CFP deadline", "Event dates", "Location and format", "Talk angle", "Notes", "Lead source", "Source link" };
                var h = string.Concat(headers.Select((value, i) => $"<c r='{(char)('A' + i)}5' t='inlineStr'><is><t>{value}</t></is></c>"));
                Part(zip, "xl/worksheets/sheet1.xml", $"<worksheet xmlns='{ns}' xmlns:r='{rel}'><sheetData><row r='5'>{h}</row><row r='6'><c r='A6' t='s'><v>0</v></c><c r='B6'><v>3</v></c><c r='E6'><v>46023</v></c></row></sheetData><hyperlinks><hyperlink ref='J6' r:id='link'/></hyperlinks></worksheet>");
                Part(zip, "xl/worksheets/_rels/sheet1.xml.rels", "<Relationships><Relationship Id='link' Target='https://example.invalid/event' TargetMode='External'/></Relationships>");
            }
            var workbook = PlanningWorkbook.Read(file);
            var row = Assert.Single(workbook.Rows);
            Assert.Equal("Passed!A6", row.Reference);
            Assert.Equal("Oak Summit 2028", row.Name);
            Assert.Equal("2026-01-01", row.EventDates);
            Assert.Equal(3, row.Priority);
            Assert.Null(row.Notes);
            Assert.Equal("https://example.invalid/event", row.SourceLink);
            Assert.True(InventoryPlan.IsHash(workbook.Hash));
        }
        finally { File.Delete(file); }
    }

    private static void Part(ZipArchive zip, string name, string xml)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(xml);
    }
    [Fact]
    public void A_matching_historical_pass_does_not_replace_a_newer_owner_reason()
    {
        var edition = Live("oak-2028", "Oak 2028") with { UserStatus = OpportunityStatus.NotPursuing, PlacementSource = PlacementSource.User, DeclineReason = "Travel" };
        var row = Row("Passed", 6, edition.Event.Name) with { Notes = "Budget" };
        var preview = InventoryPreview.Build(Origin, new(InventoryPlan.Hash("source"), [row]), new Dictionary<string, OpportunityRecord> { [edition.Slug] = edition });
        Assert.Equal("review", Assert.Single(preview.Rows).Disposition);
        Assert.Empty(preview.Plan.Changes);
        var decision = new InventorySelections(InventoryPlan.Hash("source"), [new(row.Reference, "use", "Confirmed the workbook reason", edition.Slug)]);
        var explicitPreview = InventoryPreview.Build(Origin, new(decision.WorkbookHash, [row]), new Dictionary<string, OpportunityRecord> { [edition.Slug] = edition }, decision);
        Assert.Equal("Budget", Assert.Single(explicitPreview.Plan.Changes).Project(edition).DeclineReason);
    }

    [Fact]
    public void Blank_source_reason_preserves_live_pass_reason_owner_placement_and_snooze_while_importing_rank()
    {
        var prior = Live("oak-2028", "Oak 2028") with { UserStatus = OpportunityStatus.NotPursuing, PlacementSource = PlacementSource.User,
            DeclineReason = "Travel", SnoozedUntilUtc = DateTimeOffset.Parse("2028-04-12T00:00:00Z") };
        var row = Row("Passed", 6, prior.Event.Name) with { Notes = null, Status = null };
        var preview = InventoryPreview.Build(Origin, new(InventoryPlan.Hash("source"), [row]), new Dictionary<string, OpportunityRecord> { [prior.Slug] = prior });
        var updated = Assert.Single(preview.Plan.Changes).Project(prior);
        Assert.Equal(prior.DeclineReason, updated.DeclineReason);
        Assert.Equal(prior.PlacementSource, updated.PlacementSource);
        Assert.Equal(prior.SnoozedUntilUtc, updated.SnoozedUntilUtc);
        Assert.Equal(row.Priority, updated.OwnerPriority);
    }
    [Fact]
    public void Organizer_facts_correct_event_and_cutoff_without_changing_submission_portal_or_owner_plan()
    {
        var checkedUtc = DateTimeOffset.Parse("2027-11-30T15:00:00Z");
        var date = new DateOnly(2028, 4, 16);
        var dates = new InventoryEditionDates("https://organizer.example/program", checkedUtc, date, date.AddDays(4), "Five consecutive program days.");
        var cfp = new CfpEvidenceRecord("https://organizer.example/call", checkedUtc, CfpStatus.Closed, checkedUtc.AddDays(-7), CfpDeadlinePrecision.ZonedTime, "Closed at 15:00 UTC", true);
        var prior = Live("oak-2028", "Oak 2028") with { UserStatus = OpportunityStatus.Drafting, PlacementSource = PlacementSource.User,
            OwnerPriority = 1, UserNotes = "owner note", ProposedTalkAngle = "owner angle", OwnerNextAction = "owner follow-up",
            RecordedSubmissionStatus = SubmissionStatus.Submitted, SnoozedUntilUtc = checkedUtc.AddMonths(1) };
        prior = prior with { Event = prior.Event with { CfpUrl = "https://application.example/oak" } };
        var row = Row("Closed", 6, prior.Event.Name) with { Status = "submitted", SourceLink = "https://unverified.example/oak" };
        var book = new PlanningWorkbook(InventoryPlan.Hash("cfp"), [row]);
        var records = new Dictionary<string, OpportunityRecord> { [prior.Slug] = prior };
        var decision = new InventorySelection(row.Reference, "facts", "Organizer confirmed", prior.Slug, VerifiedCfp: cfp, EditionDates: dates);
        InventoryPreview Preview(InventorySelection d) => InventoryPreview.Build(Origin, book, records, new(book.Hash, [d]));
        var preview = Preview(decision);
        Assert.True(preview.HasReviewedInventory());
        var change = Assert.Single(preview.Plan.Changes);
        var corrected = change.Project(prior);
        Assert.Equal(prior, corrected with { Event = prior.Event });
        Assert.Equal(prior.Event with { EventDateStart = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            EventDateEnd = date.AddDays(4).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), CfpEvidence = cfp, CfpStatus = cfp.Status, CfpDeadline = cfp.Deadline }, corrected.Event);
        Assert.Contains(dates.SourceUrl, change.Evidence);
        Assert.Equal("https://application.example/new", Assert.Single(Preview(decision with { SubmissionUrl = "https://application.example/new" }).Plan.Changes).Project(prior).Event.CfpUrl);
        Assert.Throws<ArgumentException>(() => Preview(decision with { Status = OpportunityStatus.Outreach }));
        Assert.Throws<ArgumentException>(() => Preview(decision with { Action = "match" }));
        Assert.Throws<ArgumentException>(() => Preview(decision with { EditionDates = dates with { End = date.AddDays(-1) } }));
        Assert.Throws<ArgumentException>(() => Preview(decision with { VerifiedCfp = null, SubmissionUrl = "https://unverified.example/apply" }));
        var separated = decision with { EditionDates = null, Reason = "April 16 in person and April 20 online. Source https://organizer.example/program" };
        var separatedChange = Assert.Single(Preview(separated).Plan.Changes);
        var separateDays = separatedChange.Project(prior).Event;
        Assert.Null(separateDays.EventDateStart);
        Assert.Null(separateDays.EventDateEnd);
        Assert.Contains("April 16 in person and April 20 online", separatedChange.Evidence);
        var middle = date.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var blackout = new BlackoutRecord { BlackoutId = "between-dates", StartDate = middle, EndDate = middle, Hardness = BlackoutHardness.Hard, Reason = "Unavailable" };
        Assert.False(Agents.TrackerMaintenance.ConflictEvaluator.Evaluate(separateDays, [blackout], [], 0, 1).Family);

        var imported = new MaintenanceEntity { PartitionKey = prior.Slug, RowKey = "history-inventory-original", ETag = "fixture",
            Properties = new() { ["SourceFingerprint"] = new(MaintenanceValueType.String, change.SourceFingerprint) } };
        var snapshot = new MaintenanceSnapshot { SnapshotId = "fixture", Checksum = "fixture", Target = new() { TableEndpoint = "fixture" },
            Tables = new() { ["Opportunities"] = [imported] } };
        var progressed = corrected with { UserStatus = OpportunityStatus.Accepted, ETag = "later-version" };
        records[prior.Slug] = progressed;
        InventoryPreview Repeat(InventorySelection d) => InventoryPreview.Build(Origin, book, records, new(book.Hash, [d]), snapshot);
        Assert.Single(Repeat(decision).Plan.Changes);
        imported.Properties["OrganizerFactsFingerprint"] = new(MaintenanceValueType.String,
            InventoryChange.OrganizerFactsFingerprint(cfp, dates, null)!);
        Assert.Empty(Repeat(decision).Plan.Changes);
        var later = cfp with { CheckedAtUtc = checkedUtc.AddDays(1), Deadline = checkedUtc.AddDays(2), Status = CfpStatus.Open };
        var refreshed = Assert.Single(Repeat(decision with { VerifiedCfp = later }).Plan.Changes).Project(progressed);
        Assert.Equal(later, refreshed.Event.CfpEvidence);
        Assert.Equal(progressed, refreshed with { Event = progressed.Event });
        Assert.Throws<ArgumentException>(() => Repeat(decision with { Slug = "unrelated-edition" }));
    }

    private static PlanningRow Row(string sheet, int num, string name) => new(sheet, num, name, 3, null, "unknown", null, null, "angle", "reason", null, null);
    private static OpportunityRecord Live(string slug, string name) => new() { ETag = "version", SystemVerdict = Recommendation.SubmitNow,
        Event = new() { Slug = slug, Name = name, EventType = EventType.Conference, Priority = Priority.NA, Category = EventCategory.Monitor } };
}
