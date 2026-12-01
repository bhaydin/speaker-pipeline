namespace SpeakerPipeline.Core;

public enum RevisitState { Open, AwaitingEdition, AwaitingConfirmation, Closed, NeedsReview, AlreadyDecided }

public sealed record OpportunityRevisit(OpportunityRecord Source, OpportunityRecord? Target, RevisitState State);

public static class OpportunityRevisits
{
    // A revisit belongs to its source edition. Discovery can reveal the target later
    // without rewriting the original decision or assigning a date to an unannounced CFP.
    public static IReadOnlyList<OpportunityRevisit> Find(IReadOnlyList<OpportunityRecord> opportunities, DateTimeOffset now)
    {
        var result = new List<OpportunityRevisit>();
        foreach (var source in opportunities.Where(o => o.RevisitYear.HasValue))
        {
            var matches = opportunities.Where(o => o.Slug != source.Slug &&
                EditionResolver.EditionYear(o.Event) == source.RevisitYear &&
                EditionResolver.SameSeries(source.Event, o.Event)).Take(2).ToArray();
            if (matches.Length != 1)
            {
                result.Add(new(source, null, matches.Length == 0 ? RevisitState.AwaitingEdition : RevisitState.NeedsReview));
                continue;
            }
            var target = matches[0];
            var alreadyDecided = target.DoNotResurface || target.UserStatus is OpportunityStatus.NotPursuing or OpportunityStatus.Dropped or
                OpportunityStatus.Submitted or OpportunityStatus.Accepted or OpportunityStatus.Delivered or OpportunityStatus.Rejected ||
                target.RecordedSubmissionStatus.HasValue;
            var state = alreadyDecided ? RevisitState.AlreadyDecided : CfpAvailability.IsConfirmedOpen(target.Event, now) ? RevisitState.Open :
                target.Event.CfpStatus == CfpStatus.Closed ? RevisitState.Closed : RevisitState.AwaitingConfirmation;
            result.Add(new(source, target, state));
        }
        return result.OrderBy(r => r.State == RevisitState.Open ? 0 : 1)
            .ThenBy(r => r.Source.RevisitYear).ThenBy(r => r.Source.Event.Name, StringComparer.Ordinal).ToArray();
    }
}
