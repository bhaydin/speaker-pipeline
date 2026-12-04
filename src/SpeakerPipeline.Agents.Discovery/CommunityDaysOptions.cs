namespace SpeakerPipeline.Agents.Discovery;

public sealed class CommunityDaysOptions
{
    public const string SectionName = "CommunityDays";
    public bool Enabled { get; set; }
    public int MaxQueriesPerRun { get; set; } = 6;
}
