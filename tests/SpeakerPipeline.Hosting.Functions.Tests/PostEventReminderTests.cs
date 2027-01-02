using SpeakerPipeline.Core;
using SpeakerPipeline.Hosting.Functions.Functions;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public sealed class PostEventReminderTests
{
    [Fact]
    public void Only_unambiguous_completed_deliveries_clear_pending_outcomes()
    {
        var end = DateTimeOffset.Parse("2033-03-10T00:00Z");
        var item = new OpportunityRecord
        {
            UserStatus = OpportunityStatus.Accepted,
            Event = new() { Name = "Pine 2033", Slug = "pine", EventType = EventType.Conference,
                Category = EventCategory.Monitor, Priority = Priority.Low, EventDateStart = end }
        };
        Assert.True(PipelineRuns.NeedsOutcome(item, DateOnly.FromDateTime(end.AddDays(1).Date)));
        var delivery = new CatalogDelivery { DeliveryId = "one", EventName = "Pine", Status = "completed",
            Date = end, DatePrecision = "day", Source = new("demo", "sample", "abc", "def") };
        var catalog = new CatalogSnapshot { Deliveries = [delivery] };
        Assert.Contains(item.Slug, PipelineRuns.ConfirmedDeliveries([item], catalog, end.AddDays(1)));
        var other = item with { Event = item.Event with { Slug = "other" } };
        Assert.Empty(PipelineRuns.ConfirmedDeliveries([item, other], catalog, end.AddDays(1)));
        Assert.Empty(PipelineRuns.ConfirmedDeliveries([item], catalog with
            { Deliveries = [delivery with { Status = "planned" }] }, end.AddDays(1)));
        Assert.Empty(PipelineRuns.ConfirmedDeliveries([item], catalog with
            { Issues = [new("DuplicateDeliveryId", "one", "duplicate")] }, end.AddDays(1)));
    }

    [Theory]
    [InlineData(OpportunityStatus.Monitor, SubmissionStatus.Accepted, true)]
    [InlineData(OpportunityStatus.Monitor, SubmissionStatus.Submitted, true)]
    [InlineData(OpportunityStatus.Monitor, SubmissionStatus.InReview, true)]
    [InlineData(OpportunityStatus.Monitor, SubmissionStatus.Rejected, false)]
    [InlineData(OpportunityStatus.Monitor, SubmissionStatus.Withdrawn, false)]
    [InlineData(OpportunityStatus.Delivered, SubmissionStatus.Accepted, false)]
    [InlineData(OpportunityStatus.Dropped, SubmissionStatus.Submitted, false)]
    [InlineData(OpportunityStatus.NotPursuing, SubmissionStatus.InReview, false)]
    [InlineData(OpportunityStatus.Rejected, SubmissionStatus.Accepted, false)]
    [InlineData(OpportunityStatus.Outreach, null, true)]
    [InlineData(OpportunityStatus.Drafting, null, true)]
    [InlineData(OpportunityStatus.Accepted, null, true)]
    [InlineData(null, SubmissionStatus.InReview, true)]
    [InlineData(null, null, false)]
    public void Only_unresolved_engagements_need_confirmation_after_the_last_event_day(
        OpportunityStatus? owner, SubmissionStatus? recorded, bool expected)
    {
        var end = DateTimeOffset.Parse("2033-03-10T00:00Z");
        var item = new OpportunityRecord
        {
            UserStatus = owner, RecordedSubmissionStatus = recorded, SystemVerdict = Recommendation.Outreach,
            Event = new() { Name = "Pine", Slug = "pine", EventType = EventType.Conference,
                Category = EventCategory.Monitor, Priority = Priority.Low, EventDateStart = end.AddDays(-2), EventDateEnd = end }
        };
        var day = DateOnly.FromDateTime(end.Date);
        Assert.False(PipelineRuns.NeedsOutcome(item, day));
        Assert.Equal(expected, PipelineRuns.NeedsOutcome(item, day.AddDays(1)));
    }
}
