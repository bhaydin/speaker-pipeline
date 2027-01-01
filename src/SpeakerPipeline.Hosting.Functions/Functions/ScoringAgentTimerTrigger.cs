using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Agents.Scoring;
using SpeakerPipeline.Notifications;

namespace SpeakerPipeline.Hosting.Functions.Functions;

/// <summary>
/// One timer follows discovery and tracker maintenance. Monday sends the full
/// weekly snapshot, other days only notify on new actionable decisions.
/// Telegram delivery is silent during the overnight quiet window.
/// </summary>
public sealed class ScoringAgentTimerTrigger(
    PipelineRuns runs,
    ILogger<ScoringAgentTimerTrigger> logger, TimeProvider time)
{
    internal static bool IsDailyPass(DateTimeOffset now) => now.UtcDateTime.DayOfWeek != DayOfWeek.Monday;

    [Function("ScoringAgentTimerTrigger")]
    public async Task Run([TimerTrigger("0 0 6 * * *")] TimerInfo timer, CancellationToken ct)
    {
        logger.LogInformation("Scoring agent run starting (scheduled). Next: {Next}", timer.ScheduleStatus?.Next);
        var verdicts = await runs.ScoringAsync(ct, daily: IsDailyPass(time.GetUtcNow()));

        logger.LogInformation("Scoring agent run complete. Decisions: {Count}", verdicts.Count);
    }
}
