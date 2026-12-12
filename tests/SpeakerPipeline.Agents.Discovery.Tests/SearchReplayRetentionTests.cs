using SpeakerPipeline.SearchReplay;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class SearchReplayRetentionTests
{
    [Fact]
    public void Losing_an_unfamiliar_baseline_verified_edition_counts_as_a_loss()
    {
        var losses = Replay.CountLosses(["familiar"], ["familiar"],
            ["familiar", "new-baseline"], ["familiar"]);

        Assert.Equal(1, losses);
    }

    [Fact]
    public void Missing_both_check_and_verification_counts_only_once()
    {
        var losses = Replay.CountLosses(["familiar"], [], ["familiar"], []);

        Assert.Equal(1, losses);
    }

    [Fact]
    public void Retained_checks_and_baseline_verified_editions_have_no_losses()
    {
        var losses = Replay.CountLosses(["familiar"], ["familiar"],
            ["familiar", "new-baseline"], ["familiar", "new-baseline"]);

        Assert.Equal(0, losses);
    }
}
