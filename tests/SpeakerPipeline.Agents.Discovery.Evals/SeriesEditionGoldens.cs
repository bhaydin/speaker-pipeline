using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Evals;

public sealed class SeriesEditionGoldens
{
    [Theory]
    [InlineData("Pine Forum · May 5, 2033 · Proposals welcome", true)]
    [InlineData("Pine Forum · May 5, 2032 · Proposals welcome · Copyright 2033", false)]
    public void A_yearless_title_needs_the_event_date_on_the_page(string content, bool expected)
    {
        const string url = "https://pine.example.test/call";
        var now = DateTimeOffset.Parse("2033-02-12T05:00:00Z");
        var prior = new EventRecord { Name = "Pine Forum 2032", Slug = "pine-forum-2032", Category = EventCategory.Monitor,
            Priority = Priority.Medium, EventType = EventType.Conference };
        var forecast = new SeriesForecast("pine", prior, 2033, now.AddDays(-5), now.AddDays(20), url, null);
        var facts = new ExtractedEvent
        {
            IsEvent = true, EventName = "Pine Forum", EventStartDate = DateTimeOffset.Parse("2033-05-05T00:00:00Z"),
            CfpStatus = CfpStatus.Open, CfpUrl = url, Confidence = 9, IsOrganizerPage = true, CfpEvidenceText = "Proposals welcome",
        };
        var verified = DiscoveryAgent.VerifySeriesPage(forecast, facts, new SourcePage(url, SourceSeenOn.Direct, content), now);
        Assert.Equal(expected, verified is not null);
    }

    [Theory]
    [InlineData(2033, 2033, true)]
    [InlineData(2032, 2032, false)] // Last year's organizer still says the call is open.
    [InlineData(2032, 2033, false)] // The predicted URL and model agree, but the page does not.
    public void The_fetched_organizer_page_must_identify_the_forecast_edition(int actual, int extracted, bool accept)
    {
        const string url = "https://pine.example.test/2033/call";
        const string quote = "March 8 at 5 pm America/Chicago";
        var now = DateTimeOffset.Parse("2033-02-12T05:00:00Z");
        var prior = new EventRecord { Name = "Pine Forum 2032", Slug = "pine-forum-2032", Category = EventCategory.Monitor,
            Priority = Priority.Medium, EventType = EventType.Conference };
        var forecast = new SeriesForecast("pine", prior, 2033, now.AddDays(-5), now.AddDays(20), url, null);
        var page = new SourcePage(url, SourceSeenOn.Direct, $"Pine Forum {actual} Proposals welcome until {quote}. Copyright 2033.");
        var facts = new ExtractedEvent
        {
            IsEvent = true, EventName = $"Pine Forum {extracted}", CfpStatus = CfpStatus.Open, CfpUrl = url,
            Confidence = 9, IsOrganizerPage = true, CfpEvidenceText = "Proposals welcome",
            CfpDeadline = DateTimeOffset.Parse($"{extracted}-03-08T23:00:00Z"), DeadlineText = quote,
            DeadlinePrecision = CfpDeadlinePrecision.ZonedTime,
        };
        var verified = DiscoveryAgent.VerifySeriesPage(forecast, facts, page, now);
        if (!accept)
        {
            Assert.Null(verified);
            return;
        }
        Assert.NotNull(verified);
        var row = DiscoveryAgent.Reconcile(null, verified, "pine-forum-2033", page.Source, now, "discovery", page: page).Upsert!;
        Assert.True(CfpAvailability.IsConfirmedOpen(row, now));
        Assert.Equal(facts.CfpDeadline, row.CfpDeadline);
        Assert.Equal(CfpDeadlinePrecision.ZonedTime, row.CfpEvidence!.DeadlinePrecision);
        Assert.Equal(quote, row.CfpEvidence.DeadlineText);
    }
}
