namespace SpeakerPipeline.Core;

/// <summary>Pure action rules shared by storage tests; user placement never follows later model verdicts.</summary>
public static class OpportunityTransitions
{
    public static OpportunityRecord Apply(OpportunityRecord current, OpportunityActionRequest request, DateTimeOffset now)
    {
        if (!Enum.IsDefined(request.Action) || (request.Status is { } status && !Enum.IsDefined(status)) ||
            (request.ReasonCode is { } reason && !Enum.IsDefined(reason)))
            throw new ArgumentException("Unknown action, status or feedback reason.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            throw new ArgumentException("An idempotency key of at most 200 characters is required.");
        if (request.Note?.Length > 8000) throw new ArgumentException("Notes must be at most 8000 characters.");
        if (request.Action != OpportunityAction.SetOwnerPlan &&
            (request.OwnerPriority is not null || request.ClearOwnerPriority || request.ProposedTalkAngle is not null || request.OwnerNextAction is not null))
            throw new ArgumentException("Use SetOwnerPlan to change priority, proposed talk or next action.");
        if (request.TargetYear is not null && request.Action != OpportunityAction.DeferEdition)
            throw new ArgumentException("A target year belongs to DeferEdition.");
        if (current.DoNotResurface && request.Action is OpportunityAction.DeclineEdition or OpportunityAction.DeferEdition)
            throw new ArgumentException("Restore the suppressed opportunity before changing its edition decision.");
        if (request.ReasonCode is not null && request.Action is not (OpportunityAction.Feedback or OpportunityAction.Drop or OpportunityAction.SetStatus))
            throw new ArgumentException("Feedback reasons belong to feedback, demotion or Drop actions.");
        if (request.Action == OpportunityAction.Drop && request.ReasonCode is null)
            throw new ArgumentException("Drop requires a feedback reason.");
        if (request.Action == OpportunityAction.Feedback && request.Agree is null)
            throw new ArgumentException("Feedback requires agree or disagree.");
        if (request.Action == OpportunityAction.SetStatus && request.Status is null)
            throw new ArgumentException("SetStatus requires a status.");
        if (request.Action == OpportunityAction.SetStatus && request.Status == OpportunityStatus.Dropped)
            throw new ArgumentException("Use the Drop action with a reason.");
        if (request.Action == OpportunityAction.SetStatus && request.Status is { } destination &&
            Rank(current.Status) > 0 && Rank(destination) >= 0 && Rank(destination) < Rank(current.Status) && request.ReasonCode is null)
            throw new ArgumentException("Demoting an opportunity requires a feedback reason.");
        if (request.Action == OpportunityAction.SetRepeatTalkOverride && request.RepeatTalkOverride is null)
            throw new ArgumentException("An explicit repeat-talk preference is required.");
        if (request.RepeatTalkOverride is not null && request.Action != OpportunityAction.SetRepeatTalkOverride)
            throw new ArgumentException("Use the dedicated repeat-talk override action.");
        if (request.Action == OpportunityAction.RetireFeedback && string.IsNullOrWhiteSpace(request.FeedbackId))
            throw new ArgumentException("Retiring feedback requires its ID.");
        if (request.DecisionId is not null && request.DecisionId != current.LatestDecisionId)
            throw new OpportunityConflictException("Feedback targets a superseded decision. Refresh before replying.", current);

        var updated = request.Action switch
        {
            OpportunityAction.SetStatus => current with { UserStatus = request.Status, PlacementSource = PlacementSource.User, UserTouchedAtUtc = now },
            OpportunityAction.Submitted => current with { UserStatus = OpportunityStatus.Submitted, PlacementSource = PlacementSource.User, UserTouchedAtUtc = now, SnoozedUntilUtc = null },
            OpportunityAction.Snooze7Days => current with { SnoozedUntilUtc = now.AddDays(7) },
            OpportunityAction.Drop => current with { UserStatus = OpportunityStatus.Dropped, PlacementSource = PlacementSource.User, UserTouchedAtUtc = now, DoNotResurface = true, SnoozedUntilUtc = null },
            OpportunityAction.FollowPipeline when !current.DoNotResurface => current with { UserStatus = null, PlacementSource = PlacementSource.Pipeline, UserTouchedAtUtc = now },
            OpportunityAction.FollowPipeline => throw new ArgumentException("Restore a suppressed opportunity before following the pipeline."),
            OpportunityAction.Restore => current with { UserStatus = OpportunityStatus.Monitor, PlacementSource = PlacementSource.User, UserTouchedAtUtc = now, DoNotResurface = false, SnoozedUntilUtc = null },
            OpportunityAction.SaveNotes => current with { UserNotes = request.Note },
            OpportunityAction.SetOwnerPlan => ApplyOwnerPlan(current, request, now),
            OpportunityAction.AppendNote => current with { UserNotes = AppendNote(current.UserNotes, request.Note), UserTouchedAtUtc = now },
            OpportunityAction.DeclineEdition => current with
            {
                UserStatus = OpportunityStatus.NotPursuing, PlacementSource = PlacementSource.User, UserTouchedAtUtc = now,
                DeclineReason = RequireText(request.Note, "A reason is required to decline this edition."), RevisitYear = null, SnoozedUntilUtc = null,
            },
            OpportunityAction.DeferEdition => DeferEdition(current, request.TargetYear, now),
            OpportunityAction.CancelRevisit when current.RevisitYear.HasValue => current with { RevisitYear = null, UserTouchedAtUtc = now },
            OpportunityAction.CancelRevisit => throw new ArgumentException("This edition has no scheduled revisit."),
            OpportunityAction.RecordLead => current with
            {
                UserTouchedAtUtc = now,
                UserNotes = string.IsNullOrWhiteSpace(request.Note) ? current.UserNotes : AppendNote(current.UserNotes, request.Note),
            },
            _ => current,
        };
        if (request.Action is OpportunityAction.SetStatus or OpportunityAction.Submitted or OpportunityAction.Drop or OpportunityAction.Restore or OpportunityAction.FollowPipeline)
            updated = updated with { RevisitYear = null, DeclineReason = null };
        if (current.FirstOwnerDeclinedAtUtc is null &&
            (request.Action is OpportunityAction.DeclineEdition or OpportunityAction.DeferEdition or OpportunityAction.Drop ||
             request.Action == OpportunityAction.SetStatus && request.Status == OpportunityStatus.NotPursuing))
            updated = updated with { FirstOwnerDeclinedAtUtc = now };
        if (request.RepeatTalkOverride is { } repeat)
            updated = updated with { RepeatTalkOverride = repeat, ScoringInputRevision = updated.ScoringInputRevision + 1 };
        if (request.Action is OpportunityAction.Feedback or OpportunityAction.RetireFeedback || request.ReasonCode is not null)
            updated = updated with { ScoringInputRevision = updated.ScoringInputRevision + 1 };
        if (current.Event.Route == EngagementRoute.SponsorOnly && current.UserNotes != updated.UserNotes &&
            SponsorshipApproval.IsApproved(current.UserNotes) != SponsorshipApproval.IsApproved(updated.UserNotes))
            updated = updated with { ScoringInputRevision = updated.ScoringInputRevision + 1 };
        return updated with { LastSeenDecisionId = current.LatestDecisionId };
    }

    private static OpportunityRecord ApplyOwnerPlan(OpportunityRecord current, OpportunityActionRequest request, DateTimeOffset now)
    {
        if (request.OwnerPriority is <= 0 || (request.ClearOwnerPriority && request.OwnerPriority.HasValue))
            throw new ArgumentException("Set a positive owner priority (1 is highest) or clear the priority.");
        if (request.OwnerPriority is null && !request.ClearOwnerPriority && request.ProposedTalkAngle is null && request.OwnerNextAction is null)
            throw new ArgumentException("Choose at least one owner planning field to update.");
        if (request.ProposedTalkAngle?.Length > 2000 || request.OwnerNextAction?.Length > 2000)
            throw new ArgumentException("Talk angle and next action must each be at most 2000 characters.");
        return current with
        {
            OwnerPriority = request.ClearOwnerPriority ? null : request.OwnerPriority ?? current.OwnerPriority,
            ProposedTalkAngle = UpdateText(current.ProposedTalkAngle, request.ProposedTalkAngle),
            OwnerNextAction = UpdateText(current.OwnerNextAction, request.OwnerNextAction),
            UserNotes = string.IsNullOrWhiteSpace(request.Note) ? current.UserNotes : AppendNote(current.UserNotes, request.Note),
            UserTouchedAtUtc = now,
        };
    }

    private static string? UpdateText(string? previous, string? update)
        => update is null ? previous : string.IsNullOrWhiteSpace(update) ? null : update.Trim();

    private static string RequireText(string? value, string message)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException(message) : value.Trim();

    private static string AppendNote(string? previous, string? addition)
    {
        var text = RequireText(addition, "Enter the note to append.");
        var result = string.IsNullOrEmpty(previous) ? text : previous + "\n" + text;
        return result.Length <= 8000 ? result : throw new ArgumentException("Appending this note would exceed the 8000 character notes limit.");
    }

    private static OpportunityRecord DeferEdition(OpportunityRecord current, int? targetYear, DateTimeOffset now)
    {
        if (targetYear is null or < 1 or > 9999 || (EditionResolver.EditionYear(current.Event) is { } year && targetYear <= year))
            throw new ArgumentException("Choose a target year after the current edition.");
        return current with
        {
            UserStatus = OpportunityStatus.NotPursuing, PlacementSource = PlacementSource.User, UserTouchedAtUtc = now,
            DeclineReason = null, SnoozedUntilUtc = null, RevisitYear = targetYear,
        };
    }

    private static int Rank(OpportunityStatus status) => status switch
    {
        OpportunityStatus.New or OpportunityStatus.NotPursuing => 0,
        OpportunityStatus.Monitor => 1, OpportunityStatus.Outreach => 2,
        OpportunityStatus.SubmitNow => 3, OpportunityStatus.Drafting => 4,
        OpportunityStatus.Submitted => 5, OpportunityStatus.Accepted => 6, OpportunityStatus.Delivered => 7,
        _ => -1,
    };
}
