using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Evals;

public sealed class SearchEvidenceGoldens
{
    [Theory]
    [InlineData("March 8, 2033", "2033-03-09T17:00:00Z", "2033-03-08T00:00:00Z")]
    [InlineData("March 8", "2033-03-08T17:00:00-06:00", "2033-03-08T00:00:00Z")]
    [InlineData("2032-12-31", "2033-01-01T00:00:00Z", "2032-12-31T00:00:00Z")]
    [InlineData("March 8 and March 9, 2033", "2033-03-09T00:00:00Z", null)]
    [InlineData("February 30, 2033", "2033-03-02T00:00:00Z", null)]
    [InlineData("03/08/2033", "2033-03-08T00:00:00Z", null)]
    [InlineData("Cutoff to be confirmed.", "2033-03-08T00:00:00Z", null)]
    public void A_date_only_cutoff_requires_a_supported_quoted_day(string quote, string modelCutoff, string? expectedDeadline)
    {
        const string url = "https://elm.example.test/2033/call";
        var page = new SourcePage(url, SourceSeenOn.Direct, $"Proposals welcome until {quote}", DiscoveredVia: "search");
        var facts = new ExtractedEvent
        {
            EventName = "Elm Forum 2033", CfpStatus = CfpStatus.Open, IsOrganizerPage = true, CfpUrl = url,
            CfpEvidenceText = "Proposals welcome", DeadlinePrecision = CfpDeadlinePrecision.DateOnly,
            DeadlineText = quote, CfpDeadline = DateTimeOffset.Parse(modelCutoff),
        };
        var row = DiscoveryAgent.Reconcile(null, facts, "elm-forum-2033", page.Source,
            new DateTimeOffset(2032, 1, 1, 0, 0, 0, TimeSpan.Zero), "discovery",
            discoveredVia: page.DiscoveredVia, page: page).Upsert!;

        Assert.Equal(expectedDeadline is null ? CfpDeadlinePrecision.Unknown : CfpDeadlinePrecision.DateOnly,
            row.CfpEvidence!.DeadlinePrecision);
        Assert.Equal(expectedDeadline is null ? null : DateTimeOffset.Parse(expectedDeadline), row.CfpDeadline);
        Assert.Equal(row.CfpDeadline, row.CfpEvidence.Deadline);
    }

    [Theory]
    [InlineData("March 8", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.DateOnly)]
    [InlineData("March 8 at 17:00", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.DateOnly)]
    [InlineData("March 8 at 15:00 UTC", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.DateOnly)]
    [InlineData("Cutoff to be confirmed.", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.Unknown)]
    [InlineData("03/08/2033 at 17:00 UTC", "2033-03-09T17:00:00Z", CfpDeadlinePrecision.Unknown)]
    [InlineData("03/08/2033 at 17:00 UTC", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.Unknown)]
    [InlineData("17:00 UTC", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.Unknown)]
    [InlineData("February 30, 2033 at 17:00 UTC", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.Unknown)]
    [InlineData("March 8 and March 9, 2033 at 17:00 UTC", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.Unknown)]
    [InlineData("2033-03-08T17:00:00Z", "2033-03-08T17:00:00Z", CfpDeadlinePrecision.ZonedTime)]
    [InlineData("2033-03-08T17:00:00Z", "2033-03-09T17:00:00Z", CfpDeadlinePrecision.DateOnly)]
    [InlineData("March 8 at 17:00 +05:30", "2033-03-08T11:30:00Z", CfpDeadlinePrecision.ZonedTime)]
    [InlineData("March 8 at 5 p.m. Central", "2033-03-08T23:00:00Z", CfpDeadlinePrecision.ZonedTime)]
    [InlineData("March 8 at 5 pm America/Chicago", "2033-03-08T23:00:00Z", CfpDeadlinePrecision.ZonedTime)]
    public void An_exact_cutoff_requires_a_quoted_matching_clock_and_zone(string quote, string modelCutoff, CfpDeadlinePrecision expected)
    {
        const string url = "https://elm.example.test/2033/call";
        var page = new SourcePage(url, SourceSeenOn.Direct, $"Proposals welcome until {quote}", DiscoveredVia: "search");
        var cutoff = DateTimeOffset.Parse(modelCutoff);
        var facts = new ExtractedEvent
        {
            EventName = "Elm Forum 2033", CfpStatus = CfpStatus.Open, IsOrganizerPage = true, CfpUrl = url,
            CfpEvidenceText = "Proposals welcome", DeadlinePrecision = CfpDeadlinePrecision.ZonedTime,
            DeadlineText = quote, CfpDeadline = cutoff,
        };
        var row = DiscoveryAgent.Reconcile(null, facts, "elm-forum-2033", page.Source, cutoff.AddMonths(-3),
            "discovery", discoveredVia: page.DiscoveredVia, page: page).Upsert!;

        Assert.Equal(expected, row.CfpEvidence!.DeadlinePrecision);
        Assert.Equal(expected switch
        {
            CfpDeadlinePrecision.ZonedTime => cutoff,
            CfpDeadlinePrecision.DateOnly => new DateTimeOffset(2033, 3, 8, 0, 0, 0, TimeSpan.Zero),
            _ => (DateTimeOffset?)null,
        }, row.CfpDeadline);
    }

    [Theory]
    [InlineData(false, "Proposals welcome", false)] // A listing that quotes the call.
    [InlineData(true, "Agenda coming soon", false)] // An official page without the claimed quote.
    [InlineData(true, "Proposals welcome", true)]
    public void A_search_lead_requires_organizer_evidence_before_it_can_create_an_open_edition(
        bool organizer, string pageText, bool expectedOpen)
    {
        const string url = "https://elm.example.test/2033/call";
        var checkedAt = new DateTimeOffset(2032, 12, 5, 5, 0, 0, TimeSpan.Zero);
        var page = new SourcePage(url, SourceSeenOn.Direct, pageText, DiscoveredVia: "search");
        var facts = new ExtractedEvent
        {
            EventName = "Elm Forum 2033", CfpStatus = CfpStatus.Open, IsOrganizerPage = organizer, CfpUrl = url,
            CfpEvidenceText = "Proposals welcome", DeadlinePrecision = CfpDeadlinePrecision.ZonedTime,
            DeadlineText = "May 10 at 5pm UTC", CfpDeadline = checkedAt.AddMonths(6),
        };
        var (row, _, _) = DiscoveryAgent.Reconcile(null, facts, "elm-forum-2033", page.Source,
            checkedAt, "discovery", discoveredVia: page.DiscoveredVia, page: page);

        Assert.Equal(expectedOpen, row is not null && CfpAvailability.IsConfirmedOpen(row, checkedAt));
        if (!expectedOpen) Assert.Null(row);
        else
        {
            Assert.Null(row!.CfpDeadline);
            Assert.Equal(CfpDeadlinePrecision.Unknown, row.CfpEvidence!.DeadlinePrecision);
            Assert.Null(row.CfpEvidence.DeadlineText);
        }
    }
}
