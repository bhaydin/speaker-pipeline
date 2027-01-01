using SpeakerPipeline.Core;

namespace SpeakerPipeline.Core.Tests;

public class EditionReviewTests
{
    [Fact]
    public void Dismissing_spring_does_not_suppress_autumn_on_the_same_page()
    {
        var spring = new DateTimeOffset(2027, 4, 3, 9, 0, 0, TimeSpan.Zero);
        var sameDay = new DateTimeOffset(2027, 4, 3, 21, 0, 0, TimeSpan.FromHours(-5));
        var observed = spring.AddMonths(-3);
        var candidate = new EditionReview("https://example.org/summit", "page", "Summit 2027", "directory",
            spring, null, null, [], null, observed, observed, 1);
        var dismissed = candidate with { Resolution = "Dismiss", Command = "dismiss-spring" };

        Assert.True((candidate with { Start = spring.AddMonths(6) }).DifferentEdition(dismissed));
        Assert.False((candidate with { Start = sameDay }).DifferentEdition(dismissed));
        Assert.False((candidate with { Start = null }).DifferentEdition(dismissed));
        Assert.False(candidate.DifferentEdition(dismissed with { Start = null }));
    }
}
