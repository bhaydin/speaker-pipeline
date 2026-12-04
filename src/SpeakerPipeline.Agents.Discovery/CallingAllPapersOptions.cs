namespace SpeakerPipeline.Agents.Discovery;

public sealed class CallingAllPapersOptions
{
    public const string SectionName = "CallingAllPapers";
    public bool Enabled { get; set; }
    public int MaxEventsPerRun { get; set; } = 25;
}
