using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Enumerates organizer-listed Microsoft community events with an advertised call for speakers.</summary>
public sealed class CommunityDaysSource(HttpClient http, IOptions<CommunityDaysOptions> options,
    TimeProvider time, DiscoveryDiagnostics diagnostics) : ISourceAdapter
{
    private const string Source = "community-days";

    public async Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
    {
        var budget = Math.Clamp(options.Value.MaxQueriesPerRun, 0, 12);
        if (!options.Value.Enabled || budget == 0) return [];
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var windows = new Queue<(DateOnly From, DateOnly To)>();
        windows.Enqueue((today, new DateOnly(today.Year + 1, 12, 31)));
        var candidates = new Dictionary<string, DiscoveryCandidate>(StringComparer.Ordinal);
        var incomplete = false;
        var session = new CommunityDaysMcp(http);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            // Session initialization is part of the first logical directory read.
            diagnostics.CountReadAttempt(Source);
            await session.InitializeAsync(timeout.Token);
            for (var i = 0; i < budget && windows.TryDequeue(out var window); i++)
            {
                if (i > 0) diagnostics.CountReadAttempt(Source);
                var page = await session.ListAsync(window.From, window.To, timeout.Token);
                var events = page.GetProperty("events");
                var more = page.GetProperty("more").GetBoolean();
                if (events.GetArrayLength() > 50) throw new JsonException("Community Days exceeded its page limit.");
                foreach (var row in events.EnumerateArray())
                {
                    if (Map(row, window.From, window.To, now) is { } candidate)
                        candidates.TryAdd(candidate.Url, candidate);
                }
                diagnostics.CountSuccessfulRead(Source);
                if (!more) continue;
                // There is no cursor. Both inclusive halves must be inspected; shared rows from the parent are deduplicated.
                if (window.From == window.To) { incomplete = true; continue; }
                var middle = window.From.AddDays((window.To.DayNumber - window.From.DayNumber) / 2);
                windows.Enqueue((window.From, middle));
                windows.Enqueue((middle.AddDays(1), window.To));
            }
            if (incomplete || windows.Count > 0) diagnostics.Add(Source, "truncated");
            else if (candidates.Count == 0) diagnostics.Add(Source, "empty_source");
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
        return candidates.Values.ToArray();
    }

    private static DiscoveryCandidate? Map(JsonElement row, DateOnly from, DateOnly to, DateTimeOffset now)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        var title = Field(row, "title")?.Trim();
        var slug = Field(row, "slug")?.Split('/');
        if (string.IsNullOrWhiteSpace(title) || slug is not [var edition, var name] ||
            !DateOnly.TryParseExact(edition, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            string.IsNullOrWhiteSpace(name) || name is "." or "..") return null;
        var start = CalendarDate(Field(row, "start_date"));
        if (start is null || start < from || start > to) return null;
        var end = CalendarDate(Field(row, "end_date"));
        if (end < start) return null;
        var published = Field(row, "speaker_call_end_date");
        var (deadline, precision, deadlineText) = Deadline(published, Field(row, "timezone"));
        if (deadline is { } close && (precision == CfpDeadlinePrecision.ZonedTime ? close <= now : close.Date < now.UtcDateTime.Date))
            return null;

        var listing = $"https://www.communitydays.org/event/{edition}/{Uri.EscapeDataString(name)}";
        var cfp = PublicLink(Field(row, "call_for_speakers_link"));
        if (cfp is null && row.TryGetProperty("apply_through_community_days", out var apply) && apply.ValueKind == JsonValueKind.True)
            cfp = listing;
        var location = string.Join(", ", new[] { Field(row, "city"), Field(row, "state_province"), Field(row, "country") }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        var extracted = new ExtractedEvent
        {
            IsEvent = true, EventName = title, EventUrl = PublicLink(Field(row, "website")) ?? listing, CfpUrl = cfp,
            EventStartDate = AtUtcMidnight(start.Value), EventEndDate = end is { } last ? AtUtcMidnight(last) : null,
            Location = location.Length == 0 ? null : location,
            Format = Field(row, "event_type") switch
            {
                "online" => EventFormat.Virtual, "in_person" => EventFormat.InPerson, "hybrid" => EventFormat.Hybrid, _ => null
            },
            // The directory selected open calls. Only a later verification of the edition's page can confirm it.
            CfpStatus = CfpStatus.Open, CfpDeadline = deadline, DeadlinePrecision = precision, DeadlineText = deadlineText,
            Confidence = ConfsTechSource.StructuredConfidence
        };
        return DiscoveryCandidate.ForExtracted(listing, SourceSeenOn.CommunityDays, extracted, listingUrl: listing);
    }

    private static string? Field(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? PublicLink(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url)) return null;
        try { PublicEventPage.Validate(url); }
        catch (HttpRequestException) { return null; }
        return url.AbsoluteUri;
    }

    // The tracker stores event calendar dates independently of the time zone where the event takes place.
    private static DateOnly? CalendarDate(string? raw) =>
        raw is { Length: >= 10 } && (raw.Length == 10 || raw[10] == 'T') &&
        DateOnly.TryParseExact(raw[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static DateTimeOffset AtUtcMidnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static (DateTimeOffset? Value, CfpDeadlinePrecision Precision, string? Text) Deadline(string? raw, string? zone)
    {
        if (CalendarDate(raw) is not { } date) return (null, CfpDeadlinePrecision.Unknown, null);
        if (raw!.Length == 10) return (AtUtcMidnight(date), CfpDeadlinePrecision.DateOnly, raw);
        if ((raw.EndsWith('Z') || raw.AsSpan(11).ContainsAny('+', '-')) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
            return (instant.ToUniversalTime(), CfpDeadlinePrecision.ZonedTime, raw);
        if (zone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz) &&
            DateTime.TryParseExact(raw, ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) &&
            !tz.IsInvalidTime(local) && !tz.IsAmbiguousTime(local))
            return (new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime(), CfpDeadlinePrecision.ZonedTime, $"{raw} {zone}");
        return (null, CfpDeadlinePrecision.Unknown, raw);
    }
}
