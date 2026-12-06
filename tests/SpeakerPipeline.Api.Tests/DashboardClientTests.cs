using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpeakerPipeline.Core;
using SpeakerPipeline.Dashboard;

namespace SpeakerPipeline.Api.Tests;

public sealed class DashboardClientTests
{
    [Fact]
    public async Task Switching_accounts_posts_the_current_dashboard_verification_token_to_logout()
    {
        using var handler = new CallbackHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { authenticated = true, accountLabel = "speaker@example.org",
                    integrationOrigin = "https://planning.example.org", requestToken = "synthetic-csrf" }) };
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/dashboard/logout", request.RequestUri!.AbsolutePath);
            Assert.Equal("synthetic-csrf", Assert.Single(request.Headers.GetValues("X-CSRF-TOKEN")));
            return new(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.example.org") };
        var client = new DashboardClient(http);
        var session = await client.GetSessionAsync();
        Assert.Equal("https://planning.example.org", session.IntegrationOrigin);
        Assert.Equal("speaker@example.org", session.AccountLabel);
        await client.SignOutAsync();
    }

    [Fact]
    public async Task A_server_failure_after_an_append_is_a_retriable_unconfirmed_outcome()
    {
        var item = new OpportunityRecord
        {
            Event = new() { Slug = "fictional-event", Name = "Fictional", EventType = EventType.Conference,
                Category = EventCategory.Monitor, Priority = Priority.Medium }, ETag = "\"old\"",
        };
        var accepted = item with { UserNotes = "One note", ETag = "\"accepted\"" };
        var attempts = 0;
        using var handler = new CallbackHandler(request =>
        {
            if (request.Method == HttpMethod.Get) return Json(accepted);
            Assert.Equal("append-once", Assert.Single(request.Headers.GetValues("Idempotency-Key")));
            Assert.Equal(item.ETag, Assert.Single(request.Headers.GetValues("If-Match")));
            return ++attempts == 1 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Json(accepted);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://example.invalid") };
        var client = new DashboardClient(http);
        var command = new OpportunityActionRequest { Action = OpportunityAction.AppendNote, Note = "One note", IdempotencyKey = "append-once" };
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ActAsync(item, command));
        Assert.Equal("One note", (await client.ActAsync(item, command)).UserNotes);
        Assert.Equal(2, attempts);
    }
    [Fact]
    public async Task Successful_action_refreshes_current_state_instead_of_rendering_an_older_replay_receipt()
    {
        var original = new OpportunityRecord
        {
            Event = new() { Slug = "fictional-event", Name = "Fictional event", EventType = EventType.Conference,
                Category = EventCategory.Monitor, Priority = Priority.Medium },
            ETag = "\"original\"",
        };
        var accepted = original with { ETag = "\"accepted\"", UserStatus = OpportunityStatus.Submitted };
        var current = accepted with { ETag = "\"later\"", UserStatus = OpportunityStatus.Dropped, DoNotResurface = true };
        var requests = new List<HttpMethod>();
        using var handler = new CallbackHandler(request =>
        {
            requests.Add(request.Method);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/v1/opportunities/fictional-event/actions", request.RequestUri!.AbsolutePath);
                Assert.Equal(original.ETag, Assert.Single(request.Headers.GetValues("If-Match")));
                Assert.Equal("same-command", Assert.Single(request.Headers.GetValues("Idempotency-Key")));
                return Json(accepted);
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/v1/opportunities/fictional-event", request.RequestUri!.AbsolutePath);
            return Json(current);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://example.invalid/") };

        var displayed = await new DashboardClient(http).ActAsync(original,
            new() { Action = OpportunityAction.Submitted, IdempotencyKey = "same-command" });

        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get }, requests);
        Assert.Equal(current.ETag, displayed.ETag);
        Assert.Equal(OpportunityStatus.Dropped, displayed.Status);
        Assert.True(displayed.DoNotResurface);
    }

    private static HttpResponseMessage Json(OpportunityRecord value) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(value, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } }),
    };

    private sealed class CallbackHandler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }
}
