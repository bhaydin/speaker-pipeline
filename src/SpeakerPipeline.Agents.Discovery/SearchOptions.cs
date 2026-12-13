namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// Configuration bound from the "Search" section — targeted query-based
/// discovery through Google Programmable Search or Tavily Basic.
/// </summary>
public sealed class SearchOptions
{
    public const string SectionName = "Search";

    /// <summary>Master switch for both discovery and the protected provider check.</summary>
    public bool Enabled { get; set; }

    /// <summary>When enabled, reserve provider access for the protected check.</summary>
    public bool CheckOnly { get; set; }

    internal bool RunDuringDiscovery => Enabled && !CheckOnly;

    /// <summary>Selects the concrete adapter, e.g. "GoogleProgrammableSearch".</summary>
    public string Provider { get; set; } = "GoogleProgrammableSearch";

    public string Endpoint { get; set; } = "https://www.googleapis.com/customsearch/v1";

    /// <summary>Google Programmable Search API key.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Bearer credential used only for Tavily search requests.</summary>
    public string? TavilyApiKey { get; set; }

    /// <summary>Programmable Search Engine ID (Google "cx").</summary>
    public string? Cx { get; set; }

    public int MaxResultsPerQuery { get; set; } = 10;

    public int MaxQueriesPerRun { get; set; } = 10;

    /// <summary>
    /// Google dateRestrict duration (e.g. <c>d7</c>, <c>w2</c>, <c>m2</c>, <c>y1</c>).
    /// Tavily translates it to a publication-date window and retains undated pages.
    /// Null or empty disables the restriction.
    /// </summary>
    public string? DateRestrict { get; set; } = "m2";

    /// <summary>Extraction-confidence floor for search candidates (0–1); higher than the watchlist since search is noisier.</summary>
    public double MinCandidateConfidence { get; set; } = 0.65;

    /// <summary>Whether to honor robots directives when fetching candidate pages (not yet enforced; reserved for future robots.txt parsing).</summary>
    public bool RespectRobots { get; set; } = true;

    /// <summary>Targeted queries, e.g. site:sessionize.com "Call for Speakers" "Azure".</summary>
    public List<string> Queries { get; set; } = [];

    /// <summary>Nonblank configured queries within this run's budget.</summary>
    public IEnumerable<string> QueriesForRun() =>
        Queries.Where(query => !string.IsNullOrWhiteSpace(query)).Take(MaxQueriesPerRun);

    /// <summary><see cref="MinCandidateConfidence"/> mapped to the extractor's 0–10 scale.</summary>
    public int MinConfidenceScore => (int)Math.Ceiling(Math.Clamp(MinCandidateConfidence, 0, 1) * 10);
}
