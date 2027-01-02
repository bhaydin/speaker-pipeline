using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Attributes outcomes to the first publisher even after an organizer page refresh.</summary>
internal sealed class DiscoverySourceMetrics
{
    private readonly Dictionary<string, long> _metrics = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, long> Metrics => _metrics;

    public void RecordWrite(EventRecord row, string operation) => Increment($"{operation} from {Publisher(row)}");

    public void ObserveBoard(IReadOnlyList<OpportunityRecord> board, DateTimeOffset now)
    {
        // An empty observation supersedes previous inventory. An unavailable board emits no snapshot.
        if (board.Count == 0) _metrics["source inventory empty"] = 1;
        foreach (var group in board.GroupBy(o => Publisher(o.Event)))
        {
            long eligible = 0, earlyDeclines = 0, declines = 0;
            foreach (var item in group)
            {
                if (item.FirstOwnerDeclinedAtUtc <= now) declines++;
                // Measure only cohorts with a full observation window. No inferred dates for old imports.
                if (item.Event.DiscoveryFirstSeenUtc is not { } first || first > now.AddDays(-14)) continue;
                eligible++;
                if (item.FirstOwnerDeclinedAtUtc >= first && item.FirstOwnerDeclinedAtUtc <= first.AddDays(14)) earlyDeclines++;
            }
            _metrics[$"owner declined from {group.Key}"] = declines;
            _metrics[$"eligible 14d from {group.Key}"] = eligible;
            _metrics[$"declined 14d from {group.Key}"] = earlyDeclines;
            if (eligible > 0) _metrics[$"decline basis points 14d from {group.Key}"] = earlyDeclines * 10000 / eligible;
        }
    }

    private static string Publisher(EventRecord row)
    {
        // Keep arbitrary imported labels, including private URLs, out of run metric keys.
        var source = row.DiscoverySource ?? row.DiscoveryDirectory ?? row.SourceSeenOn?.ToString();
        return source is "Search" or "Standing" || source is not null && Enum.IsDefined(typeof(SourceSeenOn), source) ? source! : "unknown";
    }

    private void Increment(string key) => _metrics[key] = _metrics.GetValueOrDefault(key) + 1;
}
