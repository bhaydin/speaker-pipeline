using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Tests;

public class TalkEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task Legacy_edits_return_the_current_version_and_preserved_mapping()
    {
        await using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "dev");
        var talk = new TalkRecord { Slug = "rivers", CanonicalTitle = "Rivers", Lane = Lane.AgentOps, CatalogTalkId = "river-history" };
        using var response = await client.PostAsJsonAsync("/v1/talks", talk);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var current = await response.Content.ReadFromJsonAsync<TalkRecord>(Json);
        Assert.NotNull(current);
        Assert.NotNull(current.ETag);
        foreach (var title in new[] { "Updated", "Revised" })
        {
            using var edit = await client.PutAsJsonAsync("/v1/talks/rivers", current with { CanonicalTitle = title, CatalogTalkId = null });
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
            var saved = await edit.Content.ReadFromJsonAsync<TalkRecord>(Json);
            Assert.NotNull(saved);
            Assert.NotEqual(current.ETag, saved.ETag);
            Assert.Equal(title, saved.CanonicalTitle);
            Assert.Equal(talk.CatalogTalkId, saved.CatalogTalkId);
            Assert.Equal(await factory.Talks.GetAsync(talk.Slug), saved);
            current = saved;
        }
    }
}
