using SpeakerPipeline.Core;
using SpeakerPipeline.Hosting.Functions.Functions;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public sealed class PostEventReminderTests
{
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
