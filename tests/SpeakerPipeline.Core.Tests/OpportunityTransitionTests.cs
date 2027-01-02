using SpeakerPipeline.Core;

namespace SpeakerPipeline.Core.Tests;

public sealed class OpportunityTransitionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-16T15:00:00Z");
    [Theory]
    [InlineData(OpportunityAction.AppendNote, null, "Sponsorship approved.", true)]
    [InlineData(OpportunityAction.AppendNote, "Sponsorship approved.", "Do not approve sponsorship.", true)]
    [InlineData(OpportunityAction.RecordLead, "Sponsorship approved.", "Approval withdrawn.", true)]
    [InlineData(OpportunityAction.SaveNotes, "Sponsorship approved.", null, true)]
    [InlineData(OpportunityAction.SaveNotes, "Sponsorship approved.", "Pursue sponsorship", false)]
    [InlineData(OpportunityAction.AppendNote, "Waiting.", "Still waiting.", false)]
    public void A_change_of_sponsorship_authority_invalidates_an_in_flight_decision(
        OpportunityAction action, string? before, string? note, bool invalidate)
    {
        var original = new OpportunityRecord { Event = Event() with { Route = EngagementRoute.SponsorOnly },
            UserNotes = before, ScoringInputRevision = 12 };
        var command = Request(action) with { Note = note };
        var updated = OpportunityTransitions.Apply(original, command, Now);
        Assert.Equal(original.ScoringInputRevision + (invalidate ? 1 : 0), updated.ScoringInputRevision);
        var ordinary = original with { Event = Event() };
        Assert.Equal(ordinary.ScoringInputRevision, OpportunityTransitions.Apply(ordinary, command, Now).ScoringInputRevision);
    }

    [Theory]
    [InlineData(EventCategory.Pass, OpportunityStatus.NotPursuing, false)]
    [InlineData(EventCategory.Skip, OpportunityStatus.Dropped, false)]
    [InlineData(EventCategory.Accepted, OpportunityStatus.Accepted, true)]
    [InlineData(EventCategory.Quarantine, OpportunityStatus.Review, false)]
    public void Import_preserves_placement_and_independent_suppression(EventCategory category, OpportunityStatus status, bool suppressed)
    {
        var imported = OpportunityMapping.Import(Event(category) with { DoNotResurface = suppressed });
        Assert.Equal(status, imported.Status);
        Assert.Equal(suppressed, imported.DoNotResurface);
        Assert.Equal(PlacementSource.Migration, imported.PlacementSource);
        Assert.Null(imported.UserTouchedAtUtc);
        Assert.Null(imported.LatestDecision);
        Assert.Equal(category, OpportunityMapping.Project(imported).Category);
    }
    [Fact]
    public void Machine_skip_is_reversible_and_user_position_wins()
    {
        var automatic = new OpportunityRecord { Event = Event(), SystemVerdict = Recommendation.Skip };
        Assert.Equal(OpportunityStatus.NotPursuing, automatic.Status);
        Assert.False(automatic.DoNotResurface);
        var submitted = OpportunityTransitions.Apply(automatic, Request(OpportunityAction.Submitted), Now);
        Assert.Equal(OpportunityStatus.Submitted, (submitted with { SystemVerdict = Recommendation.SubmitNow }).Status);
    }
    [Fact]
    public void Snooze_is_overlay_and_drop_restore_are_explicit()
    {
        var original = OpportunityMapping.Import(Event(EventCategory.SubmitNow));
        var snoozed = OpportunityTransitions.Apply(original, Request(OpportunityAction.Snooze7Days), Now);
        Assert.Equal(original.Status, snoozed.Status);
        Assert.Equal(Now.AddDays(7), snoozed.SnoozedUntilUtc);
        Assert.True(snoozed.IsSnoozed(Now.AddDays(6)));
        Assert.False(snoozed.IsSnoozed(Now.AddDays(7)));
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(original, Request(OpportunityAction.Drop), Now));
        var dropped = OpportunityTransitions.Apply(original, Request(OpportunityAction.Drop) with { ReasonCode = FeedbackReason.TooFar }, Now);
        Assert.True(dropped.DoNotResurface);
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(dropped, Request(OpportunityAction.FollowPipeline), Now));
        Assert.False(OpportunityTransitions.Apply(dropped, Request(OpportunityAction.Restore), Now).DoNotResurface);
    }
    [Fact]
    public void Demotion_requires_reason_and_override_is_not_feedback()
    {
        var original = OpportunityMapping.Import(Event(EventCategory.SubmitNow));
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(original, Request(OpportunityAction.SetStatus) with { Status = OpportunityStatus.Monitor }, Now));
        var changed = OpportunityTransitions.Apply(original, Request(OpportunityAction.SetRepeatTalkOverride) with { RepeatTalkOverride = true }, Now);
        Assert.True(changed.RepeatTalkOverride);
        Assert.Equal(original.ScoringInputRevision + 1, changed.ScoringInputRevision);
    }
    [Theory]
    [InlineData(OpportunityStatus.Submitted, OpportunityStatus.Monitor)]
    [InlineData(OpportunityStatus.Accepted, OpportunityStatus.Outreach)]
    [InlineData(OpportunityStatus.Delivered, OpportunityStatus.SubmitNow)]
    [InlineData(OpportunityStatus.Accepted, OpportunityStatus.Submitted)]
    public void Moving_backwards_from_workflow_progress_requires_explicit_reason(OpportunityStatus from, OpportunityStatus to)
    {
        var original = new OpportunityRecord { Event = Event(), UserStatus = from };
        var request = Request(OpportunityAction.SetStatus) with { Status = to };
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(original, request, Now));
        var changed = OpportunityTransitions.Apply(original, request with { ReasonCode = FeedbackReason.BadTiming }, Now);
        Assert.Equal(to, changed.Status);
        Assert.Equal(original.ScoringInputRevision + 1, changed.ScoringInputRevision);
    }
    [Fact]
    public void Reopening_rejected_opportunity_is_not_a_workflow_demotion()
    {
        var rejected = new OpportunityRecord { Event = Event(), UserStatus = OpportunityStatus.Rejected };
        Assert.Equal(OpportunityStatus.Monitor, OpportunityTransitions.Apply(rejected,
            Request(OpportunityAction.SetStatus) with { Status = OpportunityStatus.Monitor }, Now).Status);
    }
    private static OpportunityActionRequest Request(OpportunityAction action) => new() { Action = action, IdempotencyKey = Guid.NewGuid().ToString("n") };

    [Fact]
    public void Tracking_a_previously_suppressed_lead_preserves_the_edition_decision()
    {
        var source = new OpportunityRecord { Event = Event(), UserStatus = OpportunityStatus.Dropped, DoNotResurface = true,
            UserNotes = "Previously reviewed", PlacementSource = PlacementSource.User };
        var lead = OpportunityTransitions.Apply(source, Request(OpportunityAction.RecordLead) with { Note = "Updated CFP URL" }, Now);
        Assert.Equal(source.Status, lead.Status);
        Assert.True(lead.DoNotResurface);
        Assert.Equal(Now, lead.UserTouchedAtUtc);
        Assert.Equal("Previously reviewed\nUpdated CFP URL", lead.UserNotes);
        Assert.Equal(lead.UserNotes, OpportunityTransitions.Apply(lead, Request(OpportunityAction.RecordLead), Now).UserNotes);
    }

    [Fact]
    public void Partial_owner_edits_preserve_unmentioned_fields_and_explicitly_clear_values()
    {
        var record = new OpportunityRecord { Event = Event(), SystemVerdict = Recommendation.Outreach };
        var plan = Request(OpportunityAction.SetOwnerPlan) with { OwnerPriority = 1, ProposedTalkAngle = "Feedback loops", OwnerNextAction = "Ask about format" };
        var planned = OpportunityTransitions.Apply(record, plan, Now);
        var changed = OpportunityTransitions.Apply(planned, Request(OpportunityAction.SetOwnerPlan) with { OwnerPriority = 3 }, Now);
        Assert.Equal("Feedback loops", changed.ProposedTalkAngle);
        Assert.Equal(3, changed.OwnerPriority);
        Assert.Equal("Ask about format", changed.OwnerNextAction);
        Assert.Equal(OpportunityStatus.Outreach, changed.Status);
        var unranked = OpportunityTransitions.Apply(changed, Request(OpportunityAction.SetOwnerPlan) with { ClearOwnerPriority = true, ProposedTalkAngle = "" }, Now);
        Assert.Null(unranked.OwnerPriority);
        Assert.Null(unranked.ProposedTalkAngle);
        Assert.Equal(changed.OwnerNextAction, unranked.OwnerNextAction);
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(record, plan with { ClearOwnerPriority = true }, Now));
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(record, plan with { OwnerPriority = 0 }, Now));
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(record, Request(OpportunityAction.SetOwnerPlan), Now));
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(record, plan with { Action = OpportunityAction.Snooze7Days }, Now));
    }

    [Fact]
    public void A_note_with_a_plan_uses_the_same_append_limit_as_a_standalone_note()
    {
        var original = new OpportunityRecord { Event = Event(), UserNotes = new string('a', 7998) };
        var plan = Request(OpportunityAction.SetOwnerPlan) with { OwnerPriority = 1, Note = " b " };
        var updated = OpportunityTransitions.Apply(original, plan, Now);
        Assert.Equal(original.UserNotes + "\nb", updated.UserNotes);
        Assert.Equal(updated.UserNotes, OpportunityTransitions.Apply(updated, plan with { Note = " " }, Now).UserNotes);
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(original, plan with { Note = "bc" }, Now));
    }

    [Fact]
    public void Edition_decline_and_deferral_keep_history_searchable_without_suppression()
    {
        var source = new OpportunityRecord { Event = Event() with { Name = "North Woods 2026" }, UserNotes = "First" };
        var note = OpportunityTransitions.Apply(source, Request(OpportunityAction.AppendNote) with { Note = "Second" }, Now);
        Assert.Equal("First\nSecond", note.UserNotes);
        var pass = Request(OpportunityAction.DeclineEdition) with { Note = "Dates clash" };
        var declined = OpportunityTransitions.Apply(note, pass, Now);
        Assert.False(declined.DoNotResurface);
        Assert.Equal("Dates clash", declined.DeclineReason);
        Assert.Equal(OpportunityStatus.NotPursuing, (declined with { SystemVerdict = Recommendation.SubmitNow }).Status);
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(source, pass with { Note = "" }, Now));
        var defer = Request(OpportunityAction.DeferEdition) with { TargetYear = 2027 };
        Assert.Throws<ArgumentException>(() => OpportunityTransitions.Apply(source, defer with { TargetYear = 2026 }, Now));
        var deferred = OpportunityTransitions.Apply(declined, defer, Now);
        Assert.False(deferred.DoNotResurface);
        Assert.Null(deferred.SnoozedUntilUtc);
        Assert.Equal(2027, deferred.RevisitYear);
        Assert.Equal(RevisitState.AwaitingEdition, Assert.Single(OpportunityRevisits.Find([deferred], Now)).State);
        var next = new OpportunityRecord { Event = Event() with { Name = "North Woods 2027", Slug = "north-2027", CfpStatus = CfpStatus.Open,
            CfpEvidence = new("https://example.invalid/cfp", Now, CfpStatus.Open, Now.AddDays(10), CfpDeadlinePrecision.ZonedTime, null, true) } };
        var ready = Assert.Single(OpportunityRevisits.Find([deferred, next], Now));
        Assert.Equal(RevisitState.Open, ready.State);
        Assert.Equal(next.Slug, ready.Target!.Slug);
        Assert.Equal(RevisitState.AlreadyDecided, Assert.Single(OpportunityRevisits.Find([deferred, next with
            { UserStatus = OpportunityStatus.NotPursuing }], Now)).State);
        Assert.Equal(RevisitState.AwaitingConfirmation, Assert.Single(OpportunityRevisits.Find([deferred, next], Now.AddDays(20))).State);
        var duplicate = next with { Event = next.Event with { Slug = "second-north-2027" } };
        Assert.Equal(RevisitState.NeedsReview, Assert.Single(OpportunityRevisits.Find([deferred, next, duplicate], Now)).State);
        Assert.Null(OpportunityTransitions.Apply(deferred, Request(OpportunityAction.CancelRevisit), Now).RevisitYear);
        Assert.Equal(OpportunityStatus.NotPursuing, deferred.Status);
    }
    internal static EventRecord Event(EventCategory category = EventCategory.Monitor) => new() { Slug = "fictional-event", Name = "Fictional event", EventType = EventType.Conference, Category = category, Priority = Priority.Medium };
}
