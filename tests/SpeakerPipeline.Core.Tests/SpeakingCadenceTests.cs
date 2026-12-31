using System.Text.Json;

namespace SpeakerPipeline.Core.Tests;

public sealed class SpeakingCadenceTests
{
    private static readonly DateTimeOffset December = new(2028, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static OpportunityRecord Entry(string slug, OpportunityStatus status, int month = 0) => new()
    {
        UserStatus = status, PlacementSource = PlacementSource.User,
        Event = new()
        {
            Name = "Willow Days " + December.AddMonths(month).Year, Slug = slug, EventDateStart = December.AddMonths(month),
            EventType = EventType.Conference, Category = EventCategory.Monitor, Priority = Priority.NA,
            Kind = OpportunityKind.CommunityCall, DiscoverySource = "Search"
        }
    };

    private static readonly CatalogDelivery Delivery = new()
    {
        DeliveryId = "one", EventName = "Willow Days", Status = "completed", Date = December,
        DatePrecision = "day", Source = new("demo", "sample", "abc", "def")
    };

    [Fact]
    public void Only_completed_delivery_links_and_unique_edition_counts_once()
    {
        var board = new[] { Entry("oak", OpportunityStatus.Outreach), Entry("pine", OpportunityStatus.Submitted, 1),
            Entry("fir", OpportunityStatus.Monitor, 1), Entry("birch", OpportunityStatus.Accepted, 2) };
        var result = SpeakingCadence.Build(board, new() { Deliveries = [Delivery,
            Delivery with { DeliveryId = "two", Status = "planned", Date = December.AddMonths(1) }] }, December);
        Assert.Equal("oak", Assert.Single(result.Links).EditionSlug);
        Assert.Equal(new SourceYield("Search", "CommunityCall", 4, 3, 1, 2, 1), Assert.Single(result.Yield));
        Assert.Equal(6, result.Months.Length);
        Assert.Equal(1, result.Months[0].Committed);
        Assert.Empty(result.Months[0].Candidates);
        Assert.Equal("2029-01", result.Months[1].Month);
        Assert.True(result.Months[1].Empty);
        Assert.Equal(1, result.Months[1].Awaiting);
        Assert.Equal(1, result.Months[1].Candidates["CommunityCall"]);
        Assert.False(result.Months[2].Empty);
        Assert.True(result.Months[5].Empty);
        Assert.Equal(OpportunityStatus.Outreach, board[0].Status);
    }

    [Fact]
    public void Machine_outreach_suggestion_is_not_owner_pursuit()
    {
        var suggestion = Entry("oak", OpportunityStatus.Monitor) with
        {
            UserStatus = null, PlacementSource = PlacementSource.Pipeline, SystemVerdict = Recommendation.Outreach
        };
        Assert.Equal(0, Assert.Single(SpeakingCadence.Build([suggestion], null, December).Yield).Pursued);
    }

    [Fact]
    public void Overlapping_editions_and_uncertain_dates_stay_in_review()
    {
        var one = Entry("oak", OpportunityStatus.Monitor);
        var two = Entry("pine", OpportunityStatus.Monitor);
        var result = SpeakingCadence.Build([one, two], new() { Deliveries = [Delivery] }, December);
        Assert.True(Assert.Single(result.Links).NeedsReview);
        Assert.Equal(["oak", "pine"], result.Links.Single().Candidates);
        Assert.Equal(0, Assert.Single(result.Yield).Delivered);
        foreach (var delivery in new[] { Delivery with { NeedsReview = true }, Delivery with { Date = null },
            Delivery with { Date = December.AddDays(1) }, Delivery with { Date = December.AddYears(-1) },
            Delivery with { DatePrecision = "month", Date = December.AddMonths(-1) }, Delivery with { EventName = "Willow Days 2027" } })
            Assert.True(Assert.Single(SpeakingCadence.Build([one], new() { Deliveries = [delivery] }, December).Links).NeedsReview);
    }

    [Fact]
    public void Unzoned_listing_stays_in_triage_without_claiming_it_is_open()
    {
        var item = Entry("maple", OpportunityStatus.Monitor, 1);
        var date = December.AddHours(-12);
        var ev = item.Event with { CfpDeadline = date, CfpStatus = CfpStatus.Open,
            CfpEvidence = new("https://example.org/list", December, CfpStatus.Open, date, CfpDeadlinePrecision.DateOnly, "December 10", false) };
        Assert.False(CfpAvailability.IsConfirmedOpen(ev, December));
        Assert.Equal(1, DeadlineCoverage.Measure([item with { Event = ev }], December).BeforeNextRun);
        Assert.True(DeadlineCoverage.HasExpired(ev, December.AddDays(1)));
        Assert.True(DeadlineCoverage.HasExpired(ev with { CfpEvidence = null }, December));
    }

    [Fact]
    public void Legacy_wire_shape_and_review_dates_do_not_create_a_fictitious_CFP()
    {
        var ev = Entry("oak", OpportunityStatus.Monitor).Event with { Kind = null };
        Assert.True(ev.HasValidRoute());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ev));
        foreach (var field in new[] { "Kind", "Route", "ReviewBy", "ReviewCadenceDays", "IsStanding" })
            Assert.False(json.RootElement.TryGetProperty(field, out _));
        var standing = ev with { Kind = OpportunityKind.IndustryConference, Route = EngagementRoute.StandingApplication };
        Assert.False(standing.HasValidRoute());
        standing = standing with { ReviewBy = new(2028, 12, 12), ReviewCadenceDays = 30 };
        Assert.True(standing.HasValidRoute());
        Assert.False((standing with { CfpDeadline = December }).HasValidRoute());
        Assert.False((standing with { ReviewCadenceDays = 0 }).HasValidRoute());
        Assert.False((standing with { Route = EngagementRoute.OpenCall }).HasValidRoute());
    }
}
