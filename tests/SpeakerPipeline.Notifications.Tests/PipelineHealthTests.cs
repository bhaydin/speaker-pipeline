using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Notifications.Tests;

public sealed class PipelineHealthTests
{
    [Fact]
    public async Task Coverage_leads_health_and_is_never_added_across_runs()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new MemoryOperations();
        foreach (var age in new[] { 1, 2 })
        {
            var at = now.AddDays(-age);
            var run = new AgentRunRecord { RunId = age.ToString(), Agent = "scoring", StartedUtc = at, CompletedUtc = at,
                Metrics = new DeadlineCoverage(10, age, 0, 4, 3).Metrics() };
            await store.SaveAsync(OperationState.Document("runs", run.RunId, run, at));
        }
        var rows = (await new PipelineHealth(store, new FixedTime(now)).BuildAsync(default)).Groups.Single().Items;
        Assert.Contains("1 without a current decision", rows.First().Detail);
        Assert.DoesNotContain(DeadlineCoverage.DueKey, rows.Single(r => r.Id == "weekly-totals").Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_health_shows_the_latest_inventory_and_sums_only_source_writes(bool subsequentRunWithoutInventory)
    {
        var now = DateTimeOffset.Parse("2026-10-19T13:00:00Z");
        var store = new MemoryOperations();
        foreach (var age in new[] { 1, 2 })
        {
            var at = now.AddDays(-age);
            var run = new AgentRunRecord { RunId = age.ToString(), Agent = "discovery", StartedUtc = at, CompletedUtc = at,
                Metrics = new Dictionary<string, long>
                {
                    ["new from Search"] = 2, ["updated from Search"] = 3, ["quarantined from Search"] = 1,
                    ["owner declined from Search"] = 1, ["eligible 14d from Search"] = age,
                    ["declined 14d from Search"] = 1, ["decline basis points 14d from Search"] = 10000 / age,
                } };
            await store.SaveAsync(OperationState.Document("runs", run.RunId, run, at));
        }
        if (subsequentRunWithoutInventory)
        {
            var run = new AgentRunRecord { RunId = "latest", Agent = "discovery", StartedUtc = now, CompletedUtc = now,
                Metrics = new Dictionary<string, long> { ["candidates"] = 5 } };
            await store.SaveAsync(OperationState.Document("runs", run.RunId, run, now));
        }
        var rows = (await new PipelineHealth(store, new FixedTime(now)).BuildAsync(default)).Groups.Single().Items;
        var totals = rows.Single(r => r.Id == "weekly-totals").Detail;
        Assert.Contains("new from Search: 4", totals);
        Assert.Contains("updated from Search: 6", totals);
        Assert.Contains("quarantined from Search: 2", totals);
        Assert.DoesNotContain("owner declined from ", totals);
        Assert.DoesNotContain("14d from ", totals);
        var inventory = rows.Single(r => r.Id == "discovery").Detail;
        Assert.Contains("owner declined from Search: 1", inventory);
        Assert.Contains("eligible 14d from Search: 1", inventory);
        Assert.Contains("declined 14d from Search: 1", inventory);
        Assert.Contains("decline basis points 14d from Search: 10000", inventory);
        Assert.DoesNotContain("decline basis points 14d from Search: 5000", inventory);
        if (subsequentRunWithoutInventory) Assert.Contains("candidates: 5", inventory);
    }

    [Fact]
    public async Task Observed_empty_inventory_clears_prior_source_metrics_without_showing_the_marker()
    {
        var now = DateTimeOffset.Parse("2026-10-19T13:00:00Z");
        var store = new MemoryOperations();
        var previous = new AgentRunRecord { RunId = "previous", Agent = "discovery", StartedUtc = now.AddDays(-1),
            CompletedUtc = now.AddDays(-1), Metrics = new Dictionary<string, long> { ["owner declined from Search"] = 1 } };
        var empty = new AgentRunRecord { RunId = "empty", Agent = "discovery", StartedUtc = now, CompletedUtc = now,
            Metrics = new Dictionary<string, long> { ["source inventory empty"] = 1, ["new from Search"] = 2 } };
        await store.SaveAsync(OperationState.Document("runs", previous.RunId, previous, previous.StartedUtc));
        await store.SaveAsync(OperationState.Document("runs", empty.RunId, empty, now));

        var rows = (await new PipelineHealth(store, new FixedTime(now)).BuildAsync(default)).Groups.Single().Items;
        Assert.DoesNotContain("owner declined from Search", rows.Single(r => r.Id == "discovery").Detail);
        Assert.DoesNotContain(rows, row => row.Detail.Contains("source inventory empty", StringComparison.Ordinal));
        Assert.Contains("new from Search: 2", rows.Single(r => r.Id == "weekly-totals").Detail);
    }

    [Fact]
    public void Cost_requires_explicit_deployment_rates_and_complete_actual_usage()
    {
        var options = new NotificationOptions { ModelPricing = new() { ["deployment"] = new()
            { InputUsdPerMillionTokens = 2m, CompletionUsdPerMillionTokens = 8m } } };
        var metrics = new Dictionary<string, long> { ["input tokens"] = 500_000, ["completion tokens"] = 250_000 };
        Assert.Equal(3m, RunReporter.EstimateCost("deployment", metrics, options));
        Assert.Null(RunReporter.EstimateCost("unconfigured", metrics, options));
        Assert.Null(RunReporter.EstimateCost("deployment", metrics, null));
        metrics["usage incomplete"] = 1;
        Assert.Null(RunReporter.EstimateCost("deployment", metrics, options));
    }

    [Fact]
    public async Task Seven_day_health_totals_include_recurring_issues_and_zero_source_coverage()
    {
        var now = DateTimeOffset.Parse("2026-10-19T13:00:00Z");
        var store = new MemoryOperations();
        for (var i = 0; i < 3; i++)
        {
            var at = now.AddDays(i == 2 ? -8 : -i - 1);
            var run = new AgentRunRecord { RunId = i.ToString(), Agent = "discovery", StartedUtc = at, CompletedUtc = at,
                Status = "Degraded", Considered = 10, Changed = 2, Issues = [new("http_403", "search", 3)],
                Metrics = new Dictionary<string, long> { ["source SearchSource"] = 0, ["candidates"] = 10, ["input tokens"] = 100, ["completion tokens"] = 20 },
                ModelDeployment = "model", EstimatedCost = i == 0 ? 1m : null };
            await store.SaveAsync(OperationState.Document("runs", run.RunId, run, at));
        }
        var health = await new PipelineHealth(store, new FixedTime(now)).BuildAsync(default);
        var totals = health.Groups.Single().Items.Single(i => i.Id == "weekly-totals").Detail;
        Assert.Contains("2 runs", totals);
        Assert.Contains("candidates: 20", totals);
        Assert.Contains("input tokens: 200", totals);
        Assert.Contains("source SearchSource: 0", totals);
        Assert.Contains("in 2 runs (6 occurrences)", health.Groups.Single().Items.Single(i => i.Id == "weekly-incidents").Detail);
        Assert.Contains("Estimated model cost: unknown", health.Groups.Single().Items.Single(i => i.Id == "delivery").Detail);
        Assert.Contains(health.Groups.Single().Items, i => i.Id == "catalog");
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
