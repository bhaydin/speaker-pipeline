namespace SpeakerPipeline.Notifications.Tests;

public sealed class SourceHealthTests
{
    [Fact]
    public void Failures_alert_at_three_and_valid_empty_results_are_a_separate_streak()
    {
        var prior = SourceHealth.Observe(null, "successful", false, 1, 2);
        for (var i = 1; i <= 4; i++)
        {
            prior = SourceHealth.Observe(prior, i.ToString(), true, 0, 2);
            Assert.Equal(i < 3 ? null : "failed", prior.Alert);
            Assert.Same(prior, SourceHealth.Observe(prior, i.ToString(), true, 0, 2));
        }
        var empty = SourceHealth.Observe(prior, "empty", false, 0, 2);
        Assert.Null(empty.Alert);
        Assert.Equal(0, empty.Failures);
        Assert.Equal("no_yield", SourceHealth.Observe(empty, "another", false, 0, 2).Alert);
        Assert.Null(SourceHealth.Observe(null, "cold", false, 0, 1).Alert);
    }
}
