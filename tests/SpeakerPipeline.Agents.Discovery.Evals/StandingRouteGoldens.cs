using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Evals;

public sealed class StandingRouteGoldens
{
    [Theory]
    [InlineData("Speaker applications are welcome year-round. Apply to speak.", EngagementRoute.StandingApplication)]
    [InlineData("Apply to speak. Speaking slots are reserved for sponsors.", EngagementRoute.SponsorOnly)]
    [InlineData("Speaker applications are closed. Join the waitlist.", null)]
    [InlineData("Buy a ticket or subscribe to our news.", null)]
    public void The_public_program_must_still_offer_the_configured_route(string text, EngagementRoute? expected)
    {
        var target = new StandingOpportunity
        {
            Name = "Alder Industry Forum", Kind = OpportunityKind.IndustryConference,
            Route = EngagementRoute.StandingApplication, OrganizerUrl = "https://alder.example.test/program",
        };
        var route = StandingOpportunitySource.VerifyRoute(target, text);
        Assert.Equal(expected, route);
        if (route is null) return;
        var now = DateTimeOffset.Parse("2033-01-01T03:00:00Z");
        var facts = new ExtractedEvent { EventName = target.Name, EventUrl = target.OrganizerUrl, IsEvent = true };
        var standing = new StandingRoute(target.Kind!.Value, route.Value, 90);
        var row = standing.Reconcile(null, facts, "alder", now, "discovery").Upsert!;
        Assert.Equal(expected, row.Route);
        Assert.True(row.HasValidRoute());
        Assert.Null(row.CfpDeadline);
        Assert.Null(row.CfpStatus);
        Assert.Null(row.CfpUrl);
        Assert.False(CfpAvailability.IsConfirmedOpen(row, now));
        Assert.Equal(new DateOnly(2033, 4, 1), row.ReviewBy);
        Assert.Null(standing.Reconcile(row, facts, "alder", now.AddDays(90), "discovery").Upsert);
    }
}
