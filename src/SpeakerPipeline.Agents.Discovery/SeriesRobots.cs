using System.Net;
using System.Text.RegularExpressions;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>One bounded robots lookup per probe origin per run. Redirects must stay on the checked origin.</summary>
internal sealed class SeriesRobots(HttpClient http)
{
    private readonly Dictionary<string, Func<Uri, bool>> _origins = new(StringComparer.OrdinalIgnoreCase);

    public async Task<Func<Uri, bool>> ForOriginAsync(Uri url, CancellationToken ct)
    {
        PublicEventPage.Validate(url);
        var origin = url.GetLeftPart(UriPartial.Authority);
        if (_origins.TryGetValue(origin, out var cached)) return cached;
        bool SameOrigin(Uri target) => string.Equals(target.GetLeftPart(UriPartial.Authority), origin, StringComparison.OrdinalIgnoreCase);
        _origins[origin] = _ => false;
        try
        {
            var (_, content) = await PublicEventPage.FetchAsync(http, new Uri(url, "/robots.txt"), ct, SameOrigin);
            var rules = Rules(content);
            return _origins[origin] = target => SameOrigin(target) && rules(target.PathAndQuery);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return _origins[origin] = SameOrigin;
        }
    }

    internal static Func<string, bool> Rules(string text)
    {
        var groups = new List<(int Specificity, bool Allow, string Pattern)>();
        var hasRules = false;
        int specificity = -1;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#', 2)[0];
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            if (key == "user-agent")
            {
                if (hasRules) specificity = -1;
                hasRules = false;
                if (value == "*") specificity = Math.Max(0, specificity);
                else if (value.Length > 0 && "SpeakerPipeline-DiscoveryAgent".Contains(value, StringComparison.OrdinalIgnoreCase))
                    specificity = Math.Max(value.Length, specificity);
            }
            else if (key is "allow" or "disallow")
            {
                hasRules = true;
                if (specificity >= 0 && value.Length > 0) groups.Add((specificity, key == "allow", value));
            }
        }
        var best = groups.Count == 0 ? -1 : groups.Max(g => g.Specificity);
        var applicable = groups.Where(g => g.Specificity == best).OrderByDescending(g => g.Pattern.Length)
            .ThenByDescending(g => g.Allow).ToArray();
        return path =>
        {
            foreach (var rule in applicable)
            {
                var pattern = rule.Pattern;
                if (!pattern.Contains('*') && !pattern.EndsWith('$'))
                {
                    if (path.StartsWith(pattern, StringComparison.Ordinal)) return rule.Allow;
                    continue;
                }
                if (pattern.Length > 1024) return false;
                var anchored = pattern.EndsWith('$');
                var expression = Regex.Escape(anchored ? pattern[..^1] : pattern).Replace(@"\*", ".*", StringComparison.Ordinal);
                try
                {
                    if (Regex.IsMatch(path, "^" + expression + (anchored ? "$" : ""), RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(50))) return rule.Allow;
                }
                catch (RegexMatchTimeoutException) { return false; }
            }
            return true;
        };
    }
}
