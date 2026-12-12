using System.Globalization;
using System.Text.RegularExpressions;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Validate the precision of a model-supplied cutoff against its verbatim organizer quote.</summary>
internal static partial class SearchDeadlineEvidence
{
    public static CfpEvidenceRecord SupportedCutoff(CfpEvidenceRecord evidence)
    {
        if (evidence.DeadlinePrecision == CfpDeadlinePrecision.Rolling) return evidence with { Deadline = null };
        if (evidence.Deadline is { } instant && evidence.DeadlineText is { } quote)
        {
            if (evidence.DeadlinePrecision == CfpDeadlinePrecision.DateOnly)
            {
                var days = PublishedDay().Matches(quote);
                if (days.Count == 1)
                {
                    var text = days[0].Value;
                    if (!ExplicitYear().IsMatch(text)) text += $" {instant.Year:D4}";
                    if (DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var day))
                        return evidence with { Deadline = new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) };
                }
            }
            if (evidence.DeadlinePrecision == CfpDeadlinePrecision.ZonedTime)
            {
                var clock = PublishedClock().Match(quote);
                var local = clock.Success ? InPublishedZone(instant, clock.Groups["zone"].Value) : null;
                var days = PublishedDay().Matches(quote);
                DateOnly? publishedDate = null;
                if (days.Count == 1)
                {
                    var text = days[0].Value;
                    if (!ExplicitYear().IsMatch(text)) text += $" {local?.Year ?? instant.Year:D4}";
                    if (DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date))
                        publishedDate = date;
                }
                if (local.HasValue && TryReadTime(clock.Groups["clock"].Value, out var time) &&
                    local.Value.TimeOfDay == time.ToTimeSpan() &&
                    publishedDate.HasValue && DateOnly.FromDateTime(local.Value.Date) == publishedDate.Value)
                    return evidence;

                // An unsupported instant may still have a published calendar day.
                if (publishedDate is { } day)
                    return evidence with { Deadline = new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        DeadlinePrecision = CfpDeadlinePrecision.DateOnly };
            }
        }
        return evidence with { Deadline = null, DeadlinePrecision = CfpDeadlinePrecision.Unknown };
    }

    private static bool TryReadTime(string text, out TimeOnly time)
    {
        if (text.Equals("noon", StringComparison.OrdinalIgnoreCase)) { time = new(12, 0); return true; }
        if (text.Equals("midnight", StringComparison.OrdinalIgnoreCase)) { time = TimeOnly.MinValue; return true; }
        text = text.Replace("a.m", "am", StringComparison.OrdinalIgnoreCase).Replace("p.m", "pm", StringComparison.OrdinalIgnoreCase);
        return TimeOnly.TryParse(text.TrimEnd('.'), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out time);
    }

    private static DateTimeOffset? InPublishedZone(DateTimeOffset instant, string zone)
    {
        // Named daylight/standard abbreviations denote fixed offsets. Regional names use the
        // zone's rules on the date in question, including daylight-saving transitions.
        if (zone.Contains('/'))
            return TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var iana) ? TimeZoneInfo.ConvertTime(instant, iana) : null;
        var name = zone.ToUpperInvariant().Replace(" TIME", "").Trim();
        var region = name switch
        {
            "EASTERN" or "ET" => "America/New_York", "CENTRAL" or "CT" => "America/Chicago",
            "MOUNTAIN" or "MT" => "America/Denver", "PACIFIC" or "PT" => "America/Los_Angeles",
            _ => null,
        };
        if (region is not null && TimeZoneInfo.TryFindSystemTimeZoneById(region, out var tz)) return TimeZoneInfo.ConvertTime(instant, tz);
        int? hours = name switch
        {
            "Z" or "UTC" or "GMT" => 0, "EST" or "CDT" => -5, "EDT" => -4, "CST" or "MDT" => -6,
            "MST" or "PDT" => -7, "PST" => -8, "CET" or "BST" => 1, "CEST" or "EET" => 2, "EEST" => 3,
            "JST" => 9, "AEST" => 10, "AEDT" => 11, _ => null,
        };
        if (hours.HasValue) return WithOffset(instant, hours.Value * 60);
        var offset = name.Replace("UTC", "").Replace("GMT", "").Trim();
        if (offset.Length < 2 || offset[0] is not ('+' or '-')) return null;
        var digits = offset[1..].Replace(":", "");
        if (digits.Length <= 2) digits += "00";
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var hhmm) || hhmm % 100 >= 60) return null;
        int minutes = hhmm / 100 * 60 + hhmm % 100;
        return minutes <= 14 * 60 ? WithOffset(instant, offset[0] == '-' ? -minutes : minutes) : null;
    }

    private static DateTimeOffset? WithOffset(DateTimeOffset instant, int minutes)
    {
        var offset = TimeSpan.FromMinutes(minutes);
        var ticks = instant.UtcTicks + offset.Ticks;
        return ticks >= 0 && ticks <= DateTime.MaxValue.Ticks ? instant.ToOffset(offset) : null;
    }

    [GeneratedRegex(@"(?<![\d:])(?<clock>(?:\d{1,2}:[0-5]\d(?::[0-5]\d(?:\.\d{1,7})?)?\s*(?:[ap]\.?m\.?)?|\d{1,2}\s*[ap]\.?m\.?|noon|midnight))\s*\(?\s*(?<zone>(?:(?:UTC|GMT)\s*)?[+-]\d{1,2}(?::?\d{2})?|[a-z_]+/[a-z_/]+|(?:Eastern|Central|Mountain|Pacific)(?:\s+Time)?|[a-z]{1,5})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublishedClock();

    [GeneratedRegex(@"\b(?:\d{4}-\d{2}-\d{2}|(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+\d{1,2}(?:,?\s+\d{4})?|\d{1,2}\s+(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)(?:\s+\d{4})?)(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublishedDay();

    [GeneratedRegex(@"\b\d{4}\b")]
    private static partial Regex ExplicitYear();
}
