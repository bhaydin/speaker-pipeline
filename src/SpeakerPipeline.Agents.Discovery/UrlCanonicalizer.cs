using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// Canonicalizes candidate URLs so the same page discovered by different queries
/// (or with different tracking parameters) dedupes to one entry, and identifies
/// which source a URL belongs to.
/// </summary>
internal static class UrlCanonicalizer
{
    /// <summary>
    /// Preserve event-identifying query parameters when deduplicating pages.
    /// </summary>
    public static string Canonicalize(string? url) => EditionResolver.PageKey(url) ?? string.Empty;

    public static bool IsSessionize(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host is "sessionize.com" || host.EndsWith(".sessionize.com", StringComparison.Ordinal);
    }

    /// <summary>Checks the native event submission form using its page title and both publishing controls.</summary>
    internal static bool IsHostedSessionizeCall(Uri uri, string text)
    {
        if (uri.Scheme != "https" || uri.IdnHost != "sessionize.com" || uri.Segments.Length != 2) return false;
        var title = text.IndexOf(": Call for Speakers @ Sessionize.com", StringComparison.OrdinalIgnoreCase);
        return title is > 0 and < 250 && text.Contains("Call opens at", StringComparison.OrdinalIgnoreCase)
            && text.Contains("Call closes at", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Maps a URL to the tracker's source enum (Sessionize vs a direct/official page).</summary>
    public static SourceSeenOn InferSource(string? url) =>
        IsSessionize(url) ? SourceSeenOn.Sessionize : SourceSeenOn.Direct;
}
