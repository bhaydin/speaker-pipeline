using System.Globalization;

namespace SpeakerPipeline.Core;

public sealed record CadenceMonth(string Month, int Committed, int Awaiting, IReadOnlyDictionary<string, int> Candidates)
{
    public bool Empty => Committed == 0;
}
public sealed record DeliveryMatch(string DeliveryId, string? EditionSlug, string[] Candidates)
{
    public bool NeedsReview => EditionSlug is null;
}
public sealed record SourceYield(string Source, string Kind, int Discovered, int Pursued, int Submitted, int Accepted, int Delivered);

/// <summary>Read-only joins against the published generation. Never promotes a planned delivery by date.</summary>
public sealed record SpeakingCadence(CadenceMonth[] Months, SourceYield[] Yield, DeliveryMatch[] Links, string? GenerationId)
{
    public static SpeakingCadence Build(IReadOnlyList<OpportunityRecord> board, CatalogSnapshot? catalog, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"));
        var start = new DateOnly(local.Year, local.Month, 1);
        var issues = (catalog?.Issues ?? []).Select(i => i.SourcePath).ToHashSet(StringComparer.Ordinal);
        var matches = (catalog?.Deliveries ?? []).Where(d => d.Status == "completed")
            .Select(d => (Delivery: d, Link: Match(d with
            {
                NeedsReview = d.NeedsReview || issues.Contains(d.DeliveryId) || issues.Contains(d.Source.Path),
            }, board))).ToArray();
        var links = matches.Select(m => m.Link).OrderBy(m => m.DeliveryId, StringComparer.Ordinal).ToArray();
        var delivered = links.Select(m => m.EditionSlug).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var deliveryMonths = matches.Where(m => !m.Link.NeedsReview && m.Delivery.DatePrecision is "day" or "month")
            .Select(m => (Slug: m.Link.EditionSlug!, Month: MonthOf(m.Delivery.Date!.Value))).Distinct()
            .GroupBy(m => m.Slug).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Month);
        static DateOnly MonthOf(DateTimeOffset date) => new(date.Year, date.Month, 1);
        static string Kind(OpportunityRecord o) => o.Event.Kind?.ToString() ?? o.Event.EventType.ToString();
        static string Source(OpportunityRecord o) => o.Event.DiscoverySource ?? o.Event.DiscoveryDirectory ?? o.Event.SourceSeenOn?.ToString() ?? "Unknown";
        bool Delivered(OpportunityRecord o) => o.Status == OpportunityStatus.Delivered || delivered.Contains(o.Slug);
        bool Accepted(OpportunityRecord o) => Delivered(o) || o.Status == OpportunityStatus.Accepted || o.RecordedSubmissionStatus == SubmissionStatus.Accepted;
        bool Submitted(OpportunityRecord o) => o.RecordedSubmissionStatus.HasValue ||
            o.Status is OpportunityStatus.Submitted or OpportunityStatus.Rejected;
        bool Pursued(OpportunityRecord o) => Submitted(o) || Accepted(o) || o.UserStatus is OpportunityStatus.Drafting or OpportunityStatus.Outreach;
        var outcomes = board.GroupBy(o => (Source: Source(o), Kind: Kind(o)))
            .OrderBy(g => g.Key.Source, StringComparer.Ordinal).ThenBy(g => g.Key.Kind, StringComparer.Ordinal)
            .Select(g => new SourceYield(g.Key.Source, g.Key.Kind, g.Count(), g.Count(Pursued), g.Count(Submitted),
                g.Count(Accepted), g.Count(Delivered))).ToArray();
        var months = Enumerable.Range(0, 6).Select(i =>
        {
            var month = start.AddMonths(i);
            var rows = board.Where(o => o.Event.EventDateStart is { } date
                ? MonthOf(date) == month : deliveryMonths.GetValueOrDefault(o.Slug) == month).ToArray();
            return new CadenceMonth(month.ToString("yyyy-MM", CultureInfo.InvariantCulture), rows.Count(Accepted),
                rows.Count(o => !Accepted(o) && (o.Status == OpportunityStatus.Submitted ||
                    o.RecordedSubmissionStatus is SubmissionStatus.Submitted or SubmissionStatus.InReview)),
                rows.Where(o => DeadlineCoverage.IsEligible(o) && !Delivered(o)).GroupBy(Kind).ToDictionary(g => g.Key, g => g.Count()));
        }).ToArray();
        return new(months, outcomes, links, catalog?.GenerationId);
    }

    private static DeliveryMatch Match(CatalogDelivery delivery, IReadOnlyList<OpportunityRecord> board)
    {
        var series = EditionResolver.NameKey(delivery.EventSeriesId ?? "");
        var candidates = board.Where(o =>
        {
            var ev = o.Event;
            var year = EditionResolver.EditionYear(ev);
            if (delivery.Date is { } date && year.HasValue && date.Year != year) return false;
            var namedYear = EditionResolver.EditionYear(ev with { Name = delivery.EventName, EventDateStart = null });
            if (namedYear.HasValue && delivery.Date is { } dated && dated.Year != namedYear) return false;
            var match = EditionResolver.SameSeries(ev, ev with { Name = delivery.EventName, EditionNameAliases = null })
                || series.Length > 0 && (series == EditionResolver.NameKey(ev.Name) || series == EditionResolver.NameKey(ev.Slug)
                    || EditionResolver.SameSeries(ev, ev with { Name = delivery.EventSeriesId!, EditionNameAliases = null }));
            if (!match) return false;
            if (delivery.DatePrecision == "month" && delivery.Date is { } month && ev.EventDateStart is { } start)
            {
                var end = ev.EventDateEnd ?? start;
                return (start.Year, start.Month).CompareTo((month.Year, month.Month)) <= 0 &&
                    (end.Year, end.Month).CompareTo((month.Year, month.Month)) >= 0;
            }
            return delivery.DatePrecision != "day" || delivery.Date is null || ev.EventDateStart is null ||
                delivery.Date.Value.Date >= ev.EventDateStart.Value.Date && delivery.Date.Value.Date <= (ev.EventDateEnd ?? ev.EventDateStart).Value.Date;
        }).ToArray();
        var confirmed = !delivery.NeedsReview && delivery.Date.HasValue && delivery.DatePrecision != "unknown"
            && candidates.Length == 1 && EditionResolver.EditionYear(candidates[0].Event) == delivery.Date.Value.Year;
        return new(delivery.DeliveryId, confirmed ? candidates[0].Slug : null, candidates.Select(o => o.Slug).Order().ToArray());
    }
}
