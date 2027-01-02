using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

public static class ServiceCollectionExtensions
{
    private const string IngestHttpClientName = "discovery-ingest";

    public static IServiceCollection AddDiscoveryAgent(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<DiscoveryDiagnostics>();
        // Extraction chat client (keyed so it can coexist with the scoring client).
        services.AddDiscoveryChatClient(configuration);
        services.AddOptions<DiscoveryOptions>().ValidateOnStart();

        // Typed HttpClient for fetching watchlist pages; factory-managed lifetime.
        services.AddHttpClient<WatchlistSource>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0");
        }).ConfigurePrimaryHttpMessageHandler(PublicEventPage.CreateHandler).RemoveAllLoggers();
        services.AddTransient<ISourceAdapter>(sp => sp.GetRequiredService<WatchlistSource>());

        // Both the scheduled source and the health check resolve this selection.
        services.AddOptions<SearchOptions>()
            .Bind(configuration.GetSection(SearchOptions.SectionName));
        services.AddHttpClient<GoogleProgrammableSearchAdapter>(ConfigureSearchClient)
            .ConfigurePrimaryHttpMessageHandler(CreateSearchHandler).RemoveAllLoggers();
        services.AddHttpClient<TavilySearchAdapter>(ConfigureSearchClient)
            .ConfigurePrimaryHttpMessageHandler(CreateSearchHandler).RemoveAllLoggers();
        services.AddTransient<ISearchAdapter>(sp =>
            sp.GetRequiredService<IOptions<SearchOptions>>().Value.Provider?.Trim().ToLowerInvariant() switch
            {
                "googleprogrammablesearch" => sp.GetRequiredService<GoogleProgrammableSearchAdapter>(),
                "tavily" => sp.GetRequiredService<TavilySearchAdapter>(),
                _ => new UnsupportedSearchProvider(),
            });
        services.AddHttpClient<SearchSource>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0");
        }).ConfigurePrimaryHttpMessageHandler(PublicEventPage.CreateHandler).RemoveAllLoggers();
        services.AddTransient<ISourceAdapter>(sp => sp.GetRequiredService<SearchSource>());

        // confs.tech structured feed. Config-driven filters; no-ops when
        // ConfsTech:Enabled is false, so registering it is always safe. Maps JSON
        // straight to ExtractedEvent — no extraction model involved.
        services.TryAddSingleton(TimeProvider.System);
        var confsTech = configuration.GetSection(ConfsTechOptions.SectionName);
        services.AddOptions<ConfsTechOptions>()
            .Configure(options =>
            {
                // Configuration binding appends to initialized lists. Explicit topics replace the defaults.
                if (confsTech.GetSection(nameof(ConfsTechOptions.Topics)).Exists()) options.Topics.Clear();
            })
            .Bind(confsTech);
        services.AddHttpClient<ConfsTechSource>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0");
        });
        services.AddTransient<ISourceAdapter>(sp => sp.GetRequiredService<ConfsTechSource>());

        services.AddOptions<CommunityDaysOptions>().Bind(configuration.GetSection(CommunityDaysOptions.SectionName));
        services.AddHttpClient<CommunityDaysSource>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
        }).RemoveAllLoggers();
        services.AddTransient<ISourceAdapter>(sp => sp.GetRequiredService<CommunityDaysSource>());

        services.AddOptions<CallingAllPapersOptions>().Bind(configuration.GetSection(CallingAllPapersOptions.SectionName));
        services.AddHttpClient<CallingAllPapersSource>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
        }).RemoveAllLoggers();
        services.AddTransient<ISourceAdapter>(sp => sp.GetRequiredService<CallingAllPapersSource>());

        services.AddOptions<SessionizeGroupsOptions>().Bind(configuration.GetSection(SessionizeGroupsOptions.SectionName));
        services.AddHttpClient<SessionizeGroupsSource>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0");
        }).ConfigurePrimaryHttpMessageHandler(PublicEventPage.CreateHandler).RemoveAllLoggers();
        services.AddTransient<ISourceAdapter>(sp => sp.GetRequiredService<SessionizeGroupsSource>());

        services.AddHttpClient<TrackedCfpRechecks>(c => c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0"))
            .ConfigurePrimaryHttpMessageHandler(PublicEventPage.CreateHandler).RemoveAllLoggers();
        services.AddHttpClient<StandingOpportunitySource>(c => c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0"))
            .ConfigurePrimaryHttpMessageHandler(PublicEventPage.CreateHandler).RemoveAllLoggers();
        services.AddTransient(sp => new DiscoveryAgent(
            sp.GetRequiredKeyedService<IChatClient>(DiscoveryChatClientExtensions.DiscoveryClientKey),
            sp.GetRequiredService<ISpeakerPipelineApiClient>(),
            sp.GetServices<ISourceAdapter>(),
            sp.GetRequiredService<IOptions<DiscoveryOptions>>(),
            sp.GetRequiredService<IOptions<SearchOptions>>(),
            sp.GetRequiredService<ILogger<DiscoveryAgent>>(), sp.GetRequiredService<DiscoveryDiagnostics>(),
            sp.GetRequiredService<TrackedCfpRechecks>(), sp.GetRequiredService<TimeProvider>(),
            configuration.GetValue<bool>("Pipeline:OpportunitiesEnabled") ? sp.GetRequiredService<IOperationsApiClient>() : null,
            sp.GetRequiredService<StandingOpportunitySource>()));

        // Manual ingestion lane: shares the discovery extraction model + reconcile
        // primitives; fetches a single vouched-for URL at a lower floor.
        services.AddHttpClient(IngestHttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SpeakerPipeline-DiscoveryAgent/1.0");
        }).ConfigurePrimaryHttpMessageHandler(PublicEventPage.CreateHandler).RemoveAllLoggers();
        services.AddTransient<IEventIngestService>(sp => new EventIngestor(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(IngestHttpClientName),
            sp.GetRequiredKeyedService<IChatClient>(DiscoveryChatClientExtensions.DiscoveryClientKey),
            sp.GetRequiredService<ISpeakerPipelineApiClient>(),
            sp.GetRequiredService<IOptions<DiscoveryOptions>>(),
            sp.GetRequiredService<ILogger<EventIngestor>>()));

        return services;
    }

    private static void ConfigureSearchClient(HttpClient client) => client.Timeout = TimeSpan.FromSeconds(20);
    private static HttpMessageHandler CreateSearchHandler() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };

    private sealed class UnsupportedSearchProvider : ISearchAdapter
    {
        public Task<SearchQueryResult> SearchAsync(string query, int maxResults, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new SearchQueryResult([], "unsupported_provider", Attempted: false, StopRun: true));
        }
    }
}
