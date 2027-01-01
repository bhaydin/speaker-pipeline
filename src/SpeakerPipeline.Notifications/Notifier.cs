using Microsoft.Extensions.Logging;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Notifications;

public interface INotifier
{
    Task NotifyAsync(Notification notification, CancellationToken ct = default);

    // A synchronous sink can acknowledge delivery directly. Outbox-backed sinks
    // acknowledge only after every part has a durable owner for retries.
    async Task<bool> TryQueueAsync(Notification notification, CancellationToken ct = default)
    {
        await NotifyAsync(notification, ct);
        return true;
    }
}

/// <summary>
/// Routes a notification to every enabled lane, honoring the dedupe key against
/// the period's NotificationLog, and records what was delivered. If nothing
/// delivered, nothing is logged — so a transient failure can retry next run.
/// </summary>
public sealed class Notifier(
    IEnumerable<INotificationLane> lanes,
    ISpeakerPipelineApiClient api,
    ILogger<Notifier> logger,
    DeliveryCoordinator? coordinator = null,
    NotificationOutbox? outbox = null) : INotifier
{
    private readonly IReadOnlyList<INotificationLane> _lanes = [.. lanes];

    public Task NotifyAsync(Notification notification, CancellationToken ct = default) => TryQueueAsync(notification, ct);

    public async Task<bool> TryQueueAsync(Notification notification, CancellationToken ct = default)
    {
        var enabled = _lanes.Where(l => l.IsEnabled).ToArray();
        if (enabled.Length == 0)
        {
            logger.LogInformation("Notify skipped: no enabled lanes.");
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var period = now.ToString("yyyy-MM");
        var deliveryKey = notification.DeliveryKey ?? notification.DedupeKey
            ?? OperationState.Key(notification.Subject + notification.HtmlBody + System.Text.Json.JsonSerializer.Serialize(notification.Groups));

        IReadOnlyList<NotificationLogRecord> alreadySent = [];
        if (!string.IsNullOrWhiteSpace(notification.DedupeKey))
        {
            alreadySent = await api.GetNotificationsAsync(period, ct);
            if (coordinator is null && alreadySent.Any(s => string.Equals(s.DedupeKey, notification.DedupeKey, StringComparison.Ordinal)))
            {
                logger.LogInformation("Notify skipped: dedupe key '{Key}' already sent in {Period}.", notification.DedupeKey, period);
                return true;
            }
        }

        var delivered = new List<NotificationChannel>();
        var queued = true;
        foreach (var lane in enabled)
        {
            if (alreadySent.Any(s => s.Channel == lane.Channel && s.DedupeKey == notification.DedupeKey)) continue;
            try
            {
                var allSent = true;
                var sentNow = false;
                var parts = lane.Prepare(notification);
                if (parts.Count == 0) queued = false;
                foreach (var part in parts)
                {
                    var result = outbox is not null
                        ? await outbox.DeliverAsync($"{deliveryKey}:{lane.Channel}:{part.Id}", lane, part, ct)
                        : coordinator is null
                        ? await lane.SendPartAsync(part, ct)
                        : await coordinator.DeliverAsync($"{deliveryKey}:{lane.Channel}:{part.Id}",
                            () => lane.SendPartAsync(part, ct), ct);
                    allSent &= result.Status is "Sent" or "Completed";
                    if (outbox is null && !allSent) queued = false;
                    sentNow |= result.Status == "Sent";
                    if (result.Status is "Failed" or "Uncertain") logger.LogError("Notification delivery {Channel} {Part} ended {Status}.", lane.Channel, part.Id, result.Status);
                }
                if (allSent && sentNow) delivered.Add(lane.Channel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                queued = false;
                logger.LogError(ex, "Notify: lane {Channel} failed.", lane.Channel);
            }
        }

        foreach (var channel in delivered)
        {
            try
            {
                await api.LogNotificationAsync(new NotificationLogRecord
                {
                    Period = period,
                    NotificationId = coordinator is null ? Guid.NewGuid().ToString("n")
                        : OperationState.Key($"{deliveryKey}:{channel}"),
                    Channel = channel,
                    Urgency = notification.Urgency,
                    SentUtc = now,
                    DedupeKey = notification.DedupeKey ?? string.Empty,
                    EntityRef = notification.EntityRef,
                    Summary = notification.Subject,
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Notify: failed to log notification for {Channel}.", channel);
            }
        }
        return queued;
    }
}
