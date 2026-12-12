using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Client;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.SearchReplay;

internal sealed record Archive(int MaxTargets, int MaxRechecks, string[] FamiliarOrganizers, Day[] Days,
    int MaxQueries = 10, int MaxResults = 10);
internal sealed record Day(DateOnly Date, OpportunityRecord[] Inventory, Page[] Pages, int[] Watchlist,
    FeedLead[] Feeds, QueryCapture[] Tavily, Truth[] Truth);
internal sealed record FeedLead(int Page, SourceSeenOn Source, ExtractedEvent? Structured, string? GroupName = null,
    int? ListingPage = null);
internal sealed record QueryCapture(int HttpStatus, int[] Pages);
internal sealed record Truth(string Edition, string Organizer, bool Open, CfpDeadlinePrecision Precision, DateTimeOffset? Deadline);
internal sealed record Page(int Host, int Path, string? Edition, ExtractedEvent Extraction,
    bool StatusQuoteMatched, bool DeadlineQuoteMatched, int HttpStatus = 200, bool IsSessionize = false, bool HostedCallForm = false,
    bool IsHomepage = false, int? PathYear = null, CfpDeadlinePrecision? QuoteShape = null, DateTimeOffset? QuoteDate = null)
{
    private string YearSuffix => PathYear is null ? "" : $"-{PathYear}";
    [JsonIgnore] public string Url => IsSessionize ? $"https://sessionize.com/replay-{Host}-{Path}{YearSuffix}"
        : IsHomepage ? $"https://h{Host}.example.test/" : $"https://h{Host}.example.test/{Path}{YearSuffix}";
    // Reconstruct syntax using independently captured structural facts. A modeled time cannot upgrade a date-only quote.
    private string Cutoff => (QuoteShape, QuoteDate) switch
    {
        (CfpDeadlinePrecision.DateOnly, { } date) => date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture),
        (CfpDeadlinePrecision.ZonedTime, { } time) => time.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
        (CfpDeadlinePrecision.Rolling, null) => "Rolling submissions",
        (CfpDeadlinePrecision.Unknown, null) => "Submission cutoff pending",
        _ when !DeadlineQuoteMatched => "No quoted cutoff",
        _ => throw new InvalidDataException(),
    };
    // Only opaque page identifiers and fixed text can reach the local chat stub.
    [JsonIgnore] public string Text => (HostedCallForm ? "Fixture: Call for Speakers @ Sessionize.com. Call opens at. Call closes at. " : "") +
        $"Page {Host}/{Path}. " +
        (StatusQuoteMatched ? "Status observation present. " : "") +
        (DeadlineQuoteMatched ? Cutoff : "");
    [JsonIgnore] public ExtractedEvent Output => Extraction with
    {
        CfpEvidenceText = "Status observation present.",
        DeadlineText = Cutoff,
    };
    public void Validate()
    {
        if (Host < 0 || Path < 0 || Host is >= 1900 and <= 2099 || Path is >= 1900 and <= 2099
            || IsHomepage && (IsSessionize || PathYear.HasValue) || HostedCallForm && !IsSessionize
            || PathYear is < 1900 or > 2099 || HttpStatus is < 100 or > 599) throw new InvalidDataException();
        _ = Cutoff;
    }
}

internal sealed record Outcome(IReadOnlyList<EventRecord> Writes, int Attempts, int Extractions, IReadOnlySet<string> CheckedEditions);

