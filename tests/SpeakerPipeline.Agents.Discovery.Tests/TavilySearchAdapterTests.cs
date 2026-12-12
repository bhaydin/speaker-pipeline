using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class TavilySearchAdapterTests
{
    [Fact]
    public void Registered_credentialed_client_has_a_twenty_second_timeout_and_rejects_redirects()
    {
        using var services = new ServiceCollection().AddDiscoveryAgent(new ConfigurationBuilder().Build()).BuildServiceProvider();
        const string name = nameof(TavilySearchAdapter);
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        Assert.Equal(TimeSpan.FromSeconds(20), client.Timeout);
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler { InnerHandler: { } inner }) handler = inner;
        Assert.False(handler switch
        {
            SocketsHttpHandler sockets => sockets.AllowAutoRedirect,
            HttpClientHandler clientHandler => clientHandler.AllowAutoRedirect,
            _ => throw new InvalidOperationException("Expected an HTTP transport handler."),
        });
    }

    [Fact]
    public async Task Sends_basic_bearer_post_with_native_filters_and_maps_only_candidate_fields()
    {
        const string query = """site:calls.example "call for speakers" -site:old.calls.example""";
        const string url = "https://calls.example/fictional-cfp";
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.tavily.com/search", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
            Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
            var json = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("fixture-token", json);
            using var document = JsonDocument.Parse(json);
            var body = document.RootElement;
            Assert.Equal("\"call for speakers\"", body.GetProperty("query").GetString());
            Assert.Equal("calls.example", Assert.Single(body.GetProperty("include_domains").EnumerateArray()).GetString());
            Assert.Equal("restrict", body.GetProperty("include_domains_mode").GetString());
            Assert.Equal("old.calls.example", Assert.Single(body.GetProperty("exclude_domains").EnumerateArray()).GetString());
            Assert.Equal("general", body.GetProperty("topic").GetString());
            Assert.Equal("basic", body.GetProperty("search_depth").GetString());
            Assert.Equal(4, body.GetProperty("max_results").GetInt32());
            foreach (var flag in new[] { "auto_parameters", "include_answer", "include_raw_content", "filter_by_published_date" })
                Assert.False(body.GetProperty(flag).GetBoolean());
            Assert.True(body.GetProperty("include_published_date").GetBoolean());
            Assert.Equal("2028-02-29", body.GetProperty("start_date").GetString());
            Assert.Equal("2028-04-30", body.GetProperty("end_date").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                results = new[] { new { url, title = "Fixture title", content = "Fixture lead", published_date = "2028-01-01" } },
            }) };
        }));

        var result = await Adapter(http).SearchAsync(query, 4);

        Assert.Null(result.FailureCode);
        Assert.Equal(new SearchHit(url, "Fixture title", "Fixture lead", query), Assert.Single(result.Hits));
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task Caps_both_requested_and_returned_hits_and_omits_unused_filters()
    {
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            Assert.Equal(10, body.GetProperty("max_results").GetInt32());
            Assert.False(body.TryGetProperty("start_date", out _));
            Assert.False(body.TryGetProperty("end_date", out _));
            Assert.False(body.TryGetProperty("include_domains", out _));
            Assert.False(body.TryGetProperty("exclude_domains", out _));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                results = Enumerable.Range(0, 15).Select(i => new { url = $"https://fixture.example/calls/{i}" }),
            }) };
        }));

        var result = await Adapter(http, dateRestrict: "").SearchAsync("conference proposals", 20);
        Assert.Equal(10, result.Hits.Count);
        Assert.Null(result.FailureCode);
    }

    [Theory]
    [InlineData("{\"results\":[]}", null)]
    [InlineData("{\"results\":null}", "invalid_payload")]
    [InlineData("{\"results\":{}}", "invalid_payload")]
    [InlineData("{\"results\":[{}]}", "invalid_payload")]
    [InlineData("{\"results\":[{\"url\":\"not-a-url\"}]}", "invalid_payload")]
    [InlineData("{\"results\":[null]}", "invalid_payload")]
    [InlineData("{\"detail\":\"fixture failure\",\"results\":[]}", "invalid_payload")]
    [InlineData("{}", "invalid_payload")]
    [InlineData("broken", "invalid_payload")]
    public async Task Separates_no_hits_from_invalid_success_payloads(string payload, string? failure)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload),
        })));
        var result = await Adapter(http).SearchAsync("conference proposals", 1);
        Assert.Equal(failure, result.FailureCode);
        Assert.True(result.Attempted);
        Assert.Empty(result.Hits);
    }

    [Theory]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(429, false)]
    [InlineData(432, true)]
    [InlineData(433, true)]
    [InlineData(500, false)]
    [InlineData(503, false)]
    [InlineData(307, false)]
    public async Task Returns_only_the_status_and_run_decision_for_http_errors(int status, bool stop)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent("fixture body that must not be reported"),
        })));
        var result = await Adapter(http).SearchAsync("conference proposals", 1);
        Assert.Equal($"http_{status}", result.FailureCode);
        Assert.Equal(stop, result.StopRun);
        Assert.True(result.Attempted);
        Assert.Empty(result.Hits);
    }

    [Fact]
    public async Task A_transport_failure_reports_an_attempt_without_exposing_exception_text()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new HttpRequestException("fixture private detail")));
        var result = await Adapter(http).SearchAsync("conference proposals", 1);
        Assert.Equal("request_failed", result.FailureCode);
        Assert.True(result.Attempted);
        Assert.False(result.StopRun);
        Assert.Empty(result.Hits);
    }

    [Theory]
    [InlineData(" ", "m2", "conference proposals", "not_configured")]
    [InlineData("fixture-token", "invalid", "conference proposals", "invalid_date_restrict")]
    [InlineData("fixture-token", "m2", "site:calls.example/track conference proposals", "invalid_query")]
    [InlineData("fixture-token", "m2", "(site:calls.example OR site:other.example) conference proposals", "invalid_query")]
    [InlineData("fixture-token", "m2", "open (-site:old.example)", "invalid_query")]
    [InlineData("fixture-token", "m2", "conference ( site:calls.example OR online )", "invalid_query")]
    public async Task Local_configuration_errors_make_zero_provider_attempts(string key, string date, string query, string failure)
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected provider call")));
        var result = await Adapter(http, key, date).SearchAsync(query, 1);
        Assert.Equal(failure, result.FailureCode);
        Assert.False(result.Attempted);
        Assert.Empty(result.Hits);
    }

    [Fact]
    public async Task Timeout_is_a_failed_attempt_and_caller_cancellation_propagates()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected cancellation");
        }));
        using var cancel = new CancellationTokenSource();
        var search = Adapter(http).SearchAsync("conference proposals", 1, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);

        using var timed = new HttpClient(new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected timeout");
        })) { Timeout = TimeSpan.FromMilliseconds(50) };
        var result = await Adapter(timed).SearchAsync("conference proposals", 1);
        Assert.Equal("timeout", result.FailureCode);
        Assert.True(result.Attempted);
    }

    private static TavilySearchAdapter Adapter(HttpClient http, string key = "fixture-token", string dateRestrict = "m2")
        => new(http, Options.Create(new SearchOptions { TavilyApiKey = key, DateRestrict = dateRestrict }), new FixedClock());

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2028, 4, 30, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
