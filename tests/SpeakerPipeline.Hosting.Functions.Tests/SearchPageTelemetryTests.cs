using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;
using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Hosting.Functions.Observability;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public sealed class SearchPageTelemetryTests
{
    [Fact]
    public async Task Result_page_and_redirect_are_fetched_without_exporting_their_urls()
    {
        const string result = "https://discovered.example.test/call";
        const string destination = "https://delegated.example.test/proposals";
        const string control = "https://control.example.test/ok";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Search:Enabled"] = "true", ["Search:Queries:0"] = "public technology call for speakers",
        }).Build();
        using var probe = new ActivitySource(nameof(SearchPageTelemetryTests));
        var recorded = new RecordedRequests(probe);
        var fetched = new List<string>();
        var services = new ServiceCollection().AddLogging().AddFunctionsObservability(config, false).AddDiscoveryAgent(config);
        services.AddOpenTelemetry().WithTracing(builder => builder.AddSource(probe.Name).AddProcessor(recorded));
        services.AddSingleton<ISearchAdapter>(new Lead(result));
        foreach (var client in new[] { nameof(SearchSource), "control" })
            services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => new Transport(probe, request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                fetched.Add(url);
                return url == result ? new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(destination) } } :
                    new(HttpStatusCode.OK) { Content = new StringContent("Organizer page") };
            }));
        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<TracerProvider>();
        using var scope = provider.CreateScope();
        var candidate = Assert.Single(await scope.ServiceProvider.GetRequiredService<SearchSource>().FetchAsync());
        using var otherClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient("control");
        using var response = await otherClient.GetAsync(control);

        Assert.Equal(destination, candidate.Url);
        Assert.Equal([result, destination, control], fetched);
        Assert.Equal([control], recorded.Urls);
    }

    private sealed class Lead(string url) : ISearchAdapter
    {
        public Task<SearchQueryResult> SearchAsync(string query, int maxResults, CancellationToken ct = default) =>
            Task.FromResult(new SearchQueryResult([new SearchHit(url, null, null, query)]));
    }

    private sealed class Transport(ActivitySource probe, Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var activity = probe.StartActivity("GET", ActivityKind.Client);
            activity?.SetTag("url.full", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class RecordedRequests(ActivitySource probe) : BaseProcessor<Activity>
    {
        public List<string> Urls { get; } = [];
        public override void OnEnd(Activity activity)
        {
            if (activity.Source == probe && activity.GetTagItem("url.full") is string url) Urls.Add(url);
        }
    }
}