internal static class Replay
{
    internal static int CountLosses(IEnumerable<string> familiarChecked, IEnumerable<string> combinedChecked,
        IEnumerable<string> baselineVerified, IEnumerable<string> combinedVerified) =>
        familiarChecked.Except(combinedChecked).Union(baselineVerified.Except(combinedVerified)).Count();

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<Outcome> RunAsync(Day day, Archive archive, bool searchEnabled)
    {
        var clock = new FrozenClock(day.Date);
        var diagnostics = new DiscoveryDiagnostics();
        var discovery = Options.Create(new DiscoveryOptions
        {
            Watchlist = day.Watchlist.Select(id => new WatchTarget { Url = day.Pages[id].Url, Source = SourceSeenOn.Direct }).ToList(),
            MaxTargetsPerRun = archive.MaxTargets, MaxCfpRechecksPerRun = archive.MaxRechecks,
        });
        var search = Options.Create(new SearchOptions
        {
            Enabled = searchEnabled, Provider = "Tavily", TavilyApiKey = "offline-placeholder",
            MaxQueriesPerRun = archive.MaxQueries, MaxResultsPerQuery = archive.MaxResults,
            Queries = day.Tavily.Select((_, i) => $"public conference call for proposals {i}").ToList(),
        });
        var writes = new List<EventRecord>();
        using var board = new HttpClient(new MemoryHandler(async request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/opportunities")
                return JsonResponse(day.Inventory);
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/events")
                return JsonResponse(day.Inventory.Select(OpportunityMapping.Project));
            if (request.Method != HttpMethod.Put || !request.RequestUri!.AbsolutePath.StartsWith("/v1/events/", StringComparison.Ordinal))
                throw new InvalidDataException();
            var row = await request.Content!.ReadFromJsonAsync<EventRecord>(Json) ?? throw new InvalidDataException();
            writes.Add(row);
            return JsonResponse(row);
        })) { BaseAddress = new Uri("https://board.invalid") };
        var pages = day.Pages.ToDictionary(p => p.Url);
        var missingCapture = false;
        using var web = new HttpClient(new MemoryHandler(request =>
        {
            if (!pages.TryGetValue(request.RequestUri!.AbsoluteUri, out var page))
            {
                missingCapture = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)page.HttpStatus) { Content = new StringContent(page.Text) });
        }));
        int attempts = 0;
        using var provider = new HttpClient(new MemoryHandler(request =>
        {
            if (request.Method != HttpMethod.Post || request.RequestUri!.AbsoluteUri != "https://api.tavily.com/search")
                throw new InvalidDataException();
            var response = day.Tavily[attempts++];
            return Task.FromResult(JsonResponse(new
            {
                results = response.Pages.Select(i => new { url = day.Pages[i].Url, title = "Conference", content = "Public call" }),
            }, response.HttpStatus));
        }));
        var chat = new RecordedChat(pages);
        var feeds = day.Feeds.Select(f =>
        {
            var page = day.Pages[f.Page];
            return f.Structured is { } facts
                ? DiscoveryCandidate.ForExtracted(page.Url, f.Source, facts,
                    listingUrl: f.ListingPage is { } listing ? day.Pages[listing].Url : null)
                : DiscoveryCandidate.ForPage(new SourcePage(page.Url, f.Source, page.Text)) with { GroupName = f.GroupName };
        }).ToArray();
        var sources = new ISourceAdapter[]
        {
            new WatchlistSource(web, discovery, NullLogger<WatchlistSource>.Instance, diagnostics),
            new SearchSource(web, new TavilySearchAdapter(provider, search, clock), search, NullLogger<SearchSource>.Instance, diagnostics),
            new CapturedFeed(feeds),
        };
        var agent = new DiscoveryAgent(chat, new SpeakerPipelineApiClient(board, NullLogger<SpeakerPipelineApiClient>.Instance),
            sources, discovery, search, NullLogger<DiscoveryAgent>.Instance, diagnostics,
            new TrackedCfpRechecks(web, new OpportunityApiClient(board)), clock);
        await agent.RunAsync();
        if (missingCapture || chat.MissingCapture) throw new InvalidDataException();
        return new(writes, attempts, chat.Calls, chat.CheckedEditions);
    }

    internal static DateTimeOffset AsOf(DateOnly date) => new(date.ToDateTime(new TimeOnly(5, 0)), TimeSpan.Zero);

    private static HttpResponseMessage JsonResponse<T>(T value, int status = 200) =>
        new((HttpStatusCode)status) { Content = JsonContent.Create(value, options: Json) };

    private sealed class FrozenClock(DateOnly date) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => AsOf(date);
    }

    private sealed class CapturedFeed(DiscoveryCandidate[] candidates) : ISourceAdapter
    {
        public Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DiscoveryCandidate>>(candidates);
    }

    private sealed class MemoryHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request);
    }

    private sealed class RecordedChat(Dictionary<string, Page> pages) : IChatClient
    {
        public int Calls { get; private set; }
        public HashSet<string> CheckedEditions { get; } = [];
        public bool MissingCapture { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            Calls++;
            var url = messages.Last().Text.Split('\n').FirstOrDefault(line => line.StartsWith("URL: ", StringComparison.Ordinal))?[5..].Trim();
            if (url is null || !pages.TryGetValue(url, out var page))
            {
                MissingCapture = true;
                throw new InvalidDataException();
            }
            if (page.Edition is not null) CheckedEditions.Add(page.Edition);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(page.Output, Json))));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
