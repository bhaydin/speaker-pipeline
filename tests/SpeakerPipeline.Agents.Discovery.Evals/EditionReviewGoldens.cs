using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Evals;

public sealed class EditionReviewGoldens
{
    private static EventRecord Prior(string name, string slug) => new()
    {
        Name = name, Slug = slug, Category = EventCategory.Monitor,
        Priority = Priority.Low, EventType = EventType.Conference
    };

    [Theory]
    [InlineData("Alder Data Days", false, EditionMatchKind.NeedsReview, 1)]
    [InlineData("Alder Data Summit 2031", false, EditionMatchKind.New, 0)]
    [InlineData("Alder Data Days 2031", true, EditionMatchKind.NeedsReview, 2)]
    public void A_new_page_never_silently_selects_an_ambiguous_edition(string prior, bool duplicate,
        EditionMatchKind expected, int count)
    {
        var rows = new List<EventRecord> { Prior(prior, "alder-original") };
        if (duplicate) rows.Add(Prior(prior, "alder-manual"));
        var extracted = new ExtractedEvent
        {
            IsEvent = true, EventName = "Alder Data Days 2031", Confidence = 9,
            EventStartDate = new DateTimeOffset(2031, 5, 5, 0, 0, 0, TimeSpan.Zero)
        };
        var candidate = extracted.Edition("https://alder.example.test/2031/call");
        var result = EditionResolver.Resolve(candidate, rows);
        Assert.Equal(expected, result.Kind);
        Assert.Equal(count, result.Candidates.Count);
        if (expected == EditionMatchKind.NeedsReview) Assert.Null(result.Slug);
    }
}
