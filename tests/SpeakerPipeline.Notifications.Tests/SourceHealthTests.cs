using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Notifications.Tests;

public sealed class SourceHealthTests
{
    [Theory]
    [InlineData("CallingAllPapersSource", "calling-all-papers")]
    [InlineData("ConfsTechSource", "confs.tech")]
    public async Task Filtered_success_breaks_failure_streak_and_counts_as_empty_while_disabled_does_neither(
        string adapter, string source)
    {
        var store = new MemoryOperations();
        var sink = new Sink();
        var reporter = new RunReporter(store, sink, TimeProvider.System,
            Options.Create(new NotificationOptions { EmptySourceRunLimit = 2 }));
        async Task<SourceHealth> Run(int count, bool read, bool failed = false)
        {
            var metrics = new Dictionary<string, long> { ["scheduled discovery"] = 1, ["source " + adapter] = count };
            metrics["attempted reads " + source] = (read ? 1 : 0) + (failed ? 1 : 0);
            if (read) metrics["successful reads " + source] = 1;
            var run = await reporter.StartAsync("discovery", default);
            await reporter.CompleteAsync(run, count, 0, failed ? [new("fetch_failed", source)] : [], metrics: metrics);
            return OperationState.Read<SourceHealth>(await store.GetAsync("incidents", "source-" + source.Replace('.', '-')))!;
        }

        Assert.True((await Run(1, true)).HasProduced);
        for (var i = 1; i <= 3; i++) Assert.Equal(i, (await Run(0, false, true)).Failures);
        var disabled = await Run(0, false);
        Assert.Equal("failed", disabled.Alert);
        Assert.Equal(3, disabled.Failures);
        var recovered = await Run(0, true);
        Assert.Equal(0, recovered.Failures);
        Assert.Equal(1, recovered.Empty);
        Assert.Null(recovered.Alert);
        Assert.Equal(recovered, await Run(0, false));
        var mixed = await Run(0, true, true);
        Assert.Equal("no_yield", mixed.Alert);
        Assert.Equal(0, mixed.Failures);
        Assert.Equal(3, sink.Subjects.Count);
        Assert.Contains("recovered", sink.Subjects[1]);
    }

    [Fact]
    public async Task Interrupted_transition_is_retried_on_a_skipped_run_with_its_original_identity()
    {
        var store = new MemoryOperations();
        var sink = new Sink();
        var reporter = new RunReporter(store, sink, TimeProvider.System);
        var metrics = new Dictionary<string, long> { ["scheduled discovery"] = 1, ["source SearchSource"] = 0, ["search queries"] = 1 };
        for (var i = 0; i < 2; i++)
            await reporter.CompleteAsync(await reporter.StartAsync("discovery", default), 0, 0, [], metrics: metrics);
        var third = await reporter.StartAsync("discovery", default);
        sink.Interrupt = true;
        await Assert.ThrowsAsync<OperationCanceledException>(() => reporter.CompleteAsync(third, 0, 0, [], metrics: metrics));
        var pending = OperationState.Read<SourceHealth>(await store.GetAsync("incidents", "source-search"))!;
        Assert.Equal(third.Document.Id, Assert.Single(pending.Pending!).RunId);
        sink.Interrupt = false;
        metrics["search queries"] = 0;
        for (var i = 0; i < 2; i++)
            await reporter.CompleteAsync(await reporter.StartAsync("discovery", default), 0, 0, [], metrics: metrics);
        var replayed = OperationState.Read<SourceHealth>(await store.GetAsync("incidents", "source-search"))!;
        Assert.Equal(3, replayed.Failures);
        Assert.Null(replayed.Pending);
        Assert.Equal("source-source-search-" + third.Document.Id, Assert.Single(sink.Deliveries));
    }

    private sealed class Sink : INotifier
    {
        public List<string> Subjects { get; } = [];
        public List<string?> Deliveries { get; } = [];
        public bool Interrupt { get; set; }

        public Task NotifyAsync(Notification notification, CancellationToken ct = default)
        {
            if (Interrupt) throw new OperationCanceledException();
            Subjects.Add(notification.Subject);
            Deliveries.Add(notification.DeliveryKey);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void Failures_alert_at_three_and_valid_empty_results_are_a_separate_streak()
    {
        var prior = SourceHealth.Observe(null, "successful", false, 1, 2);
        for (var i = 1; i <= 4; i++)
        {
            prior = SourceHealth.Observe(prior, i.ToString(), true, 0, 2);
            Assert.Equal(i < 3 ? null : "failed", prior.Alert);
            Assert.Same(prior, SourceHealth.Observe(prior, i.ToString(), true, 0, 2));
        }
        var empty = SourceHealth.Observe(prior, "empty", false, 0, 2);
        Assert.Null(empty.Alert);
        Assert.Equal(0, empty.Failures);
        Assert.Equal("no_yield", SourceHealth.Observe(empty, "another", false, 0, 2).Alert);
        Assert.Null(SourceHealth.Observe(null, "cold", false, 0, 1).Alert);
    }
}
