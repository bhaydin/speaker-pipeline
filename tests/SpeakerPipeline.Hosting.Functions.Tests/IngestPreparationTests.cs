using SpeakerPipeline.Hosting.Functions.Functions;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public class IngestPreparationTests
{
    [Theory]
    [InlineData("ingest", null, "apply")]
    [InlineData("ingest", "prepare", "prepare")]
    [InlineData("ingest/prepare", null, "prepare")]
    [InlineData("ingest/prepare", "prepare", "prepare")]
    [InlineData("ingest/prepare", "apply", null)]
    [InlineData("ingest/other", null, null)]
    [InlineData("ingest", "other", null)]
    public void Prepare_subroute_never_dispatches_an_apply(string path, string? mode, string? expected)
    {
        Assert.Equal(expected, IngestHttpTrigger.ResolveOperation(new Uri($"https://agents.example.test/api/discovery/{path}"), mode));
    }
}
