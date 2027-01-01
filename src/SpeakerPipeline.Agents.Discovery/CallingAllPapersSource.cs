using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>One public directory request yields advisory CFPs for the speaker's topics and geographic preferences.</summary>
public sealed partial class CallingAllPapersSource(HttpClient http, IOptions<CallingAllPapersOptions> options,
    TimeProvider time, DiscoveryDiagnostics diagnostics) : ISourceAdapter
{
    private const string Source = "calling-all-papers";
    private const string Endpoint = "https://api.callingallpapers.com/v1/cfp";
    private const int MaxInputRows = 2000;

    public async Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
    {
        var limit = Math.Clamp(options.Value.MaxEventsPerRun, 0, 100);
        if (!options.Value.Enabled || limit == 0) return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.Accept.ParseAdd("application/json");
            diagnostics.CountReadAttempt(Source);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(PublicEventPage.MaxBytes, timeout.Token);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            var candidates = Select(document.RootElement, time.GetUtcNow(), limit);
            diagnostics.CountSuccessfulRead(Source);
            return candidates;
        }
        catch (HttpRequestException ex)
        {
            diagnostics.Add(Source, ex.StatusCode is { } code ? $"http_{(int)code}" : "fetch_failed");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            diagnostics.Add(Source, "invalid_payload");
        }
        catch (Exception ex) when (ex is IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            diagnostics.Add(Source, "fetch_failed");
        }
        return [];
    }

    private IReadOnlyList<DiscoveryCandidate> Select(JsonElement payload, DateTimeOffset now, int limit)
    {
        var rows = payload.GetProperty("cfps");
        var count = payload.GetProperty("meta").GetProperty("count").GetInt32();
        var size = rows.GetArrayLength();
        if (count < size) throw new JsonException("Invalid CallingAllPapers count.");
        var ranked = new List<Ranked>();
        foreach (var row in rows.EnumerateArray().Take(MaxInputRows))
        {
            if (row.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(Text(row, "name")) ||
                PublicLink(Text(row, "uri")) is not { } cfp || !CalendarDate(Text(row, "dateEventStart"), out var start) ||
                !CalendarDate(Text(row, "dateCfpEnd"), out var listedEnd))
            {
                diagnostics.Add(Source, "invalid_row");
                continue;
            }
            var candidate = Map(row, cfp, start, listedEnd, now);
            if (candidate is not null) ranked.Add(candidate);
        }
        var unique = ranked.OrderByDescending(x => x.TopicStrength).ThenBy(x => x.Candidate.Extracted!.CfpDeadline)
            .ThenBy(x => x.Tier).ThenBy(x => x.Candidate.Url, StringComparer.Ordinal).ThenBy(x => x.Candidate.Extracted!.EventStartDate)
            .DistinctBy(x => (x.Candidate.Url, x.Candidate.Extracted!.EventStartDate)).ToArray();
        // Leave most places for fit. Use one in five to notice nearby-deadline US/online developer calls
        // the topical filter misses, especially public listings that have only a title and location.
        var alternateSlots = limit / 5;
        var main = unique.Where(x => x.Tier < 3).ToArray();
        var first = main.Take(limit - alternateSlots).ToArray();
        var imminent = unique.Except(first).Where(x => x.Imminent)
            .OrderBy(x => x.Candidate.Extracted!.CfpDeadline).ThenBy(x => x.Candidate.Url, StringComparer.Ordinal)
            .ThenBy(x => x.Candidate.Extracted!.EventStartDate).Take(alternateSlots);
        var selected = first.Concat(imminent).Concat(main).Distinct().Take(limit).Select(x => x.Candidate).ToArray();
        if (count > size || size > MaxInputRows) diagnostics.Add(Source, "truncated");
        if (unique.Length > selected.Length) diagnostics.BudgetSkipped(Source, unique.Length - selected.Length);
        if (count == 0) diagnostics.Add(Source, "empty_source");
        return selected;
    }

    private sealed record Ranked(DiscoveryCandidate Candidate, int Tier, int TopicStrength, bool Imminent);

    private static Ranked? Map(JsonElement row, string cfp, DateOnly start,
        DateOnly listedEnd, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (start < today || start.Year > today.Year + 1) return null;
        var rawClose = Text(row, "dateCfpEnd")!;
        // confs.tech supplies calendar dates upstream. Aggregators can attach a synthetic time and zone.
        var sessionize = Strings(row, "sources").Contains("Sessionize", StringComparer.OrdinalIgnoreCase) && UrlCanonicalizer.IsSessionize(cfp);
        var timed = HasOffset(rawClose, out var close) && sessionize;
        if (timed ? close <= now : listedEnd < today) return null;
        var rawOpen = Text(row, "dateCfpStart");
        if (!string.IsNullOrWhiteSpace(rawOpen) &&
            (!CalendarDate(rawOpen, out var opens) || (sessionize && HasOffset(rawOpen, out var opensAt) ? opensAt > now : opens > today)))
            return null;
        var title = Text(row, "name")!.Trim();
        var location = Text(row, "location")?.Trim();
        var virtualEvent = Online().IsMatch(location ?? "");
        var virtualCall = virtualEvent || VirtualTitle().IsMatch(title);
        var us = Us().IsMatch(location ?? "");
        var nearby = Midwest().IsMatch(location ?? "") || (us && StateCode().IsMatch(location!));
        var tags = Strings(row, "tags").ToArray();
        // Duplicate mentions or repeated tags cannot inflate the topical rank.
        var strength = tags.Prepend(title).SelectMany(text => Topics().Matches(text).Select(match => match.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var relevant = strength > 0;
        var description = Text(row, "description");
        var imminent = (us || virtualCall) && (timed ? close <= now.AddDays(14) : listedEnd <= today.AddDays(14)) &&
            (Developer().IsMatch(title) || tags.Any(x => Developer().IsMatch(x)) ||
             (string.IsNullOrWhiteSpace(description) ? tags.Length == 0 : Developer().IsMatch(description)));
        if (!relevant && !nearby && !virtualCall && !imminent) return null;
        var endText = Text(row, "dateEventEnd");
        DateTimeOffset? end = null;
        if (!string.IsNullOrWhiteSpace(endText))
        {
            if (!CalendarDate(endText, out var endDate) || endDate < start) return null;
            end = Midnight(endDate);
        }
        var extracted = new ExtractedEvent
        {
            IsEvent = true, EventName = title, EventUrl = PublicLink(Text(row, "eventUri")) ?? cfp, CfpUrl = cfp,
            EventStartDate = Midnight(start), EventEndDate = end, Location = string.IsNullOrWhiteSpace(location) ? null : location,
            Format = virtualEvent ? EventFormat.Virtual : null, CfpStatus = CfpStatus.Open,
            CfpDeadline = timed ? close.ToUniversalTime() : Midnight(listedEnd),
            DeadlinePrecision = timed ? CfpDeadlinePrecision.ZonedTime : CfpDeadlinePrecision.DateOnly,
            DeadlineText = timed ? rawClose : listedEnd.ToString("O"), Confidence = ConfsTechSource.StructuredConfidence
        };
        var listing = Endpoint;
        if (row.TryGetProperty("_rel", out var rel) && rel.ValueKind == JsonValueKind.Object &&
            Text(rel, "cfp_uri") is { } relative && ListingPath().IsMatch(relative))
            listing = new Uri(new Uri("https://api.callingallpapers.com/"), relative).AbsoluteUri;
        var tier = nearby || virtualCall ? (relevant ? 0 : 1) : (relevant ? 2 : 3);
        return new(DiscoveryCandidate.ForExtracted(cfp, SourceSeenOn.CallingAllPapers, extracted, listingUrl: listing), tier, strength, imminent);
    }

    private static string? Text(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!) : [];

    private static string? PublicLink(string? raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url)) return null;
        try { PublicEventPage.Validate(url); }
        catch (HttpRequestException) { return null; }
        return EditionResolver.PageKey(url.AbsoluteUri);
    }

    private static bool CalendarDate(string? text, out DateOnly date)
    {
        date = default;
        return text is { Length: >= 10 } && (text.Length == 10 || text[10] == 'T' && HasOffset(text, out _)) &&
            DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool HasOffset(string raw, out DateTimeOffset date)
    {
        date = default;
        return raw.Length > 10 && (raw.EndsWith('Z') || raw.AsSpan(11).ContainsAny('+', '-')) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    [GeneratedRegex(@"\b(?:AI|ML|LLMs?|GenAI|MLOps|agentic|agents?|AgentOps|artificial intelligence|machine learning|observability|Microsoft|M365|Copilot|Azure|Fabric|Power Platform|SharePoint|dotnet)\b|\.NET\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Topics();
    [GeneratedRegex(@"\b(?:software|developers?|devs?|development|devops|devfest|technology|tech|engineers?|engineering|programming|coding|code|cloud)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Developer();
    [GeneratedRegex(@"\b(?:virtual|online|remote)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Online();
    [GeneratedRegex(@"\b(?:virtual|online)\s+(?:summit|conference|meetup|event|community day|edition)\b|\((?:online|virtual)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VirtualTitle();
    [GeneratedRegex(@"\b(?:Illinois|Indiana|Iowa|Kansas|Michigan|Minnesota|Missouri|Nebraska|North Dakota|Ohio|South Dakota|Wisconsin)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Midwest();
    [GeneratedRegex(@"\b(?:US|USA|United States)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Us();
    [GeneratedRegex(@"(?:^|,\s*)(?:IL|IN|IA|KS|MI|MN|MO|NE|ND|OH|SD|WI)(?=\s*,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StateCode();
    [GeneratedRegex(@"^/?v1/cfp/[a-fA-F0-9]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ListingPath();
}
