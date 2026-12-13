using System.Net;
using System.Net.Http.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Client;
using SpeakerPipeline.Core;
using SpeakerPipeline.Hosting.Functions.Functions;
using SpeakerPipeline.Notifications;

namespace SpeakerPipeline.Hosting.Functions.Tests;

public sealed class DiscoveryRunMetricsTests
{
    [Theory]
    [InlineData(true, "timeout", 10, 7, 2)]
    [InlineData(true, "http_403", 2, 0, 1)]
    [InlineData(false, "budget_exhausted", 2, 0, 1)]
    public async Task Discovery_persists_trigger_and_sanitized_provider_outcomes(
        bool scheduled, string issue, int attempts, int empty, int failureCount)
    {
        var clock = new BudgetClock();
        var handler = new FixtureHttp(issue, clock);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://pipeline.example.test/") };
        var api = new SpeakerPipelineApiClient(http, NullLogger<SpeakerPipelineApiClient>.Instance);
        var notifier = new Notifier([], api, NullLogger<Notifier>.Instance);
        var reporter = new RunReporter(new OperationsApiClient(http), notifier, clock);
        var options = Options.Create(new DiscoveryOptions());
        var config = Options.Create(new SearchOptions
        {
            Enabled = true, Provider = "Tavily", TavilyApiKey = "fixture-secret",
            Queries = Enumerable.Range(1, 10).Select(i => $"fixture-query {i}").ToList(),
        });
        var diagnostics = new DiscoveryDiagnostics();
        var source = new SearchSource(http, new TavilySearchAdapter(http, config, clock), config,
            NullLogger<SearchSource>.Instance, diagnostics, clock);
        // Every page fetch returns 404. No model, board changes or unrelated agents are needed.
        var agent = new DiscoveryAgent(null!, api, [source], options, config, NullLogger<DiscoveryAgent>.Instance, diagnostics);
        var runs = new PipelineRuns(agent, null!, null!, notifier, reporter, null!, api, clock,
            Options.Create(new PipelineNotificationOptions()), options, null!);
        if (scheduled)
            await new DiscoveryTimerTrigger(runs, NullLogger<DiscoveryTimerTrigger>.Instance).Run(new TimerInfo(), default);
        else
            await runs.DiscoveryAsync(scheduled: false, default);

        var run = Assert.IsType<AgentRunRecord>(OperationState.Read<AgentRunRecord>(handler.Run));
        Assert.NotNull(run.CompletedUtc);
        Assert.Equal("Degraded", run.Status);
        Assert.Equal(scheduled ? 1 : 0, run.Metrics["scheduled discovery"]);
        Assert.Equal(10, run.Metrics["configured search queries"]);
        Assert.Equal(attempts, run.Metrics["search queries"]);
        Assert.Equal(empty, run.Metrics["search empty queries"]);
        Assert.Equal(1, run.Metrics["search hit queries"]);
        Assert.Equal(issue == "budget_exhausted" ? 1 : 0, run.Metrics["search budget exhausted"]);
        Assert.Equal(0, run.Metrics["source SearchSource"]);
        Assert.Contains(new RunIssue(issue, "search", failureCount), run.Issues);
        if (issue != "budget_exhausted") Assert.Contains(new RunIssue("http_404", "search-pages"), run.Issues);
        Assert.DoesNotContain("fixture-", handler.Run!.Document.Payload);
    }

    private sealed class FixtureHttp(string issue, BudgetClock clock) : HttpMessageHandler
    {
        private int _calls;
        public VersionedOperation? Run { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            if (url.Host == "api.tavily.com")
            {
                if (++_calls == 1)
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"results":[{"url":"https://fixture-page.example.test/","content":"fixture-body"}]}""") };
                if (issue == "http_403") return new(HttpStatusCode.Forbidden) { Content = new StringContent("fixture-error") };
                if (issue == "budget_exhausted") clock.Expire();
                ct.ThrowIfCancellationRequested();
                if (_calls > 8) throw new TaskCanceledException("fixture-timeout");
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"results":[]}""") };
            }
            if (url.Host == "fixture-page.example.test") return new(HttpStatusCode.NotFound);
            if (url.AbsolutePath == "/v1/events") return new(HttpStatusCode.OK) { Content = new StringContent("[]") };
            Assert.StartsWith("/v1/operations/", url.AbsolutePath);
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.NotFound);
            Assert.Equal(HttpMethod.Put, request.Method);
            var doc = await request.Content!.ReadFromJsonAsync<OperationDocument>(ct);
            var saved = new VersionedOperation(doc!, "version");
            if (doc!.Kind == "runs") Run = saved;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(saved) };
        }
    }

    private sealed class BudgetClock : TimeProvider
    {
        private Action? _expire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _expire = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Expire() => _expire!();
    }
}
