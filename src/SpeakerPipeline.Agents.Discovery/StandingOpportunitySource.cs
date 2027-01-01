using System.Text.RegularExpressions;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Privately configured organizer route. EvidenceText can pin a site-specific positive invitation.</summary>
public sealed class StandingOpportunity
{
    public string Name { get; set; } = "";
    public string OrganizerUrl { get; set; } = "";
    public OpportunityKind? Kind { get; set; }
    public EngagementRoute? Route { get; set; }
    public int ReviewCadenceDays { get; set; } = 90;
    public string? EvidenceText { get; set; }
}

/// <summary>Verify a curated route directly without asking the extraction model to invent a CFP.</summary>
public sealed partial class StandingOpportunitySource(HttpClient http)
{
    internal async Task<(IReadOnlyList<DiscoveryCandidate> Candidates, int Attempts)> FetchAsync(
        DiscoveryOptions options, IEnumerable<EventRecord> board, IReadOnlySet<string> paused, DateTimeOffset now,
        int remainingPages, DiscoveryDiagnostics diagnostics, CancellationToken ct)
    {
        var limit = Math.Min(options.MaxStandingChecksPerRun, remainingPages);
        if (limit <= 0 || options.StandingOpportunities.Count == 0) return ([], 0);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var candidates = new List<DiscoveryCandidate>();
        var robots = new SeriesRobots(http);
        var attempts = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var targets = options.StandingOpportunities;
        // Advance a whole batch each day. A cadence boundary starts a sweep, so overflow
        // gets the next day's first slots even if the cadence is a multiple of the list size.
        var offset = (int)((long)today.DayNumber * limit % targets.Count);
        for (var rank = 0; rank < targets.Count; rank++)
        {
            if (attempts >= limit) break;
            var target = targets[(offset + rank) % targets.Count];
            if (string.IsNullOrWhiteSpace(target.Name) || target.Kind is not { } kind || !Enum.IsDefined(kind)
                || target.Route is not { } route || !Enum.IsDefined(route) || route == EngagementRoute.OpenCall
                || target.ReviewCadenceDays is < 1 or > 730 || EditionResolver.PageKey(target.OrganizerUrl) is not { } url)
            {
                diagnostics.Add("standing", "invalid_target");
                continue;
            }
            if (!seen.Add(url)) continue;
            // Attach retains the owner's primary URL and adds the reviewed organizer page as an alias.
            var matches = board.Where(row => EditionResolver.PageKey(row.EventUrl) == url ||
                row.EditionSourceUrls?.Any(alias => EditionResolver.PageKey(alias) == url) == true).ToArray();
            if (matches.Any(row => row.DoNotResurface || paused.Contains(row.Slug))) continue;
            if (matches is [var current] && current.IsStanding && current.ReviewBy is { } due
                && current.ReviewCadenceDays == target.ReviewCadenceDays)
            {
                if (today < due) continue;
                var daysIntoSweep = (today.DayNumber - due.DayNumber) % target.ReviewCadenceDays;
                if ((long)daysIntoSweep * limit + rank >= targets.Count) continue;
            }
            attempts++;
            try
            {
                var uri = new Uri(url);
                var allowed = await robots.ForOriginAsync(uri, ct);
                if (!allowed(uri))
                {
                    diagnostics.Add("standing", "robots_disallowed");
                    continue;
                }
                var (_, html) = await PublicEventPage.FetchAsync(http, uri, ct, allowed);
                if (VerifyRoute(target, WatchlistSource.Normalize(html)) is not { } verified)
                {
                    diagnostics.Add("standing", "route_unconfirmed");
                    continue;
                }
                var extracted = new ExtractedEvent
                {
                    IsEvent = true, EventName = target.Name.Trim(), EventUrl = url, Confidence = 10,
                    EventType = kind switch
                    {
                        OpportunityKind.CommunityCall => EventType.UserGroup,
                        OpportunityKind.Workshop => EventType.Workshop,
                        OpportunityKind.PodcastOrShow => EventType.Virtual,
                        _ => EventType.Conference,
                    },
                };
                candidates.Add(DiscoveryCandidate.ForExtracted(url, SourceSeenOn.Direct, extracted) with
                {
                    Standing = new(kind, verified, target.ReviewCadenceDays),
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                diagnostics.Add("standing", "fetch_failed");
            }
        }
        return (candidates, attempts);
    }

    internal static EngagementRoute? VerifyRoute(StandingOpportunity target, string content)
    {
        if (Unavailable().IsMatch(content)) return null;
        if (SponsorOnly().IsMatch(content)) return EngagementRoute.SponsorOnly;
        if (!string.IsNullOrWhiteSpace(target.EvidenceText))
            return content.Contains(target.EvidenceText.Trim(), StringComparison.OrdinalIgnoreCase) ? target.Route : null;
        return target.Route switch
        {
            EngagementRoute.StandingApplication when Application().IsMatch(content) => target.Route,
            EngagementRoute.OrganizerInquiry when Inquiry().IsMatch(content) => target.Route,
            EngagementRoute.Invitation when Invitation().IsMatch(content) => target.Route,
            _ => null,
        };
    }

    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    [GeneratedRegex(@"\b(sponsor[s -]+only|only (?:available to |for )?(?:paid )?sponsors|reserved (?:exclusively )?for (?:paid )?sponsors|sponsorship (?:is )?required|requires? (?:a )?sponsorship)\b", MatchOptions)]
    private static partial Regex SponsorOnly();
    [GeneratedRegex(@"\b(no longer (?:accepting|taking)|not (?:currently )?(?:accepting|taking|seeking)|(?:applications?|submissions?|pitches|proposals?) (?:are |have )?(?:closed|paused)|do not (?:apply|submit|contact|pitch))\b", MatchOptions)]
    private static partial Regex Unavailable();
    [GeneratedRegex(@"\b(apply to (?:speak|present|be a guest)|(?:speaker|guest) application(?:s)?(?: form)?|submit (?:a |your )?(?:talk|session|proposal|demo|pitch)|become a (?:speaker|guest))\b", MatchOptions)]
    private static partial Regex Application();
    [GeneratedRegex(@"\b(contact (?:our |the )?(?:organizers?|producer|host|program team)|send (?:us )?(?:your |a )?(?:proposal|pitch)|pitch (?:us|a guest|your idea)|email (?:us|the organizers?) (?:to|about))\b", MatchOptions)]
    private static partial Regex Inquiry();
    [GeneratedRegex(@"\b(?:by invitation only|invitation[- ]only)\b", MatchOptions)]
    private static partial Regex Invitation();
}

internal sealed record StandingRoute(OpportunityKind Kind, EngagementRoute Route, int Cadence)
{
    internal (EventRecord? Upsert, string ChangeSummary, bool IsNew) Reconcile(
        EventRecord? existing, ExtractedEvent facts, string slug, DateTimeOffset now, string decidedBy)
    {
        if (existing?.DoNotResurface == true) return (null, "skipped: do-not-resurface", false);
        if (existing is not null && (!existing.IsStanding || existing.Kind == Kind && existing.Route == Route &&
            existing.ReviewCadenceDays == Cadence && existing.ReviewBy.HasValue)) return (null, "unchanged", false);
        var record = existing ?? DiscoveryAgent.Reconcile(null, facts, slug, SourceSeenOn.Direct, now, decidedBy,
            sourceUrl: facts.EventUrl).Upsert! with { DiscoverySource = "Standing" };
        return (record with
        {
            Kind = Kind, Route = Route, ReviewCadenceDays = Cadence,
            ReviewBy = record.ReviewBy ?? DateOnly.FromDateTime(now.UtcDateTime).AddDays(Cadence), LastVerifiedUtc = now,
            CfpStatus = null, CfpUrl = null, CfpDeadline = null, CfpEvidence = null,
        }, existing is null ? "new standing opportunity" : "standing route updated", existing is null);
    }
}
