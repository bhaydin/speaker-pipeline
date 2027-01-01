using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Scoped to an invocation. Contains only stable codes, never URLs or provider response bodies.</summary>
public sealed class DiscoveryDiagnostics
{
    private readonly List<RunIssue> _issues = [];
    private readonly Dictionary<string, int> _shortlistSkips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _attemptedReads = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, long> AttemptedReads => _attemptedReads;
    public void CountReadAttempt(string source)
    {
        var key = "attempted reads " + source;
        _attemptedReads[key] = _attemptedReads.GetValueOrDefault(key) + 1;
    }
    private readonly Dictionary<string, long> _successfulReads = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, long> SuccessfulReads => _successfulReads;
    public void CountSuccessfulRead(string source)
    {
        var key = "successful reads " + source;
        _successfulReads[key] = _successfulReads.GetValueOrDefault(key) + 1;
    }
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
        _attemptedReads.Clear();
        _successfulReads.Clear();
        SearchAttempts = 0;
        SearchEmptyQueries = 0;
        SearchHitQueries = 0;
    }
}
