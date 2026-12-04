using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Evals;

public class SeriesCallGoldens
{
    private const string Url = "https://sessionize.com/synthetic-pine-group";
    private static readonly DateTimeOffset December = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private const string Output = """
        {"isEvent":true,"eventName":"Synthetic Pine Group","eventType":"UserGroup","cfpStatus":"Open",
        "cfpUrl":"https://sessionize.com/synthetic-pine-group","isOrganizerPage":false,
        "cfpEvidenceText":"Accepting proposals","cfpDeadline":"2027-07-01T04:59:00Z",
        "deadlineText":"June 30 at 11:59 p.m. Central","deadlinePrecision":"ZonedTime","confidence":9}
        """;
    private const string Html = """
        <title>Synthetic Pine Group: Call for Speakers @ Sessionize.com</title>
        <p>Accepting proposals. Call opens at December 1. Call closes at June 30 at 11:59 p.m. Central.</p>
        <p>Planned future dates 16 Dec 2026, 27 Jan 2027. Dates are tentative.</p>
        """;

    [Fact]
    public void Same_series_across_new_year_keeps_meetings_separate_from_the_submission_cutoff()
    {
        var page = new SourcePage(Url, SourceSeenOn.Sessionize, WatchlistSource.Normalize(Html));
        var call = DiscoveryAgent.ParseExtracted(Output);
        var identity = DiscoveryAgent.ResolveGroupCall(call, Url, []);
        var first = DiscoveryAgent.Reconcile(null, call, identity.Slug!, page.Source, December, "discovery",
            page: page, seriesSchedule: SessionizeGroupsSource.DescribeSchedule(page, December)).Upsert!;
        Assert.True(CfpAvailability.IsConfirmedOpen(first, December));
        Assert.Equal(new CfpSeriesSchedule(new(2026, 12, 16), true), first.CfpEvidence!.SeriesSchedule);
        var january = December.AddMonths(1);
        var match = DiscoveryAgent.ResolveGroupCall(call, Url, [first]);
        Assert.Equal(first.Slug, match.Slug);
        var second = DiscoveryAgent.Reconcile(first, call, match.Slug!, page.Source, january, "discovery",
            page: page, seriesSchedule: SessionizeGroupsSource.DescribeSchedule(page, january)).Upsert!;
        Assert.Equal(new CfpSeriesSchedule(new(2027, 1, 27), true), second.CfpEvidence!.SeriesSchedule);
        Assert.Null(second.EventDateStart);
        Assert.Null(second.EventDateEnd);
        Assert.Equal(first.CfpDeadline, second.CfpDeadline);
        Assert.Equal("June 30 at 11:59 p.m. Central", second.CfpEvidence.DeadlineText);

        var directory = call with { DeadlinePrecision = CfpDeadlinePrecision.DateOnly,
            CfpDeadline = new DateTimeOffset(2027, 6, 30, 0, 0, 0, TimeSpan.Zero) };
        var again = DiscoveryAgent.Reconcile(second, directory, second.Slug, SourceSeenOn.CallingAllPapers,
            january, "discovery", listingUrl: "https://example.test/directory");
        Assert.True(CfpAvailability.IsConfirmedOpen(again.Upsert ?? second, january));
    }

    [Theory]
    [InlineData("https://example.test/synthetic-pine-group", Url)]
    [InlineData(Url, "https://sessionize.com/different-synthetic-group")]
    public void Copied_submission_text_requires_the_matching_hosted_call(string pageUrl, string cfpUrl)
    {
        var page = new SourcePage(pageUrl, SourceSeenOn.Direct, WatchlistSource.Normalize(Html));
        var call = DiscoveryAgent.ParseExtracted(Output) with { CfpUrl = cfpUrl };
        var record = DiscoveryAgent.Reconcile(null, call, "synthetic-pine-group", page.Source, December,
            "discovery", page: page).Upsert!;
        Assert.False(CfpAvailability.IsConfirmedOpen(record, December));
    }
}
