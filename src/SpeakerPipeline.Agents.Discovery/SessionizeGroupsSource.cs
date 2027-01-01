using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Samples public meetup listings and sends only linked organizer CFP pages to extraction.</summary>
public sealed partial class SessionizeGroupsSource(HttpClient http, IOptions<SessionizeGroupsOptions> options,
    IOptions<DiscoveryOptions> discovery, TimeProvider clock, DiscoveryDiagnostics diagnostics) : ISourceAdapter
{
    public const string DirectoryUrl = "https://sessionize.com/user-groups/";
    private const int PagesPerRun = 2;
    private const int MaxDetails = 6;
    private const string Source = "sessionize-groups";
    private static readonly Uri Home = new(DirectoryUrl);

    public async Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
    {
        var limit = Math.Clamp(discovery.Value.MaxTargetsPerRun, 0, MaxDetails);
        if (!options.Value.Enabled || limit == 0) return [];

        var first = await Fetch(Home, ct);
        if (first is null) return [];
        var pageCount = PageCount(first);
        if (pageCount == 0 || !Title().IsMatch(first))
        {
            diagnostics.Add(Source, "invalid_directory");
            return [];
        }

        diagnostics.CountSuccessfulRead(Source);
        var day = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).DayNumber;
        var pages = Math.Min(pageCount, PagesPerRun);
        var sweep = (long)day * pages / pageCount;
        var groups = new List<List<Group>>();
        for (var i = 0; i < pages; i++)
        {
            var number = (int)(((long)day * pages + i) % pageCount);
            var listing = number == 0 ? Home : new Uri(Home, "?page=" + number.ToString(CultureInfo.InvariantCulture));
            var html = number == 0 ? first : await Fetch(listing, ct);
            if (html is null) continue;
            if (!Title().IsMatch(html))
            {
                diagnostics.Add(Source, "invalid_directory");
                continue;
            }
            if (number != 0) diagnostics.CountSuccessfulRead(Source);
            groups.Add(Rank(html, listing, sweep));
        }

        // Take turns between the selected directory pages so a large page cannot starve the next one.
        var selected = new List<Group>();
        var seen = discovery.Value.Watchlist.Select(w => EditionResolver.PageKey(w.Url)).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var longest = groups.Count == 0 ? 0 : groups.Max(g => g.Count);
        for (var i = 0; i < longest; i++)
            foreach (var group in groups.Where(g => i < g.Count).Select(g => g[i]))
                if (seen.Add(EditionResolver.PageKey(group.Url.AbsoluteUri)!)) selected.Add(group);
        if (selected.Count > limit) diagnostics.BudgetSkipped(Source, selected.Count - limit);
        var result = new List<DiscoveryCandidate>();
        foreach (var group in selected.Take(limit))
        {
            var html = await Fetch(group.Url, ct);
            if (html is null) continue;
            diagnostics.CountSuccessfulRead(Source);
            var page = new SourcePage(group.Url.AbsoluteUri, SourceSeenOn.Sessionize, WatchlistSource.Normalize(html));
            result.Add(DiscoveryCandidate.ForPage(page) with { ListingUrl = group.Listing.AbsoluteUri, GroupName = group.Name });
        }
        return result;
    }

    private async Task<string?> Fetch(Uri uri, CancellationToken ct)
    {
        try
        {
            diagnostics.CountReadAttempt(Source);
            var (_, html) = await PublicEventPage.FetchAsync(http, uri, ct,
                target => target.Scheme == Uri.UriSchemeHttps && target.IsDefaultPort && target.UserInfo.Length == 0 &&
                    target.IdnHost == Home.IdnHost && target.Query == uri.Query &&
                    string.Equals(target.AbsolutePath.TrimEnd('/'), uri.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            return html;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            var code = ex is HttpRequestException { StatusCode: { } status } ? $"http_{(int)status}" : "fetch_failed";
            diagnostics.Add(Source, code);
            return null;
        }
    }

    private static int PageCount(string html)
    {
        var summary = Range().Match(WebUtility.HtmlDecode(html));
        if (!summary.Success)
            return Title().IsMatch(html) && !html.Contains("?page=", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (!int.TryParse(summary.Groups["size"].Value, out var size) || size <= 0 ||
            !int.TryParse(summary.Groups["total"].Value, out var total) || total < size) return 0;
        return (total - 1) / size + 1;
    }

    private static List<Group> Rank(string html, Uri listing, long sweep)
    {
        var result = new List<Group>();
        var titles = Title().Matches(html);
        for (var i = 0; i < titles.Count; i++)
        {
            var title = titles[i];
            var href = WebUtility.HtmlDecode(title.Groups["href"].Value);
            if (!Slug().IsMatch(href) || ReservedPaths.Contains(href.Trim('/'))) continue;
            var url = new Uri(Home, href);
            var end = i + 1 < titles.Count ? titles[i + 1].Index : html.Length;
            var card = html[(title.Index + title.Length)..end];
            var status = StatusLink().Matches(card).FirstOrDefault(match =>
                string.Equals(WebUtility.HtmlDecode(match.Groups["href"].Value).TrimEnd('/'), href.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (status is null) continue;
            var text = WatchlistSource.Normalize(title.Value + card);
            var midwest = Midwest().IsMatch(text);
            if (!midwest && !(Virtual().IsMatch(card) && Topic().IsMatch(text))) continue;
            var name = WebUtility.HtmlDecode(title.Groups["name"].Value).Trim();
            if (name.Length is > 0 and <= 250) result.Add(new Group(name, url, listing, midwest ? 0 : 1));
        }
        // Rotate within each priority on later sweeps. The directory itself is ordered by date.
        return result.GroupBy(g => g.Priority).OrderBy(g => g.Key).SelectMany(group =>
        {
            var ordered = group.ToArray();
            var offset = (int)(sweep % ordered.Length);
            return ordered.Skip(offset).Concat(ordered.Take(offset));
        }).ToList();
    }

    public static CfpSeriesSchedule? DescribeSchedule(SourcePage page, DateTimeOffset now)
    {
        var schedule = PlannedDates().Match(page.Content);
        if (!schedule.Success) return null;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var dates = new List<DateOnly>();
        foreach (Match token in Dates().Matches(schedule.Groups["dates"].Value))
            if (DateOnly.TryParseExact(token.Value, ["d MMM yyyy", "d MMMM yyyy"], CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var date) && date >= today) dates.Add(date);
        return new(dates.Count == 0 ? null : dates.Min(), Tentative().IsMatch(page.Content));
    }

    private sealed record Group(string Name, Uri Url, Uri Listing, int Priority);
    private static readonly HashSet<string> ReservedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "account", "admin", "api", "app", "dashboard", "discover", "events", "login", "logout",
        "manage", "organizer", "register", "signup", "speaker", "speakers", "user-groups", "users",
    };

    [GeneratedRegex("""<h3\s+class=["']c-entry__title["']\s*>\s*<a\s+href=["'](?<href>[^"']+)["'][^>]*>(?<name>[^<]*)</a>\s*</h3>""", RegexOptions.IgnoreCase)]
    private static partial Regex Title();
    [GeneratedRegex("""<a\s+href=["'](?<href>[^"']+)["'][^>]*>\s*CFP\s+(?:open|closes\b[^<]*)\s*</a>""", RegexOptions.IgnoreCase)]
    private static partial Regex StatusLink();
    [GeneratedRegex("""^/[a-z0-9][a-z0-9-]{0,179}/?\z""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Slug();
    [GeneratedRegex(@"<strong>\s*1\s*[-–]\s*(?<size>\d{1,4})\s*</strong>\s*of\s*<strong>\s*(?<total>\d{1,7})\s*</strong>", RegexOptions.IgnoreCase)]
    private static partial Regex Range();
    [GeneratedRegex(@"\b(Illinois|Indiana|Iowa|Kansas|Michigan|Minnesota|Missouri|Nebraska|North Dakota|Ohio|South Dakota|Wisconsin|Chicago|Cincinnati|Cleveland|Columbus|Detroit|Indianapolis|Madison|Milwaukee|Minneapolis|Omaha|St\.? Louis)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Midwest();
    [GeneratedRegex(@">\s*(?:Virtual|Hybrid)\s*</span>", RegexOptions.IgnoreCase)]
    private static partial Regex Virtual();
    [GeneratedRegex(@"\b(Microsoft|Azure|M365|Copilot|Foundry|AI|LLMs?|agents?|machine learning|platform engineering|DevOps|cloud|developers?|software|data engineering)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Topic();
    [GeneratedRegex(@"\bplanned future dates\s+(?<dates>(?:\d{1,2}\s+[a-zA-Z]+\s+\d{4}(?:\s*,\s*)?)+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlannedDates();
    [GeneratedRegex(@"\b\d{1,2}\s+[a-zA-Z]+\s+\d{4}\b")]
    private static partial Regex Dates();
    [GeneratedRegex(@"\b(tentative|dates?.{0,35}(?:suggestions?|flexible|for reference only))\b", RegexOptions.IgnoreCase)]
    private static partial Regex Tentative();
}
