using SpeakerPipeline.Core;

namespace SpeakerPipeline.Notifications;

/// <summary>One independent streak per source. A valid empty response breaks a failure streak.</summary>
internal sealed record SourceHealth(int Failures, int Empty, bool HasProduced, string LastRun, string? Alert)
{
    internal static readonly (string Adapter, string Source)[] Sources =
    [
        ("SearchSource", "search"), ("WatchlistSource", "watchlist"), ("ConfsTechSource", "confs.tech"),
        ("SessionizeGroupsSource", "sessionize-groups"), ("CallingAllPapersSource", "calling-all-papers"),
        ("CommunityDaysSource", "community-days"),
    ];

    public static SourceHealth Observe(SourceHealth? previous, string runId, bool failed, long count, int emptyLimit)
    {
        if (previous?.LastRun == runId) return previous;
        var errors = failed ? (previous?.Failures ?? 0) + 1 : 0;
        var empty = !failed && count == 0 && previous?.HasProduced == true ? previous.Empty + 1 : 0;
        return new(errors, empty, count > 0 || previous?.HasProduced == true, runId,
            errors >= 3 ? "failed" : empty >= Math.Max(1, emptyLimit) ? "no_yield" : null);
    }

    public const string EmptyInventory = "source inventory empty";

    public static bool IsSourceSnapshot(string key) =>
        key == EmptyInventory ||
        key.StartsWith("owner declined from ", StringComparison.Ordinal) ||
        key.StartsWith("eligible 14d from ", StringComparison.Ordinal) ||
        key.StartsWith("declined 14d from ", StringComparison.Ordinal) ||
        key.StartsWith("decline basis points 14d from ", StringComparison.Ordinal);

    public static bool Gauge(string key) => DeadlineCoverage.IsSnapshot(key) || key == "pending edition reviews" ||
        IsSourceSnapshot(key)
        || key.StartsWith("failure streak ", StringComparison.Ordinal) || key.StartsWith("empty streak ", StringComparison.Ordinal);
}
