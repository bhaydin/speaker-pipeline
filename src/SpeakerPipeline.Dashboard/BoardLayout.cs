using SpeakerPipeline.Core;

namespace SpeakerPipeline.Dashboard;

public enum BoardView { ActiveWork, Backlog, FollowUp, Review, Inactive }

public static class BoardLayout
{
    private static readonly TimeZoneInfo Central = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
    private static readonly IReadOnlyList<OpportunityStatus> ActiveWork =
        [OpportunityStatus.SubmitNow, OpportunityStatus.Drafting, OpportunityStatus.Outreach];
    private static readonly IReadOnlyList<OpportunityStatus> Backlog = [OpportunityStatus.New, OpportunityStatus.Monitor];
    private static readonly IReadOnlyList<OpportunityStatus> FollowUp = [OpportunityStatus.Accepted, OpportunityStatus.Submitted];
    private static readonly IReadOnlyList<OpportunityStatus> Review = [OpportunityStatus.Review];
    private static readonly IReadOnlyList<OpportunityStatus> Inactive =
        [OpportunityStatus.NotPursuing, OpportunityStatus.Delivered, OpportunityStatus.Rejected, OpportunityStatus.Dropped];
    private static readonly IReadOnlyList<OpportunityStatus> PrimaryStatuses = [.. ActiveWork, .. Backlog, .. FollowUp];

    // Review contains quarantined discoveries. It is visible but isn't a manual move destination.
    public static IReadOnlyList<OpportunityStatus> MoveDestinations { get; } = [.. PrimaryStatuses, .. Inactive];

    public static IReadOnlyList<OpportunityStatus> Columns(BoardView view) => view switch
    {
        BoardView.ActiveWork => ActiveWork,
        BoardView.Backlog => Backlog,
        BoardView.FollowUp => FollowUp,
        BoardView.Review => Review,
        BoardView.Inactive => Inactive,
        _ => throw new ArgumentOutOfRangeException(nameof(view)),
    };

    public static string Label(BoardView view) => view switch
    {
        BoardView.ActiveWork => "Active work",
        BoardView.FollowUp => "Follow-up",
        BoardView.Review => "Review inbox",
        _ => view.ToString(),
    };

    public static string Label(OpportunityStatus status) => status switch
    {
        OpportunityStatus.SubmitNow => "Submit now",
        OpportunityStatus.NotPursuing => "Not pursuing",
        OpportunityStatus.Review => "Review inbox",
        _ => status.ToString(),
    };

    public static OpportunityStatus InitialColumn(IEnumerable<OpportunityRecord> items, BoardView view, string rankFilter = "")
    {
        var columns = Columns(view);
        var populated = items.Where(item => MatchesRank(item, rankFilter)).Select(item => item.Status).ToHashSet();
        return columns.FirstOrDefault(populated.Contains, columns[0]);
    }

    public static IReadOnlyList<OpportunityRecord> Lane(IEnumerable<OpportunityRecord> items, OpportunityStatus status,
        string rankFilter = "", string sort = "deadline") =>
        FilterAndSort(items.Where(item => item.Status == status), rankFilter, sort);

    public static IReadOnlyList<OpportunityRecord> Search(IEnumerable<OpportunityRecord> items, BoardView view, string query,
        string rankFilter = "", string sort = "deadline")
    {
        var scope = view is BoardView.Review or BoardView.Inactive ? Columns(view) : PrimaryStatuses;
        var term = query.Trim();
        return FilterAndSort(items.Where(item => scope.Contains(item.Status) &&
            (term.Length == 0 || SearchText(item).Contains(term, StringComparison.OrdinalIgnoreCase))), rankFilter, sort);
    }

    private static string SearchText(OpportunityRecord item) => string.Join(" ", item.Event.Name, item.Event.Location,
        string.Join(" ", item.Event.FocusFit), item.ProposedTalkAngle, item.OwnerNextAction, item.UserNotes);

    private static bool MatchesRank(OpportunityRecord item, string rankFilter) =>
        rankFilter.Length == 0 || rankFilter == (item.OwnerPriority?.ToString() ?? "unranked");

    private static IReadOnlyList<OpportunityRecord> FilterAndSort(IEnumerable<OpportunityRecord> items, string rankFilter, string sort) =>
        items.Where(item => MatchesRank(item, rankFilter))
            .OrderBy(item => sort == "priority" ? item.OwnerPriority ?? int.MaxValue : 0)
            .ThenBy(item => item.Event.CfpDeadline ?? DateTimeOffset.MaxValue)
            .ThenBy(item => item.Event.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Slug, StringComparer.Ordinal)
            .ToArray();

    public static bool IsClosingSoon(OpportunityRecord item, DateTimeOffset now)
    {
        if (item.DoNotResurface || !(ActiveWork.Contains(item.Status) || Backlog.Contains(item.Status)) ||
            !CfpAvailability.IsConfirmedOpen(item.Event, now) || item.Event.CfpEvidence is not { Deadline: { } cutoff } evidence)
            return false;

        var horizon = now.AddDays(14);
        return evidence.DeadlinePrecision switch
        {
            CfpDeadlinePrecision.ZonedTime => cutoff <= horizon,
            CfpDeadlinePrecision.DateOnly => cutoff.Date <= horizon.UtcDateTime.Date,
            _ => false,
        };
    }

    public static IReadOnlyList<OpportunityRecord> ClosingSoon(IEnumerable<OpportunityRecord> items, DateTimeOffset now) =>
        items.Where(item => IsClosingSoon(item, now))
            .OrderBy(item => DisplayedDeadlineDay(item.Event.CfpEvidence!))
            .ThenBy(item => item.Event.CfpEvidence!.DeadlinePrecision == CfpDeadlinePrecision.ZonedTime ? item.Event.CfpEvidence.Deadline : null)
            .ThenBy(item => item.Event.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Slug, StringComparer.Ordinal)
            .ToArray();

    private static DateTime DisplayedDeadlineDay(CfpEvidenceRecord evidence)
    {
        var deadline = evidence.Deadline!.Value;
        return evidence.DeadlinePrecision == CfpDeadlinePrecision.DateOnly ? deadline.Date : TimeZoneInfo.ConvertTime(deadline, Central).Date;
    }
}
