using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Endpoints;

internal sealed record PlanningSearch(string? View, string? Text, OpportunityStatus? Status,
    int? Priority, string? Sort, int? Days, int Offset = 0, int Limit = 25)
{
    public object Execute(IReadOnlyList<OpportunityRecord> all, DateTimeOffset now)
    {
        var view = View ?? "backlog";
        if (view is not ("backlog" or "open" or "history" or "revisits") || Sort is not (null or "priority" or "deadline" or "status")
            || Days is < 1 or > 366 || Priority is < 1 || Offset < 0 || Limit is < 1 or > 100 || Status.HasValue && !Enum.IsDefined(Status.Value))
            throw new ArgumentException("Invalid search view, filter, sort order or page.");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var horizon = Days is { } days ? now.AddDays(days) : DateTimeOffset.MaxValue;
        IEnumerable<OpportunityRecord> filtered = all.Where(o =>
            (Status is null || o.Status == Status) && (Priority is null || o.OwnerPriority == Priority)
            && (string.IsNullOrWhiteSpace(Text) || new[] { o.Slug, o.Event.Name, o.Event.Location, o.ProposedTalkAngle, o.OwnerNextAction,
                    o.UserNotes, o.Event.Notes, o.Event.StatusDetail, o.Event.NextAction }
                .Any(s => s?.Contains(Text.Trim(), StringComparison.OrdinalIgnoreCase) == true)));
        if (view == "revisits")
        {
            var matches = filtered.Select(o => o.Slug).ToHashSet();
            var revisits = OpportunityRevisits.Find(all, now).Where(r => matches.Contains(r.Source.Slug) || r.Target != null && matches.Contains(r.Target.Slug)).ToArray();
            return new { total = revisits.Length, items = revisits.Skip(Offset).Take(Limit).Select(r => new { source = Summary(r.Source, zone, now), target = r.Target == null ? null : Summary(r.Target, zone, now), r.State }) };
        }
        if (view != "history" && Status is null)
            filtered = filtered.Where(o => !o.DoNotResurface && !o.IsSnoozed(now) &&
                (view == "backlog" && o.RevisitYear.HasValue || o.Status is not
                    (OpportunityStatus.NotPursuing or OpportunityStatus.Dropped or OpportunityStatus.Rejected or OpportunityStatus.Delivered)));
        if (view == "open")
        {
            filtered = filtered.Where(o => InCfpWindow(o.Event, now, horizon));
        }
        else if (Days is not null) filtered = filtered.Where(o => o.Event.CfpDeadline > now && o.Event.CfpDeadline <= horizon);
        var order = Sort ?? (view == "open" ? "deadline" : "priority");
        var classified = filtered.Select(o => (Row: o, Confirmed: CfpAvailability.IsConfirmedOpen(o.Event, now)));
        var rows = classified.OrderByDescending(x => view == "open" && x.Confirmed)
            .ThenBy(x => order == "status" ? x.Row.Status.ToString() : "", StringComparer.Ordinal)
            .ThenBy(x => order == "priority" ? x.Row.OwnerPriority ?? int.MaxValue : 0)
            .ThenBy(x => x.Row.Event.CfpDeadline ?? DateTimeOffset.MaxValue)
            .ThenBy(x => x.Row.Slug, StringComparer.Ordinal).ToArray();
        var page = rows.Skip(Offset).Take(Limit).Select(x => x.Row).ToArray();
        var deferredOnPage = page.Where(o => o.RevisitYear.HasValue).Select(o => o.Slug).ToHashSet(StringComparer.Ordinal);
        var followUps = view == "backlog" && deferredOnPage.Count > 0
            ? OpportunityRevisits.Find(all, now).Where(r => deferredOnPage.Contains(r.Source.Slug)).ToArray()
            : [];
        return new { total = rows.Length, confirmedOpen = rows.Count(x => x.Confirmed), timeZone = zone.Id,
            items = page.Select(o => Summary(o, zone, now)),
            followUps = followUps.Select(r => new { sourceSlug = r.Source.Slug, r.Source.RevisitYear, r.State,
                target = r.Target == null ? null : Summary(r.Target, zone, now) }) };
    }

    private static bool InCfpWindow(EventRecord ev, DateTimeOffset now, DateTimeOffset horizon)
    {
        if (ev.IsStanding) return false;
        if (ev.CfpStatus is CfpStatus.Closed or CfpStatus.NotYetOpen) return false;
        if ((ev.EventDateEnd ?? ev.EventDateStart) is { } end && end.Date < now.UtcDateTime.Date) return false;
        if (ev.CfpStatus == CfpStatus.RevalidateLive) return true;
        var cutoff = ev.CfpEvidence?.Deadline ?? ev.CfpDeadline;
        if (cutoff is null) return true;
        return ev.CfpEvidence?.DeadlinePrecision == CfpDeadlinePrecision.ZonedTime
            ? cutoff > now && cutoff <= horizon
            : cutoff.Value.Date >= now.UtcDateTime.Date && cutoff.Value.Date <= horizon.UtcDateTime.Date;
    }

    internal static object Summary(OpportunityRecord o, TimeZoneInfo zone, DateTimeOffset now)
    {
        var evidence = o.Event.CfpEvidence;
        var confirmed = CfpAvailability.IsConfirmedOpen(o.Event, now);
        return new { o.Slug, o.ETag, o.Event.Name, o.Event.Location, o.Event.EventDateStart, o.Event.EventDateEnd,
            editionYear = EditionResolver.EditionYear(o.Event),
            o.Status, o.UserStatus, o.SystemVerdict, o.OwnerPriority, o.ProposedTalkAngle, o.OwnerNextAction, o.RevisitYear,
            pipelineNextAction = o.Event.NextAction, o.Event.StatusDetail,
            o.Event.CfpStatus, confirmedOpen = confirmed, deadlinePrecision = evidence?.DeadlinePrecision ?? CfpDeadlinePrecision.Unknown,
            deadlineAsPublished = evidence?.DeadlineText, listedDeadline = o.Event.CfpDeadline,
            localDeadline = evidence is { DeadlinePrecision: CfpDeadlinePrecision.ZonedTime, Deadline: { } d } ? TimeZoneInfo.ConvertTime(d, zone).ToString("yyyy-MM-dd HH:mm zzz") : null,
            evidenceSource = evidence?.SourceUrl, lastChecked = evidence?.CheckedAtUtc, conflictingSource = evidence?.Conflict,
            seriesSchedule = evidence?.SeriesSchedule,
            o.Event.CfpUrl, o.Event.EventUrl, o.Event.Kind, o.Event.Route, o.Event.ReviewBy, o.Event.ReviewCadenceDays,
            o.Event.Audience, o.Event.DiscoverySource };
    }
}
