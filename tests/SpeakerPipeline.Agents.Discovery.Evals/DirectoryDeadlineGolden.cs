using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Evals;

public class DirectoryDeadlineGolden
{
    [Fact]
    public void A_new_directory_call_gets_an_organizer_check_before_its_year_end_cutoff()
    {
        var now = new DateTimeOffset(2026, 12, 27, 5, 0, 0, TimeSpan.Zero);
        const string organizer = "https://pine.example.test/2027/proposals";
        const string listing = "https://directory.example.test/list/123";
        const string cutoff = "December 31 at 11:59 p.m. Central";
        var advisory = new ExtractedEvent
        {
            IsEvent = true, EventName = "Synthetic Pine Forum 2027", EventStartDate = now.AddMonths(4),
            CfpStatus = CfpStatus.Open, CfpUrl = organizer, CfpDeadline = now.AddDays(5).AddMinutes(59),
            DeadlinePrecision = CfpDeadlinePrecision.ZonedTime, DeadlineText = cutoff,
        };
        var discovered = DiscoveryAgent.Reconcile(null, advisory, "pine-forum-2027", SourceSeenOn.CallingAllPapers,
            now, "discovery", sourceUrl: organizer, listingUrl: listing).Upsert!;
        Assert.False(CfpAvailability.IsConfirmedOpen(discovered, now));
        var board = Enumerable.Range(0, 50).Select(i => new OpportunityRecord
        {
            Event = discovered with { Slug = $"other-{i:D2}", CfpUrl = $"https://other.example.test/{i}",
                CfpEvidence = null, CfpDeadline = null, DiscoveryDirectory = null },
        }).Append(new() { Event = discovered }).ToArray();

        var tomorrow = now.AddDays(1);
        var picks = TrackedCfpRechecks.Select(board, [], tomorrow, 3);
        Assert.Equal(3, picks.Count);
        Assert.Equal(organizer, Assert.Single(picks, p => p.Slug == discovered.Slug).Url);
        var official = advisory with { IsOrganizerPage = true, CfpEvidenceText = "We welcome proposals" };
        var page = new SourcePage(organizer, SourceSeenOn.Direct, $"We welcome proposals through {cutoff}.");
        var verified = DiscoveryAgent.Reconcile(discovered, official, discovered.Slug, page.Source, tomorrow,
            "discovery", page: page).Upsert!;
        Assert.True(CfpAvailability.IsConfirmedOpen(verified, tomorrow));
        board[^1] = new() { Event = verified };
        Assert.DoesNotContain(TrackedCfpRechecks.Select(board, [], tomorrow.AddDays(1), 3),
            p => p.Slug == discovered.Slug);
    }
}
