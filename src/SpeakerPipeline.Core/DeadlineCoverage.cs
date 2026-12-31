using System.Globalization;

namespace SpeakerPipeline.Core;

/// <summary>Point-in-time board metrics shared by the run reporter and read-only CLI.</summary>
public sealed record DeadlineCoverage(int Due, int MissingDecision, int BeforeNextRun, int NeverScored, int MissingEvidence)
{
    public const string DueKey = "due within 14 days";
    public const string DecisionKey = "missing current decision within 14 days";
    public const string RiskKey = "unscored before next run";
    public const string NeverKey = "never scored";
    public const string EvidenceKey = "missing fresh evidence within 14 days";

    public static bool IsEligible(OpportunityRecord record) => !record.DoNotResurface
        && record.RecordedSubmissionStatus is not (SubmissionStatus.Submitted or SubmissionStatus.InReview or SubmissionStatus.Accepted)
        && record.Status is OpportunityStatus.New or OpportunityStatus.Monitor or OpportunityStatus.Outreach
            or OpportunityStatus.SubmitNow or OpportunityStatus.Drafting;

    public static bool CanReconsider(OpportunityRecord record) => !record.DoNotResurface && record.UserStatus is null
        && record.RecordedSubmissionStatus is null && record.SystemVerdict is Recommendation.Pass or Recommendation.Skip;

    public static bool IsCurrent(OpportunityRecord record) =>
        record.LatestDecision?.InputRevision == record.ScoringInputRevision.ToString(CultureInfo.InvariantCulture);

    public static bool FreshEvidence(EventRecord ev, DateTimeOffset now) =>
        ev.CfpEvidence is { IsOrganizerSource: true, Conflict: null } evidence &&
        evidence.CheckedAtUtc <= now && now - evidence.CheckedAtUtc <= CfpAvailability.MaxEvidenceAge;

    public static DateTimeOffset NextRun(DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.UtcDateTime.Date.AddHours(6), TimeSpan.Zero);
        return today > now ? today : today.AddDays(1);
    }

    // A date-only listing has no closing instant. Keep it in triage until the last
    // possible local day ends. This does not establish that the call is open.
    public static bool HasExpired(EventRecord ev, DateTimeOffset now) =>
        ev.CfpDeadline is { } cutoff && (ev.CfpEvidence is { DeadlinePrecision: CfpDeadlinePrecision.DateOnly } evidence &&
            evidence.Deadline == cutoff ? cutoff.Date < now.ToOffset(TimeSpan.FromHours(-12)).Date : cutoff <= now);

    public static bool IsPast(EventRecord ev, DateTimeOffset now) =>
        !ev.IsStanding && (ev.CfpStatus == CfpStatus.Closed || HasExpired(ev, now)) ||
        (ev.EventDateEnd ?? ev.EventDateStart)?.Date < now.UtcDateTime.Date;

    public static DeadlineCoverage Measure(IEnumerable<OpportunityRecord> records, DateTimeOffset now)
    {
        var next = NextRun(now);
        int due = 0, missing = 0, atRisk = 0, never = 0, evidence = 0;
        foreach (var record in records)
        {
            if (!IsEligible(record) || IsPast(record.Event, now)) continue;
            if (record.LatestDecision is null) never++;
            if (record.Event.IsStanding || record.Event.CfpDeadline is not { } deadline || deadline > now.AddDays(14)) continue;
            due++;
            if (!FreshEvidence(record.Event, now)) evidence++;
            if (IsCurrent(record)) continue;
            missing++;
            if (deadline <= next) atRisk++;
        }
        return new(due, missing, atRisk, never, evidence);
    }

    public Dictionary<string, long> Metrics() => new()
    {
        [DueKey] = Due, [DecisionKey] = MissingDecision, [RiskKey] = BeforeNextRun,
        [NeverKey] = NeverScored, [EvidenceKey] = MissingEvidence,
    };

    public static bool IsSnapshot(string key) => key is DueKey or DecisionKey or RiskKey or NeverKey or EvidenceKey;
}
