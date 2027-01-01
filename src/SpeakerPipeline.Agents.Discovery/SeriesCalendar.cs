using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

public sealed class TrackedSeries
{
    public string Key { get; set; } = "";
    public string? PriorSlug { get; set; }
    public string? OrganizerUrl { get; set; }
    public string? CfpUrlPattern { get; set; }
    public List<PriorCall> Calls { get; set; } = [];
}

public sealed class PriorCall
{
    public int EditionYear { get; set; }
    public DateTimeOffset OpenedUtc { get; set; }
    public DateTimeOffset ClosedUtc { get; set; }
}

internal sealed partial record SeriesForecast(string Id, EventRecord Prior, int Year, DateTimeOffset Opens,
    DateTimeOffset Closes, string? OrganizerUrl, string? PlatformUrl)
{
    public bool Recorded(IEnumerable<EventRecord> records) => records.Any(row =>
        EditionResolver.EditionYear(row) == Year && EditionResolver.SameSeries(Prior, row));

    public bool InWindow(DateTimeOffset now) =>
        now >= Opens.AddDays(-30) && (now <= Closes || now <= Opens.AddDays(14));

    public IEnumerable<string> Pages() =>
        new[] { PlatformUrl, OrganizerUrl }.OfType<string>().Distinct(StringComparer.Ordinal);

    public bool HasUnambiguousCall(string content, CfpEvidenceRecord evidence)
    {
        // Extraction flattens page sections. A title from a teaser and a quote from an
        // archive cannot be attributed to the same edition just because both are present.
        var target = Year.ToString(CultureInfo.InvariantCulture);
        var quote = evidence.DeadlineText;
        var cutoff = evidence.Deadline;
        // Site history, sponsor credits and legal footers can contain unrelated years.
        // Check titles and call language even outside the extracted quote.
        content = HistoricalCredits().Replace(content, " ");
        var series = EditionToken().Replace(Prior.Name, "").Trim();
        foreach (var section in content.Split(['.', '!', '?', '\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var start = string.IsNullOrEmpty(quote) ? -1 : section.IndexOf(quote, StringComparison.OrdinalIgnoreCase);
            if (start < 0 && section.Length > 4 && !EditionOrCall().IsMatch(section) &&
                (series.Length == 0 || !section.Contains(series, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (Match year in EditionToken().Matches(section))
            {
                if (year.Value == target) continue;
                // Calls for early-year events can close the year before the event itself.
                if (cutoff is null || cutoff.Value.Year != Year - 1 || start < 0 ||
                    year.Value != cutoff.Value.Year.ToString(CultureInfo.InvariantCulture) ||
                    year.Index < start || year.Index >= start + quote!.Length) return false;
            }
        }
        return true;
    }

    [GeneratedRegex(@"(?<!\d)(?:19|20)\d{2}(?!\d)")]
    private static partial Regex EditionToken();

    [GeneratedRegex(@"(?:\bcopyright|©|\(c\)|\b(?:founded|established)(?:\s+in)?|\b(?:partners?|sponsors?)\s+since)\s*\d{4}(?:\s*[-–—]\s*\d{4})?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HistoricalCredits();

    [GeneratedRegex(@"\b(?:archiv(?:e[ds]?|ing)|editions?|conference|summit|forum|program(?:me)?s?|cfps?|calls?|proposals?|submissions?|speakers?|deadlines?|submit|apply|applications?|closes?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditionOrCall();

    public bool IdentifiedOnPage(ExtractedEvent extracted, string content)
    {
        if (!content.Contains(extracted.EventName, StringComparison.OrdinalIgnoreCase)) return false;
        if (extracted.EventName.Contains(Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) return true;
        // A footer can carry the current year even on an expired call. For a yearless title,
        // require the published event date itself before trusting an extracted start year.
        if (extracted.EventStartDate is not { } date || date.Year != Year) return false;
        string[] formats = ["yyyy-MM-dd", "MMMM d, yyyy", "MMM d, yyyy", "d MMMM yyyy", "d MMM yyyy"];
        return formats.Any(format => content.Contains(date.ToString(format, CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase));
    }

    public static MissingSeriesAlert[] Missing(IEnumerable<SeriesForecast> forecasts,
        IEnumerable<EventRecord> rows, DateTimeOffset now) =>
        forecasts.Where(f => now >= f.Opens.AddDays(14) && !f.Recorded(rows))
            .Select(f => new MissingSeriesAlert(f.Id, f.Prior.Name, f.Year)).ToArray();
}

/// <summary>Forecasts only schedule reads. Neither a previous call nor a delivery proves that a call opened.</summary>
internal static partial class SeriesCalendar
{
    public static IReadOnlyList<SeriesForecast> Build(IReadOnlyList<OpportunityRecord> board,
        IEnumerable<CatalogDelivery> deliveries, IReadOnlyList<TrackedSeries> settings, DateTimeOffset now)
    {
        var events = board.Select(o => o.Event).ToArray();
        var forecasts = new Dictionary<string, SeriesForecast>(StringComparer.Ordinal);
        var catalog = deliveries.Where(d => !d.NeedsReview && !string.IsNullOrWhiteSpace(d.EventSeriesId))
            .OrderByDescending(d => d.Date).DistinctBy(d => d.EventSeriesId).ToArray();

        foreach (var item in board.OrderByDescending(o => EditionResolver.EditionYear(o.Event)))
        {
            var row = item.Event;
            if (row.IsStanding || item.DoNotResurface || item.IsSnoozed(now) || row.CfpEvidence?.SeriesSchedule is not null ||
                EditionResolver.EditionYear(row) is not { } previousYear) continue;
            var delivery = catalog.FirstOrDefault(d => d.EventSeriesId == row.Slug ||
                EditionResolver.SameSeries(row, row with { Name = d.EventName, EditionNameAliases = null }));
            var configured = settings.FirstOrDefault(s => s.PriorSlug == row.Slug ||
                !string.IsNullOrWhiteSpace(s.Key) && s.Key == delivery?.EventSeriesId);
            if (item.RevisitYear is null && item.OwnerPriority is null && !DeadlineCoverage.IsEligible(item)
                && delivery is null && configured is null) continue;
            Add(row, previousYear, item.RevisitYear, configured, delivery);
        }

        // A catalog-only delivery needs a reviewed call history. Never infer a call date from the event date.
        foreach (var delivery in catalog)
        {
            var configured = settings.FirstOrDefault(s => s.Key == delivery.EventSeriesId);
            if (configured is null || delivery.Date is not { } date) continue;
            var prior = new EventRecord { Name = delivery.EventName, Slug = delivery.EventSeriesId!,
                EventDateStart = date, EventUrl = delivery.EventUrl, EventType = EventType.Conference,
                Category = EventCategory.Delivered, Priority = Priority.NA };
            if (events.Any(e => EditionResolver.SameSeries(prior, e))) continue;
            if (EditionResolver.EditionYear(prior) is { } year) Add(prior, year, null, configured, delivery);
        }
        return forecasts.Values.OrderBy(f => f.Id, StringComparer.Ordinal).ToArray();

        void Add(EventRecord row, int previousYear, int? revisitYear, TrackedSeries? configured, CatalogDelivery? delivery)
        {
            var year = revisitYear ?? Math.Max(previousYear + 1, now.Year);
            if (year < now.Year || year <= previousYear || year > 2099) return;
            var call = configured?.Calls.Where(c => c.EditionYear > 1900 && c.EditionYear <= previousYear &&
                    c.OpenedUtc.Year > 1900 && c.OpenedUtc <= c.ClosedUtc && c.ClosedUtc.Year <= c.EditionYear)
                .MaxBy(c => c.EditionYear);
            var offset = year - (call?.EditionYear ?? previousYear);
            var close = call?.ClosedUtc ?? row.CfpDeadline;
            if (close is not { Year: >= 1900 and <= 2099 } cutoff) return;
            // With only a known closing date, estimate a 30-day call window for scheduling.
            var closing = cutoff.AddYears(offset);
            var opening = call?.OpenedUtc.AddYears(offset) ?? closing.AddDays(-30);
            var key = !string.IsNullOrWhiteSpace(configured?.Key) ? configured.Key : delivery?.EventSeriesId ?? row.Slug;
            var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{key}:{year}")));
            var organizer = EditionResolver.PageKey(configured?.OrganizerUrl ?? row.EventUrl ?? delivery?.EventUrl);
            var platform = PlatformPage(configured?.CfpUrlPattern, row.CfpUrl, previousYear, year);
            var forecast = new SeriesForecast(id, row, year, opening, closing, organizer, platform);
            if ((platform is not null || organizer is not null) && !forecast.Recorded(events) &&
                !forecasts.Values.Any(other => other.Year == year && EditionResolver.SameSeries(other.Prior, row)))
                forecasts.TryAdd(id, forecast);
        }
    }

    private static string? PlatformPage(string? pattern, string? previous, int previousYear, int year)
    {
        var target = year.ToString(CultureInfo.InvariantCulture);
        if (pattern is not null)
        {
            if (pattern.Split("{year}", StringSplitOptions.None).Length != 2 ||
                !Uri.TryCreate(pattern, UriKind.Absolute, out var template) ||
                !Uri.UnescapeDataString(template.AbsolutePath).Contains("{year}", StringComparison.Ordinal)) return null;
            return EditionResolver.PageKey(pattern.Replace("{year}", target, StringComparison.Ordinal));
        }
        if (!Uri.TryCreate(previous, UriKind.Absolute, out var url) || url.Query.Length > 0) return null;
        var years = PathYear().Matches(url.AbsolutePath);
        if (years.Count != 1 || years[0].Value != previousYear.ToString(CultureInfo.InvariantCulture)) return null;
        var next = new UriBuilder(url) { Path = PathYear().Replace(url.AbsolutePath, target) };
        return EditionResolver.PageKey(next.Uri.AbsoluteUri);
    }

    [GeneratedRegex(@"(?<!\d)(19|20)\d{2}(?!\d)")]
    private static partial Regex PathYear();
}
