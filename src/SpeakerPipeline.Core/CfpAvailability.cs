namespace SpeakerPipeline.Core;

public enum CfpDeadlinePrecision { Unknown, DateOnly, ZonedTime, Rolling }

/// <summary>A series-wide call may list future meetings without offering a specific speaking slot.</summary>
public sealed record CfpSeriesSchedule(DateOnly? NextMeetingDate, bool DatesTentative);

public sealed record CfpConflictingSource(string SourceUrl, DateTimeOffset CheckedAtUtc, CfpStatus Status,
    DateTimeOffset? Deadline, CfpDeadlinePrecision DeadlinePrecision, string? DeadlineText);

/// <summary>A positive observation on an individual page. Deadlines keep their published precision.</summary>
public sealed record CfpEvidenceRecord(string SourceUrl, DateTimeOffset CheckedAtUtc, CfpStatus Status,
    DateTimeOffset? Deadline, CfpDeadlinePrecision DeadlinePrecision, string? DeadlineText, bool IsOrganizerSource)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CfpConflictingSource? Conflict { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CfpSeriesSchedule? SeriesSchedule { get; init; }
}

public static class CfpAvailability
{
    public static readonly TimeSpan MaxEvidenceAge = TimeSpan.FromDays(7);

    public static bool IsConfirmedOpen(EventRecord record, DateTimeOffset now)
    {
        if (record.IsStanding) return false;
        var evidence = record.CfpEvidence;
        if (record.CfpStatus != CfpStatus.Open || evidence is not { IsOrganizerSource: true, Status: CfpStatus.Open, Conflict: null }
            || evidence.CheckedAtUtc > now || now - evidence.CheckedAtUtc > MaxEvidenceAge) return false;
        if ((record.EventDateEnd ?? record.EventDateStart) is { } end && end.Date < now.UtcDateTime.Date) return false;
        // On a date-only deadline the closing time/zone is unknown; the cutoff day itself needs rechecking.
        if (evidence.Deadline is { } cutoff)
            return evidence.DeadlinePrecision == CfpDeadlinePrecision.ZonedTime ? cutoff > now : cutoff.Date > now.UtcDateTime.AddHours(14).Date;
        if (evidence.DeadlinePrecision != CfpDeadlinePrecision.Rolling && record.CfpDeadline <= now) return false;
        return true;
    }
}
