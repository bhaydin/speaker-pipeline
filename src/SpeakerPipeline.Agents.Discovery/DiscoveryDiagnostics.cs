using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Scoped to an invocation. Contains only stable codes, never URLs or provider response bodies.</summary>
public sealed class DiscoveryDiagnostics
{
    private readonly List<RunIssue> _issues = [];
    private readonly Dictionary<string, int> _shortlistSkips = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, int> ShortlistSkips => _shortlistSkips;
    public int SearchAttempts { get; private set; }
    public int SearchEmptyQueries { get; private set; }
    public int SearchHitQueries { get; private set; }
    public void CountSearchAttempt() => SearchAttempts++;
    public void CountSearchSuccess(int hits)
    {
        if (hits == 0) SearchEmptyQueries++;
        else SearchHitQueries++;
    }
    public void BudgetSkipped(string source, int count)
    {
        if (count <= 0) return;
        _shortlistSkips[source] = _shortlistSkips.GetValueOrDefault(source) + count;
    }
    public void Add(string source, string code) => _issues.Add(new(code, source));
    public IReadOnlyList<RunIssue> Snapshot() => _issues.GroupBy(i => (i.Source, i.Code))
        .Select(g => new RunIssue(g.Key.Code, g.Key.Source, g.Sum(i => i.Count))).ToArray();
    public void Reset()
    {
        _issues.Clear();
        _shortlistSkips.Clear();
        SearchAttempts = 0;
        SearchEmptyQueries = 0;
        SearchHitQueries = 0;
    }
}
