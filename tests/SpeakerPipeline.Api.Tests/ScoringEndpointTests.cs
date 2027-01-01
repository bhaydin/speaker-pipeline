using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Api.Tests;

public sealed class ScoringEndpointTests
{
    [Fact]
    public async Task Candidate_feed_preserves_model_reconsideration_without_reopening_owner_decisions()
    {
        static OpportunityRecord Row(string slug) => new()
        {
            Event = new EventRecord
            {
                Slug = slug, Name = slug, EventType = EventType.Conference,
                Category = EventCategory.Monitor, Priority = Priority.Medium
            }
        };
        var records = new CandidateRepository([
            Row("active"), Row("model-pass") with { SystemVerdict = Recommendation.Pass },
            Row("model-skip") with { SystemVerdict = Recommendation.Skip },
            Row("owner-decline") with { SystemVerdict = Recommendation.Pass, UserStatus = OpportunityStatus.NotPursuing },
            Row("suppressed") with { SystemVerdict = Recommendation.Pass, DoNotResurface = true },
            Row("withdrawn") with { SystemVerdict = Recommendation.Pass, RecordedSubmissionStatus = SubmissionStatus.Withdrawn },
            Row("in-review") with { RecordedSubmissionStatus = SubmissionStatus.InReview }
        ]);
        await using var basis = new TestWebApplicationFactory();
        await using var app = basis.WithWebHostBuilder(builder => builder
            .UseSetting("Storage:OpportunitiesEnabled", "true")
            .ConfigureServices(services => services.AddSingleton<IOpportunityRepository>(records)));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "dev");
        var rows = await client.GetFromJsonAsync<JsonElement[]>("/v1/scoring/candidates");
        Assert.Equal(["active", "model-pass", "model-skip"], rows!.Select(r => r.GetProperty("slug").GetString()).Order());
    }

    private sealed class CandidateRepository(IReadOnlyList<OpportunityRecord> rows) : IOpportunityRepository
    {
        public Task<IReadOnlyList<OpportunityRecord>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(rows);
        public Task<OpportunityRecord?> GetAsync(string slug, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetHistoryAsync(string slug, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetFeedbackAsync(int limit = 20, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OpportunityRecord> ApplyActionAsync(string slug, OpportunityActionRequest request, string expectedETag, string actor, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OpportunityRecord> ApplyDecisionAsync(OpportunityScoringRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OpportunityRecord> UpsertFactsAsync(EventRecord record, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
