using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SpeakerPipeline.Core;
using SpeakerPipeline.Migrate;

namespace SpeakerPipeline.Migrate.Tests;

public sealed class GapReportTests
{
    private static OpportunityRecord Row(DateTimeOffset deadline) => new()
    {
        Event = new() { Name = "Private fixture", Slug = "private-fixture", Category = EventCategory.Monitor,
            Priority = Priority.Low, EventType = EventType.Conference, CfpDeadline = deadline },
    };

    [Fact]
    public void Coverage_excludes_suppressed_and_finished_work_and_checks_both_revisions_and_evidence()
    {
        var now = DateTimeOffset.Parse("2026-12-31T06:00Z");
        var urgent = Row(now.AddHours(1));
        var scored = urgent with { LatestDecision = new() { InputRevision = "1", EventSlug = urgent.Slug,
            Recommendation = Recommendation.Monitor, Rationale = "example", FitScore = 5, EffortScore = 4, ConfidenceScore = 5 } };
        var evidence = new CfpEvidenceRecord("https://example.test", now.AddDays(-7), CfpStatus.Open,
            urgent.Event.CfpDeadline, CfpDeadlinePrecision.ZonedTime, null, true);
        var actual = DeadlineCoverage.Measure([urgent, scored with { Event = scored.Event with { CfpEvidence = evidence } },
            scored with { ScoringInputRevision = 2 }, Row(now.AddDays(14)), Row(now.AddDays(15)),
            urgent with { UserStatus = OpportunityStatus.NotPursuing }, urgent with { DoNotResurface = true },
            urgent with { RecordedSubmissionStatus = SubmissionStatus.Accepted }, Row(now)], now);
        Assert.Equal(new DeadlineCoverage(4, 3, 2, 3, 3), actual);
        Assert.False(DeadlineCoverage.FreshEvidence(urgent.Event with { CfpEvidence = evidence with { CheckedAtUtc = now.AddHours(1) } }, now));
        Assert.Equal(now.AddDays(1), DeadlineCoverage.NextRun(now));
    }

    [Fact]
    public async Task Gap_report_only_reads_ordinary_board_and_prints_aggregates()
    {
        using var output = new StringWriter();
        var handler = new Board();
        Assert.Equal(0, await MigrationCli.RunAsync(["gap-report", "--api", "http://localhost"], handler, output));
        Assert.Equal(1, handler.Reads);
        Assert.DoesNotContain("private", output.ToString(), StringComparison.OrdinalIgnoreCase);
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal(1, json.RootElement.GetProperty("coverage").GetProperty("missingDecision").GetInt32());
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["gap-report", "--api", "http://localhost", "--apply"]));
    }

    private sealed class Board : HttpMessageHandler
    {
        public int Reads { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/v1/opportunities", request.RequestUri!.AbsolutePath);
            Reads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { Row(DateTimeOffset.UtcNow.AddDays(2)) }),
            });
        }
    }
}
