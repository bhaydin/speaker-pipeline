using System.Globalization;
using System.Text.RegularExpressions;

namespace SpeakerPipeline.Core;

public sealed record EditionCandidate(string Name, DateTimeOffset? StartDate = null, string? Location = null,
    string? EventUrl = null, string? CfpUrl = null, string? SourceUrl = null);

public enum EditionMatchKind { New, Matched, NeedsReview }

public sealed record EditionResolution(EditionMatchKind Kind, string? Slug, IReadOnlyList<EventRecord> Candidates);

/// <summary>Resolve an edition before selecting a storage key. Existing keys are never renamed.</summary>
public static partial class EditionResolver
{
    public static EditionResolution Resolve(EditionCandidate candidate, IEnumerable<EventRecord> inventory)
    {
        var records = inventory.ToArray();
        var key = NameKey(candidate.Name);
        var (year, consistent) = FindYear(candidate.Name, candidate.StartDate);
        var urls = Keys([candidate.CfpUrl, candidate.EventUrl, candidate.SourceUrl]);
        var possible = new List<EventRecord>();
        var confirmed = new List<EventRecord>();
        foreach (var record in records)
        {
            var seriesMatches = SameSeriesName(candidate.Name, record);
            var sharedPage = urls.Overlaps(Keys(Urls(record)));
            if (!seriesMatches && !sharedPage) continue;
            var (otherYear, otherConsistent) = FindYear(record.Name, record.EventDateStart);
            if (consistent && otherConsistent && year.HasValue && otherYear.HasValue && year != otherYear) continue;
            possible.Add(record);
            if (!consistent || !otherConsistent || year is null || year != otherYear) continue;
            if (candidate.StartDate.HasValue && record.EventDateStart.HasValue
                && candidate.StartDate.Value.Date != record.EventDateStart.Value.Date) continue;
            if (!string.IsNullOrWhiteSpace(candidate.Location) && !string.IsNullOrWhiteSpace(record.Location)
                && NameKey(candidate.Location) != NameKey(record.Location)) continue;

            // A shared organizer homepage alone cannot identify two differently named entries as aliases.
            var editionPage = urls.Intersect(Keys(Urls(record))).Any(url =>
            {
                var path = new Uri(url).PathAndQuery.Trim('/');
                return path.Length > 0 && ((candidate.StartDate.HasValue && record.EventDateStart.HasValue) ||
                    Years().Matches(path).Any(m => m.Value == year.Value.ToString(CultureInfo.InvariantCulture)));
            });
            if (seriesMatches || editionPage)
                confirmed.Add(record);
        }

        if (confirmed.Count == 1 && possible.Count == 1)
            return new(EditionMatchKind.Matched, confirmed[0].Slug, confirmed);
        if (possible.Count > 0 || !consistent || string.IsNullOrEmpty(key))
            return new(EditionMatchKind.NeedsReview, null, possible.OrderBy(e => e.Slug, StringComparer.Ordinal).ToArray());

        var slug = year.HasValue && !Years().IsMatch(candidate.Name)
            ? $"{key}-{year.Value.ToString(CultureInfo.InvariantCulture)}" : key;
        var collision = records.Where(e => string.Equals(e.Slug, slug, StringComparison.OrdinalIgnoreCase)).ToArray();
        return collision.Length > 0
            ? new(EditionMatchKind.NeedsReview, null, collision)
            : new(EditionMatchKind.New, slug, []);
    }

    public static int? EditionYear(EventRecord record)
    {
        var (year, consistent) = FindYear(record.Name, record.EventDateStart);
        return consistent ? year : null;
    }

    public static bool SameSeries(EventRecord first, EventRecord second) =>
        Names(first).Any(name => SameSeriesName(name, second));

    /// <summary>Shared indices for candidate creates. A reservation collision still requires full edition resolution.</summary>
    public static IEnumerable<string> CreateIdentityKeys(EventRecord candidate, string inputUrl)
    {
        yield return "slug:" + candidate.Slug.ToLowerInvariant();
        var year = EditionYear(candidate)?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        foreach (var name in Names(candidate)) yield return $"name:{year}:{NameKey(Years().Replace(name, ""))}";
        foreach (var page in Keys(Urls(candidate).Append(inputUrl)))
        {
            if (new Uri(page).PathAndQuery.Trim('/').Length > 0) yield return $"page:{year}:{page}";
            else if (candidate.EventDateStart is { } date) yield return $"home:{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}:{page}";
        }
    }

    private static IEnumerable<string> Names(EventRecord record) => (record.EditionNameAliases ?? []).Prepend(record.Name);

    private static bool SameSeriesName(string name, EventRecord record)
    {
        var key = NameKey(Years().Replace(name, ""));
        return key.Length > 0 && Names(record).Any(alias => NameKey(Years().Replace(alias, "")) == key);
    }

    private static (int? Year, bool Consistent) FindYear(string name, DateTimeOffset? start)
    {
        var years = Years().Matches(name).Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).Distinct().ToList();
        if (start.HasValue && !years.Contains(start.Value.Year)) years.Add(start.Value.Year);
        return years.Count switch { 0 => (null, true), 1 => (years[0], true), _ => (null, false) };
    }

    private static IEnumerable<string?> Urls(EventRecord record) => (record.EditionSourceUrls ?? []).Concat([record.CfpUrl, record.EventUrl]);
    private static HashSet<string> Keys(IEnumerable<string?> urls) =>
        urls.Select(PageKey).OfType<string>().ToHashSet(StringComparer.Ordinal);

    public static string? PageKey(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo)) return null;
        // Query keys can identify distinct events on the same route. Only remove known tracking keys.
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Where(part =>
        {
            var name = part.Split('=', 2)[0];
            return !string.Equals(name, "utm", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, "fbclid", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, "gclid", StringComparison.OrdinalIgnoreCase);
        });
        var builder = new UriBuilder(uri) { Fragment = "", Query = string.Join("&", query), Path = uri.AbsolutePath.TrimEnd('/') };
        return builder.Uri.AbsoluteUri;
    }

    internal static string NameKey(string name) => string.IsNullOrWhiteSpace(name) ? "" :
        NonLetters().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');

    [GeneratedRegex(@"(?<!\d)(19\d{2}|20\d{2})(?!\d)")]
    private static partial Regex Years();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonLetters();
}
