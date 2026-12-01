using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// The manual ingestion lane (BUILD_PLAN.GO_FORWARD A2). Fetches a single
/// human-supplied URL, extracts an event from it at a lower confidence floor
/// (a human vouched for it), reconciles it into the tracker as a Monitor
/// candidate, and returns a summary the caller can confirm. Reuses the same
/// normalize → extract → reconcile primitives as scheduled discovery, so the
/// two lanes never drift.
/// </summary>
public sealed class EventIngestor(
    HttpClient http,
    IChatClient chat,
    ISpeakerPipelineApiClient api,
    IOptions<DiscoveryOptions> options,
    ILogger<EventIngestor> logger) : IEventIngestService
{
    private readonly DiscoveryOptions _options = options.Value;

    /// <summary>A human vouched for the URL, so accept weaker extractions than scheduled discovery.</summary>
    internal const int IngestFloor = 2;

    public Task<IngestResult> IngestAsync(string url, string? note = null, CancellationToken ct = default)
        => IngestAsync(url, note, null, ct);

    public Task<IngestResult> IngestReviewedAsync(string url, string? note, IngestSelection selection, CancellationToken ct = default)
        => IngestAsync(url, note, selection, ct);

    private async Task<IngestResult> IngestAsync(string url, string? note, IngestSelection? selection, CancellationToken ct)
    {
        var prepared = await PrepareAsync(url, note, selection, ct);
        if (prepared.Facts is not { } facts) return prepared.Result;
        try
        {
            await api.UpsertEventAsync(facts, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Conflict or
            System.Net.HttpStatusCode.PreconditionFailed or System.Net.HttpStatusCode.PreconditionRequired)
        {
            return new IngestResult { Status = IngestStatus.NeedsReview, CandidateSlugs = [facts.Slug],
                Message = "This edition changed during intake. Review its current details." };
        }
        logger.LogInformation("Ingest: {Status} an event edition.", prepared.Result.Status);
        return prepared.Result;
    }

    public async Task<PreparedIngest> PrepareAsync(string url, string? note, IngestSelection? selection, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new(IngestResult.Failed(IngestStatus.FetchFailed, "Enter a public HTTP(S) event URL."), null, null);
        }

        string html;
        try
        {
            (uri, html) = await PublicEventPage.FetchAsync(http, uri, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Ingest: event page fetch failed ({Reason}).", ex.GetType().Name);
            return new(IngestResult.Failed(IngestStatus.FetchFailed, "Couldn't fetch a bounded public event page from that URL."), null, null);
        }

        var page = new SourcePage(uri.AbsoluteUri, SourceSeenOn.Manual, WatchlistSource.Normalize(html), MinConfidence: IngestFloor);
        var extracted = await ExtractAsync(page, ct);

        if (!extracted.IsEvent || string.IsNullOrWhiteSpace(extracted.EventName))
        {
            return new(IngestResult.Failed(IngestStatus.NotAnEvent, "That page doesn't look like a call for speakers."), null, null);
        }

        if (extracted.Confidence < IngestFloor)
        {
            return new(new IngestResult
            {
                Status = IngestStatus.LowConfidence,
                Message = $"Extraction was too weak to trust (confidence {extracted.Confidence}).",
                EventName = extracted.EventName,
                Confidence = extracted.Confidence,
            }, null, null);
        }

        var inventory = await api.GetEventsAsync(ct: ct);
        var edition = EditionResolver.Resolve(extracted.Edition(page.Url), inventory);
        var existing = selection is null
            ? edition.Kind == EditionMatchKind.Matched ? edition.Candidates.Single() : null
            : edition.Candidates.SingleOrDefault(e => e.Slug == selection.Slug && !string.IsNullOrWhiteSpace(selection.ETag) &&
                e.ETag == selection.ETag);
        if (existing is null && (selection is not null || edition.Kind == EditionMatchKind.NeedsReview))
            return new(new IngestResult
            {
                Status = IngestStatus.NeedsReview, EventName = extracted.EventName,
                Message = "Check the event edition and its current details before saving.",
                CandidateSlugs = edition.Candidates.Select(e => e.Slug).ToArray(),
            }, null, null);
        var slug = existing?.Slug ?? edition.Slug!;
        var now = DateTimeOffset.UtcNow;
        var decidedBy = $"{_options.AgentName}-{_options.AgentVersion}-ingest";

        var (upsert, summary, isNew) = DiscoveryAgent.Reconcile(
            existing, extracted, slug, SourceSeenOn.Manual, now, decidedBy, page: page);

        if (upsert is null)
        {
            // do-not-resurface, closed, or no-change: nothing written, but tell the caller why.
            return new(new IngestResult
            {
                Status = IngestStatus.AlreadyTracked,
                Message = $"Already tracked ({summary}).",
                Slug = slug,
                EventName = extracted.EventName,
                Category = existing?.Category,
                Confidence = extracted.Confidence,
            }, null, existing?.ETag);
        }

        // Stamp the human provenance (and any note) onto the record.
        var provenance = string.IsNullOrWhiteSpace(note) ? "Manually ingested" : $"Manually ingested — {note}";
        if (isNew)
            upsert = upsert with { StatusDetail = provenance, Notes = note?.Trim() };

        return new(new IngestResult
        {
            Status = isNew ? IngestStatus.Created : IngestStatus.Updated,
            Message = isNew
                ? $"Tracked \"{extracted.EventName}\" — queued for scoring."
                : $"Updated \"{extracted.EventName}\" ({summary}).",
            Slug = slug,
            EventName = extracted.EventName,
            Category = upsert.Category,
            Confidence = extracted.Confidence,
        }, upsert, existing?.ETag);
    }

    private async Task<ExtractedEvent> ExtractAsync(SourcePage page, CancellationToken ct)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, DiscoveryPrompt.SystemPrompt),
            new(ChatRole.User, DiscoveryPrompt.BuildUserPrompt(page)),
        };

        var chatOptions = new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.Json,
            ModelId = _options.ModelName,
        };

        var response = await chat.GetResponseAsync(messages, chatOptions, ct);
        var raw = response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Text ?? response.Text;
        return DiscoveryAgent.ParseExtracted(raw);
    }
}
