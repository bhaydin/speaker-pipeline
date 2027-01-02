using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>
/// The discovery agent (Scout). Pulls watchlist pages, extracts a structured
/// event from each, and reconciles it into the tracker as a Monitor-category
/// candidate (which the Evaluator then scores). New or changed events are
/// written; unchanged ones and the do-not-resurface list are left alone, so the
/// run is idempotent and safe to schedule.
/// </summary>
public sealed partial class DiscoveryAgent
{
    public const string ActivitySourceName = "SpeakerPipeline.Agents.Discovery";
    private static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Below this the extraction is treated as too weak to write.</summary>
    private const int MinConfidence = 4;

    /// <summary>
    /// Candidates within this band below the floor are quarantined for review
    /// rather than dropped: <c>floor-2 .. floor-1</c>.
    /// </summary>
    private const int QuarantineBand = 2;

    private readonly IChatClient _chat;
    private readonly ISpeakerPipelineApiClient _api;
    private readonly IReadOnlyList<ISourceAdapter> _sources;
    private readonly ILogger<DiscoveryAgent> _logger;
    private readonly DiscoveryOptions _options;
    private readonly SearchOptions _searchOptions;
    private readonly DiscoveryDiagnostics _diagnostics;
    private readonly TrackedCfpRechecks? _rechecks;
    private readonly TimeProvider _timeProvider;
    private readonly IOperationsApiClient? _reviews;
    private readonly StandingOpportunitySource? _standing;

    public DiscoveryAgent(
        IChatClient chat,
        ISpeakerPipelineApiClient api,
        IEnumerable<ISourceAdapter> sources,
        IOptions<DiscoveryOptions> options,
        IOptions<SearchOptions> searchOptions,
        ILogger<DiscoveryAgent> logger, DiscoveryDiagnostics? diagnostics = null, TrackedCfpRechecks? rechecks = null,
        TimeProvider? timeProvider = null, IOperationsApiClient? reviews = null, StandingOpportunitySource? standing = null)
    {
        _chat = chat;
        _api = api;
        _sources = [.. sources];
        _options = options.Value;
        _searchOptions = searchOptions.Value;
        _logger = logger;
        _diagnostics = diagnostics ?? new DiscoveryDiagnostics();
        _rechecks = rechecks;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reviews = reviews;
        _standing = standing;
    }

    public async Task<DiscoveryRunReport> RunAsync(CancellationToken ct = default)
    {
        using var runActivity = ActivitySource.StartActivity("discovery.run");
        _diagnostics.Reset();
        runActivity?.SetTag("agent.name", _options.AgentName);

        var candidates = new List<DiscoveryCandidate>();
        var coverage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in _sources)
        {
            var fetched = await source.FetchAsync(ct);
            coverage[source.GetType().Name] = fetched.Count;
            candidates.AddRange(fetched);
        }
        var decidedBy = $"{_options.AgentName}-{_options.AgentVersion}";
        var now = _timeProvider.GetUtcNow();
        var sourceMetrics = new DiscoverySourceMetrics();
        IReadOnlyList<SeriesForecast> forecasts = [];
        var reviews = _reviews is null ? null : new EditionReviewQueue(_reviews, now);
        if (reviews is not null) await reviews.LoadAsync(ct);
        IReadOnlyList<EventRecord>? inventory = null;
        var paused = new HashSet<string>(StringComparer.Ordinal);
        var checkStanding = _standing is not null && _options.StandingOpportunities.Count > 0 && _options.MaxStandingChecksPerRun > 0;
        if (_rechecks is not null && (_options.MaxCfpRechecksPerRun > 0 || checkStanding) && _options.MaxTargetsPerRun > 0)
        {
            try
            {
                var board = await _rechecks.ReadAsync(ct);
                sourceMetrics.ObserveBoard(board, now);
                inventory = board.Select(OpportunityMapping.Project).ToArray();
                foreach (var item in board.Where(o => o.IsSnoozed(now))) paused.Add(item.Slug);
                // A search lead cannot stand in for an edition-bound recheck or take its extraction slot.
                var baselinePages = candidates.Where(c => c.Page is not null && c.DiscoveredVia is null).Select(c => c.Url);
                if (_options.MaxCfpRechecksPerRun > 0)
                    forecasts = await _rechecks.ForecastAsync(board, _options, now, _diagnostics, ct);
                var targets = await _rechecks.FetchAsync(board, baselinePages, now,
                    Math.Min(_options.MaxCfpRechecksPerRun, _options.MaxTargetsPerRun), _diagnostics, ct, forecasts);
                coverage[nameof(TrackedCfpRechecks)] = targets.Count;
                candidates.InsertRange(0, targets);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.ServiceUnavailable)
            {
                // The legacy-only API has no opportunity inventory.
                _diagnostics.Add("cfp-recheck", "inventory_unavailable");
            }
        }
        var existing = (inventory ?? await _api.GetEventsAsync(ct: ct)).ToDictionary(e => e.Slug, StringComparer.OrdinalIgnoreCase);
        int pageCalls = 0;
        if (checkStanding)
        {
            var reserved = candidates.Count(c => c.Recheck is not null);
            var standing = await _standing!.FetchAsync(_options, existing.Values, paused, now,
                _options.MaxTargetsPerRun - reserved, _diagnostics, ct);
            pageCalls = standing.Attempts;
            coverage[nameof(StandingOpportunitySource)] = standing.Candidates.Count;
            candidates.InsertRange(reserved, standing.Candidates);
        }
        var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in existing.Values)
            if (row.CfpEvidence is { IsOrganizerSource: true, SeriesSchedule: not null } series)
                groupNames[series.SourceUrl] = row.Name;
        foreach (var candidate in candidates)
            if (candidate.GroupName is { } name && EditionResolver.PageKey(candidate.Page?.Url) is { } groupUrl)
                groupNames[groupUrl] = name;
        if (candidates.Count == 0) _diagnostics.Add("discovery", "zero_candidates");

        var changed = new List<DiscoveryResult>();
        var quarantined = new List<DiscoveryResult>();
        var dropped = new Dictionary<string, int>(StringComparer.Ordinal);
        var bySource = new Dictionary<string, int>(StringComparer.Ordinal);
        long inputTokens = 0, outputTokens = 0;
        var usageComplete = true;
        int extractedCount = 0, passedFloor = 0;
        var processedPages = new HashSet<string>(StringComparer.Ordinal);

        void Drop(string reason) => dropped[reason] = dropped.GetValueOrDefault(reason) + 1;

        // Preserve the baseline order and budget for rechecks, watchlists, and organizer directories.
        // Broad-search pages can use the remaining extraction slots.
        foreach (var candidate in candidates.OrderBy(c => c.DiscoveredVia is not null))
        {
            var sourceName = candidate.Standing is null ? candidate.Source.ToString() : "Standing";
            bySource[sourceName] = bySource.GetValueOrDefault(sourceName) + 1;
            if (reviews is not null && await reviews.AlreadyReviewedAsync(candidate, ct))
            {
                Drop("edition_already_reviewed");
                continue;
            }

            // Structured feeds arrive pre-extracted (no LLM); raw pages are extracted here.
            ExtractedEvent extracted;
            if (candidate is { Extracted: { } structured, Page: null })
            {
                extracted = structured;
            }
            else if (candidate is { Extracted: null, Page: { } page })
            {
                if (EditionResolver.PageKey(page.Url) is { } key && !processedPages.Add(key))
                {
                    Drop("duplicate_page");
                    continue;
                }
                if (pageCalls >= _options.MaxTargetsPerRun)
                {
                    Drop("extraction_budget");
                    continue;
                }
                pageCalls++;
                try
                {
                    var (e, inTok, outTok, knownUsage) = await ExtractAsync(page, ct);
                    extracted = e;
                    inputTokens += inTok;
                    outputTokens += outTok;
                    usageComplete &= knownUsage;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    usageComplete = false;
                    _logger.LogWarning("Discovery: extraction from {Source} failed ({Failure}).", candidate.Source, ex.GetType().Name);
                    Drop("extract_failed");
                    _diagnostics.Add("extraction", "extract_failed");
                    continue;
                }
            }
            else
            {
                _logger.LogWarning(
                    "Discovery: dropped invalid candidate from {Source} (hasPage={HasPage}, hasExtracted={HasExtracted})",
                    candidate.Source,
                    candidate.Page is not null,
                    candidate.Extracted is not null);
                Drop("invalid_candidate");
                _diagnostics.Add("discovery", "invalid_candidate");
                continue;
            }

            if (!extracted.IsEvent || string.IsNullOrWhiteSpace(extracted.EventName))
            {
                Drop("not_event");
                continue;
            }
            extractedCount++;

            CfpSeriesSchedule? schedule = null;
            if (candidate.Page is { } groupPage && EditionResolver.PageKey(groupPage.Url) is { } groupCall
                && groupNames.TryGetValue(groupCall, out var groupName))
            {
                // The organizer accepts proposals for the series. A listed meeting is not an edition or booking.
                extracted = extracted with { EventName = groupName, EventType = EventType.UserGroup,
                    EventStartDate = null, EventEndDate = null, CfpUrl = groupCall };
                if (ObserveCfp(extracted, groupPage, now)?.IsOrganizerSource != true)
                {
                    Drop("group_call_unconfirmed");
                    continue;
                }
                schedule = SessionizeGroupsSource.DescribeSchedule(groupPage, now) ?? new CfpSeriesSchedule(null, false);
            }
            if (candidate.Recheck?.Forecast is { } forecast)
            {
                var verified = VerifySeriesPage(forecast, extracted, candidate.Page!, now);
                if (verified is null)
                {
                    Drop("recheck_unconfirmed");
                    continue;
                }
                extracted = verified;
            }
            if (reviews?.IsSuppressed(candidate, extracted) == true)
            {
                Drop("edition_review_suppressed");
                continue;
            }
            var edition = schedule is null ? EditionResolver.Resolve(extracted.Edition(candidate.Url), existing.Values)
                : ResolveGroupCall(extracted, candidate.Url, existing.Values);
            // A prior owner decision still governs changed terms even if only one match remains.
            if (reviews?.RequiresStandingReview(candidate) == true)
                edition = new(EditionMatchKind.NeedsReview, null, edition.Candidates);
            // Undated programs use their curated organizer URL and name. Never merge a dated CFP by URL alone.
            else if (candidate.Standing is not null && edition.Candidates is [var program] && program.IsStanding &&
                EditionResolver.PageKey(program.EventUrl) == candidate.Url &&
                string.Equals(program.Name, extracted.EventName, StringComparison.OrdinalIgnoreCase))
                edition = new(EditionMatchKind.Matched, program.Slug, [program]);
            if (reviews is not null && edition.Kind == EditionMatchKind.New
                && EditionReviewQueue.Overlaps(extracted, existing.Values) is { Length: > 0 } overlaps)
                edition = new(EditionMatchKind.NeedsReview, null, overlaps);
            if (edition.Kind == EditionMatchKind.NeedsReview)
            {
                Drop("edition_needs_review");
                if (reviews is null) _diagnostics.Add("discovery", "edition_needs_review");
                else
                {
                    var proposal = candidate.Standing is { } offered ? offered.Reconcile(null, extracted, "review", now, decidedBy).Upsert
                        : Reconcile(null, extracted, "review", candidate.Source, now, decidedBy,
                        candidate.DiscoveredVia, page: candidate.Page, sourceUrl: candidate.Url, listingUrl: candidate.ListingUrl,
                        seriesSchedule: schedule).Upsert;
                    await reviews.ObserveAsync(candidate, extracted, edition.Candidates, proposal, ct);
                }
                continue;
            }
            var slug = edition.Slug!;
            var current = edition.Candidates.SingleOrDefault();

            var floor = candidate.Page?.MinConfidence ?? MinConfidence;
            if (candidate.Recheck is { Forecast: null } target)
            {
                var observed = ObserveCfp(extracted, candidate.Page, now);
                if (observed?.IsOrganizerSource != true || extracted.Confidence < floor ||
                    !existing.TryGetValue(target.Slug, out var sourceRow) ||
                    (target.RevisitYear is null ? current?.Slug != target.Slug :
                        !IsTargetEdition(sourceRow, extracted, target.RevisitYear.Value)))
                {
                    Drop("recheck_unconfirmed");
                    continue;
                }
            }
            if (extracted.Confidence < floor)
            {
                // Quarantine tier: hold genuinely-new candidates in the band just
                // under the floor for review instead of dropping them silently. An
                // event that already exists keeps its own category.
                if (current is null && extracted.Confidence >= floor - QuarantineBand)
                {
                    var (qUpsert, qSummary, _) = Reconcile(
                        null, extracted, slug, candidate.Source, now, decidedBy, candidate.DiscoveredVia,
                        newCategory: EventCategory.Quarantine, page: candidate.Page, sourceUrl: candidate.Url,
                        listingUrl: candidate.ListingUrl, seriesSchedule: schedule);
                    if (qUpsert is null)
                    {
                        Drop(ClassifyDrop(qSummary));
                        continue;
                    }
                    if (await TryUpsertAsync(qUpsert, slug, ct) is { } saved)
                    {
                        existing[slug] = saved;
                        sourceMetrics.RecordWrite(saved, "quarantined");
                        quarantined.Add(new DiscoveryResult(
                            slug, extracted.EventName, IsNew: true,
                            $"quarantined (confidence {extracted.Confidence} < floor {floor})"));
                        _logger.LogInformation("Discovery: quarantined {Slug} (confidence {Confidence} < floor {Floor})",
                            slug, extracted.Confidence, floor);
                    }
                    continue;
                }

                _logger.LogInformation("Discovery: dropped candidate from {Source} (confidence={Confidence} < floor={Floor})",
                    candidate.Source, extracted.Confidence, floor);
                Drop("low_confidence");
                continue;
            }
            passedFloor++;

            if (current?.IsStanding == true && candidate.Standing is null)
            {
                Drop("standing_route_protected");
                continue;
            }
            var (upsert, summary, isNew) = candidate.Standing is { } route
                ? route.Reconcile(current, extracted, slug, now, decidedBy)
                : Reconcile(current, extracted, slug, candidate.Source, now, decidedBy,
                candidate.DiscoveredVia, page: candidate.Page, sourceUrl: candidate.Url, listingUrl: candidate.ListingUrl,
                seriesSchedule: schedule);
            if (upsert is not null && current is not null && candidate.Recheck is not null)
            {
                // A targeted availability check has no authority to update unrelated event facts.
                upsert = current with
                {
                    CfpStatus = upsert.CfpStatus, CfpDeadline = upsert.CfpDeadline, CfpEvidence = upsert.CfpEvidence,
                    LastVerifiedUtc = upsert.LastVerifiedUtc,
                };
                if (upsert.CfpStatus == current.CfpStatus && upsert.CfpDeadline == current.CfpDeadline &&
                    upsert.CfpEvidence == current.CfpEvidence) upsert = null;
                summary = upsert is null ? "no change" : "Organizer CFP rechecked";
            }
            if (upsert is null)
            {
                Drop(ClassifyDrop(summary));
                continue;
            }

            if (await TryUpsertAsync(upsert, slug, ct) is { } updated)
            {
                existing[slug] = updated;
                sourceMetrics.RecordWrite(updated, isNew ? "new" : "updated");
                changed.Add(new DiscoveryResult(slug, extracted.EventName, isNew, summary));
                _logger.LogInformation("Discovery: {Verb} {Slug} ({Summary})", isNew ? "new" : "updated", slug, summary);
            }
        }

        var funnel = new DiscoveryFunnel
        {
            Targets = candidates.Count,
            Extracted = extractedCount,
            PassedFloor = passedFloor,
            New = changed.Count(r => r.IsNew),
            Updated = changed.Count(r => !r.IsNew),
            Quarantined = quarantined.Count,
            Dropped = dropped,
            ShortlistSkips = new Dictionary<string, int>(_diagnostics.ShortlistSkips, StringComparer.Ordinal),
            CandidatesBySource = bySource,
            SourceMetrics = new Dictionary<string, long>(sourceMetrics.Metrics.Concat(_diagnostics.AttemptedReads)
                .Concat(_diagnostics.SuccessfulReads)) { ["pending edition reviews"] = reviews?.Pending ?? 0 },
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            UsageComplete = usageComplete,
            SearchQueries = _diagnostics.SearchAttempts,
            SearchEmptyQueries = _diagnostics.SearchEmptyQueries,
            SearchHitQueries = _diagnostics.SearchHitQueries,
            ConfiguredSearchQueries = _searchOptions.RunDuringDiscovery ? _searchOptions.QueriesForRun().Count() : 0,
        };

        runActivity?.SetTag("candidates.fetched", candidates.Count);
        runActivity?.SetTag("events.changed", changed.Count);
        runActivity?.SetTag("events.quarantined", quarantined.Count);
        runActivity?.SetTag("tokens.total", funnel.TotalTokens);
        _logger.LogInformation(
            "Discovery run complete. {Changed} changed, {Quarantined} quarantined from {Candidates} candidates. Tokens={Tokens}, searchQueries={Queries}.",
            changed.Count, quarantined.Count, candidates.Count, funnel.TotalTokens, funnel.SearchQueries);

        return new DiscoveryRunReport(changed, quarantined, funnel, _diagnostics.Snapshot(), coverage)
        {
            MissingSeries = SeriesForecast.Missing(forecasts, existing.Values, now),
        };
    }

    internal static EditionResolution ResolveGroupCall(ExtractedEvent extracted, string page, IEnumerable<EventRecord> records)
    {
        var url = EditionResolver.PageKey(page);
        var matches = records.Where(r => url is not null && EditionResolver.PageKey(r.CfpUrl) == url).ToArray();
        if (matches.Length == 0) return EditionResolver.Resolve(extracted.Edition(page), records);
        if (matches is [var row] && (row.CfpEvidence?.SeriesSchedule is not null
            || row.EventType is EventType.UserGroup or EventType.CommunityChapter && row.EventDateStart is null && row.EventDateEnd is null))
            return new(EditionMatchKind.Matched, row.Slug, matches);
        return new(EditionMatchKind.NeedsReview, null, matches);
    }

    internal static ExtractedEvent? VerifySeriesPage(SeriesForecast forecast, ExtractedEvent extracted, SourcePage page, DateTimeOffset now)
    {
        if (extracted.Confidence < (page.MinConfidence ?? MinConfidence) ||
            !IsTargetEdition(forecast.Prior, extracted, forecast.Year) ||
            ObserveCfp(extracted, page, now) is not { IsOrganizerSource: true } evidence) return null;
        // A predicted URL is not evidence. The fetched page must identify the actual edition.
        if (!forecast.IdentifiedOnPage(extracted, page.Content)) return null;
        var supported = SearchDeadlineEvidence.SupportedCutoff(evidence);
        if (!forecast.HasUnambiguousCall(page.Content, supported)) return null;
        return extracted with { CfpDeadline = supported.Deadline, DeadlinePrecision = supported.DeadlinePrecision };
    }

    private static bool IsTargetEdition(EventRecord source, ExtractedEvent extracted, int targetYear)
    {
        var observedEdition = source with { Name = extracted.EventName, EventDateStart = extracted.EventStartDate, EditionNameAliases = null };
        return EditionResolver.EditionYear(observedEdition) == targetYear && EditionResolver.SameSeries(source, observedEdition);
    }

    /// <summary>Maps a null-upsert reconcile summary to a stable funnel drop code.</summary>
    internal static string ClassifyDrop(string summary)
    {
        if (summary.Contains("do-not-resurface", StringComparison.OrdinalIgnoreCase))
        {
            return "do_not_resurface";
        }
        if (summary.Contains("cfp closed", StringComparison.OrdinalIgnoreCase))
        {
            return "cfp_closed";
        }
        if (summary == "skipped: search page unconfirmed") return "search_unconfirmed";
        return "unchanged";
    }

    private async Task<EventRecord?> TryUpsertAsync(EventRecord upsert, string slug, CancellationToken ct)
    {
        try
        {
            return await _api.UpsertEventAsync(upsert, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Discovery: failed to upsert {Slug}", slug);
            _diagnostics.Add("storage", "write_failed");
            return null;
        }
    }

    private async Task<(ExtractedEvent Extracted, long InputTokens, long OutputTokens, bool KnownUsage)> ExtractAsync(SourcePage page, CancellationToken ct)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, DiscoveryPrompt.SystemPrompt),
            new(ChatRole.User, DiscoveryPrompt.BuildUserPrompt(page)),
        };

        var options = new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.Json,
            ModelId = _options.ModelName,
        };

        var response = await _chat.GetResponseAsync(messages, options, ct);
        var raw = response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Text ?? response.Text;
        return (ParseExtracted(raw), response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0,
            response.Usage?.InputTokenCount is not null && response.Usage.OutputTokenCount is not null);
    }

    internal static ExtractedEvent ParseExtracted(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new ExtractedEvent { IsEvent = false };
        }

        var trimmed = rawJson.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            if (firstNewline >= 0)
            {
                trimmed = trimmed[(firstNewline + 1)..];
                if (trimmed.EndsWith("```", StringComparison.Ordinal))
                {
                    trimmed = trimmed[..^3];
                }
            }
            else
            {
                // One-line fence (e.g. ```json{...}```) — fall back to extracting the JSON object bounds.
                var firstBrace = trimmed.IndexOf('{');
                var lastBrace = trimmed.LastIndexOf('}');
                if (firstBrace >= 0 && lastBrace > firstBrace)
                {
                    trimmed = trimmed[firstBrace..(lastBrace + 1)];
                }
            }

            trimmed = trimmed.Trim();
        }

        try
        {
            return JsonSerializer.Deserialize<ExtractedEvent>(trimmed, JsonOpts)
                ?? new ExtractedEvent { IsEvent = false };
        }
        catch (JsonException)
        {
            // A garbled page is a skip, not a failure — the run continues.
            return new ExtractedEvent { IsEvent = false };
        }
    }

    /// <summary>
    /// Merges an extracted event with what the tracker already holds. New events
    /// enter as Monitor candidates; the do-not-resurface list is skipped; an
    /// existing event is updated only when the extraction carries new information
    /// that actually differs — and never has its Category/Priority/DoNotResurface
    /// overwritten (those belong to scoring and to Brian). Returns a null upsert
    /// when there is nothing to write, which keeps the run idempotent.
    /// </summary>
    internal static (EventRecord? Upsert, string ChangeSummary, bool IsNew) Reconcile(
        EventRecord? existing, ExtractedEvent extracted, string slug, SourceSeenOn source, DateTimeOffset now, string decidedBy,
        string? discoveredVia = null, EventCategory newCategory = EventCategory.Monitor,
        SourcePage? page = null, string? sourceUrl = null, string? listingUrl = null, CfpSeriesSchedule? seriesSchedule = null)
    {
        var pageKey = EditionResolver.PageKey(sourceUrl ?? page?.Url);
        var observed = ObserveCfp(extracted, page, now);
        if (existing?.DoNotResurface == true)
        {
            return (null, "skipped: do-not-resurface", false);
        }
        var fromSearch = !string.IsNullOrWhiteSpace(discoveredVia);
        if (fromSearch)
        {
            if (existing is null && extracted.CfpStatus == CfpStatus.Closed)
                return (null, "skipped: cfp closed", false);
            if (observed?.IsOrganizerSource != true)
                return (null, "skipped: search page unconfirmed", false);

            observed = SearchDeadlineEvidence.SupportedCutoff(observed);
            extracted = extracted with { CfpDeadline = observed.Deadline };
        }
        if (observed is { IsOrganizerSource: true })
            observed = observed with { SeriesSchedule = seriesSchedule ??
                (existing?.CfpEvidence?.SourceUrl == observed.SourceUrl ? existing.CfpEvidence.SeriesSchedule : null) };
        if (page is null && extracted.CfpStatus != CfpStatus.Unknown && EditionResolver.PageKey(listingUrl) is { } listing)
        {
            observed = new(listing, now, extracted.CfpStatus, extracted.CfpDeadline, extracted.DeadlinePrecision,
                extracted.DeadlineText, IsOrganizerSource: false);
        }
        if (existing is null)
        {
            // Earlier API and dashboard versions use a closed string enum. Keep new publishers readable on rollback.
            var newDirectory = source is SourceSeenOn.CallingAllPapers or SourceSeenOn.CommunityDays;
            var created = new EventRecord
            {
                Slug = slug,
                Name = extracted.EventName,
                EventType = extracted.EventType,
                Category = newCategory, // Monitor enters the scoring pool; Quarantine holds for review
                Priority = Priority.NA,
                FocusFit = extracted.FocusFit,
                EventDateStart = extracted.EventStartDate,
                EventDateEnd = extracted.EventEndDate,
                CfpDeadline = extracted.CfpDeadline,
                CfpUrl = extracted.CfpUrl,
                CfpStatus = extracted.CfpStatus,
                CfpEvidence = observed,
                EditionSourceUrls = pageKey is null ? null : [pageKey],
                EventUrl = extracted.EventUrl,
                Location = extracted.Location,
                Format = extracted.Format,
                TravelBurden = extracted.TravelBurden,
                SourceSeenOn = newDirectory ? null : source,
                DiscoveryDirectory = newDirectory ? source.ToString() : null,
                DiscoverySource = fromSearch ? "Search" : source.ToString(),
                DiscoveryFirstSeenUtc = now,
                DiscoveryListingUrl = EditionResolver.PageKey(listingUrl) ?? pageKey,
                LastVerifiedUtc = now,
                DiscoveredByAgent = decidedBy,
                StatusDetail = fromSearch ? "Discovered via search" : "Discovered",
            };
            return (created, "new", true);
        }

        // Only NEW information that differs counts as a change — a null/Unknown
        // extraction means "no fresh signal", so it never overwrites known data.
        var changes = new List<string>();
        var status = extracted.CfpStatus != CfpStatus.Unknown ? extracted.CfpStatus : existing.CfpStatus;
        // A fresh official search observation may supersede an advisory listing with an unknown cutoff.
        var deadline = fromSearch ? observed!.Deadline : extracted.CfpDeadline ?? existing.CfpDeadline;
        var evidence = observed ?? existing.CfpEvidence;
        if (observed is { IsOrganizerSource: true } latest && existing.CfpEvidence is { IsOrganizerSource: true } previous)
        {
            var other = latest.SourceUrl == previous.SourceUrl ? previous.Conflict : new CfpConflictingSource(
                previous.SourceUrl, previous.CheckedAtUtc, previous.Status, previous.Deadline, previous.DeadlinePrecision, previous.DeadlineText);
            if (other is not null && now - other.CheckedAtUtc <= CfpAvailability.MaxEvidenceAge &&
                (other.Status != latest.Status || DeadlinesConflict(other.Deadline, other.DeadlinePrecision, latest.Deadline, latest.DeadlinePrecision)))
            {
                status = CfpStatus.RevalidateLive;
                evidence = latest with { Conflict = other };
            }
        }
        if (existing.CfpEvidence is { IsOrganizerSource: true } official && observed?.IsOrganizerSource != true)
        {
            evidence = official;
            if ((extracted.CfpStatus != CfpStatus.Unknown && extracted.CfpStatus != official.Status) ||
                DeadlinesConflict(official.Deadline, official.DeadlinePrecision, extracted.CfpDeadline, extracted.DeadlinePrecision))
                status = CfpStatus.RevalidateLive;
            else status = existing.CfpStatus;
            deadline = existing.CfpDeadline;
        }
        if (observed is { IsOrganizerSource: true, DeadlinePrecision: CfpDeadlinePrecision.Rolling }) deadline = null;
        if (status != existing.CfpStatus)
        {
            changes.Add($"CfpStatus {existing.CfpStatus?.ToString() ?? "null"}->{status}");
        }
        if (existing.CfpDeadline != deadline)
        {
            changes.Add("CfpDeadline");
        }
        if (extracted.Location is not null && !string.Equals(existing.Location, extracted.Location, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add("Location");
        }
        if (extracted.Format is not null && existing.Format != extracted.Format)
        {
            changes.Add("Format");
        }
        if (extracted.CfpUrl is not null && !string.Equals(existing.CfpUrl, extracted.CfpUrl, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add("CfpUrl");
        }
        if (extracted.EventStartDate is { } start && existing.EventDateStart != start) changes.Add("EventDateStart");
        if (extracted.EventEndDate is { } end && existing.EventDateEnd != end) changes.Add("EventDateEnd");
        if (extracted.EventUrl is not null && existing.EventUrl is null) changes.Add("EventUrl");
        bool addSource = pageKey is not null && !(existing.EditionSourceUrls ?? []).Contains(pageKey, StringComparer.Ordinal);
        bool addAlias = !string.Equals(existing.Name, extracted.EventName, StringComparison.OrdinalIgnoreCase)
            && !(existing.EditionNameAliases ?? []).Contains(extracted.EventName, StringComparer.OrdinalIgnoreCase);
        if (addSource || addAlias) changes.Add("Edition identity");
        var refresh = evidence != existing.CfpEvidence && evidence is not null &&
            (existing.CfpEvidence is null || evidence with { CheckedAtUtc = existing.CfpEvidence.CheckedAtUtc } != existing.CfpEvidence ||
                evidence.IsOrganizerSource && evidence.CheckedAtUtc.UtcDateTime.Date != existing.CfpEvidence.CheckedAtUtc.UtcDateTime.Date);

        if (changes.Count == 0 && !refresh)
        {
            return (null, "no change", false);
        }

        var summary = changes.Count == 0 ? "CFP evidence verified" : string.Join("; ", changes);
        var updated = existing with
        {
            CfpStatus = status,
            CfpDeadline = deadline,
            CfpEvidence = refresh ? evidence : existing.CfpEvidence,
            EventDateStart = extracted.EventStartDate ?? existing.EventDateStart,
            EventDateEnd = extracted.EventEndDate ?? existing.EventDateEnd,
            EventUrl = existing.EventUrl ?? extracted.EventUrl,
            EditionSourceUrls = addSource ? [.. existing.EditionSourceUrls ?? [], pageKey!] : existing.EditionSourceUrls,
            EditionNameAliases = addAlias ? [.. existing.EditionNameAliases ?? [], extracted.EventName] : existing.EditionNameAliases,
            Location = extracted.Location ?? existing.Location,
            Format = extracted.Format ?? existing.Format,
            CfpUrl = extracted.CfpUrl ?? existing.CfpUrl,
            LastVerifiedUtc = now,
            DiscoveredByAgent = existing.DiscoveredByAgent ?? decidedBy,
            StatusDetail = fromSearch || changes.Count == 0 ? existing.StatusDetail : $"Updated by discovery: {summary}",
        };
        return (updated, summary, false);
    }

    private static CfpEvidenceRecord? ObserveCfp(ExtractedEvent extracted, SourcePage? page, DateTimeOffset now)
    {
        if (page is null || extracted.CfpStatus == CfpStatus.Unknown || EditionResolver.PageKey(page.Url) is not { } url ||
            string.IsNullOrWhiteSpace(extracted.CfpEvidenceText) || !page.Content.Contains(extracted.CfpEvidenceText,
                StringComparison.OrdinalIgnoreCase)) return null;
        var host = new Uri(url).IdnHost;
        var official = (extracted.IsOrganizerPage && (UrlCanonicalizer.IsSessionize(url) ||
            new[] { extracted.CfpUrl, extracted.EventUrl }.Any(link =>
                Uri.TryCreate(link, UriKind.Absolute, out var uri) && string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase))))
            || (EditionResolver.PageKey(extracted.CfpUrl) == url && UrlCanonicalizer.IsHostedSessionizeCall(new Uri(url), page.Content));
        var text = extracted.DeadlineText?.Trim();
        if (text is not { Length: > 0 and <= 400 } || !page.Content.Contains(text, StringComparison.OrdinalIgnoreCase)) text = null;
        var precision = text is null ? CfpDeadlinePrecision.Unknown : extracted.DeadlinePrecision;
        return new(url, now, extracted.CfpStatus, extracted.CfpDeadline, precision, text, official);
    }

    private static bool DeadlinesConflict(DateTimeOffset? first, CfpDeadlinePrecision firstPrecision,
        DateTimeOffset? second, CfpDeadlinePrecision secondPrecision)
    {
        if (first is null || second is null || first == second) return false;
        if (firstPrecision == CfpDeadlinePrecision.DateOnly && secondPrecision == CfpDeadlinePrecision.DateOnly)
            return first.Value.Date != second.Value.Date;
        if (firstPrecision != CfpDeadlinePrecision.DateOnly && secondPrecision != CfpDeadlinePrecision.DateOnly)
            return first != second;
        // Directory dates lack a zone. A UTC timestamp may land on either side of local midnight.
        var date = firstPrecision == CfpDeadlinePrecision.DateOnly ? first.Value.Date : second.Value.Date;
        var utc = firstPrecision == CfpDeadlinePrecision.DateOnly ? second.Value.UtcDateTime : first.Value.UtcDateTime;
        var earliestUtc = date.Ticks - TimeSpan.FromHours(14).Ticks;
        var latestUtcExclusive = date.Ticks + TimeSpan.FromHours(36).Ticks;
        return utc.Ticks < earliestUtc || utc.Ticks >= latestUtcExclusive;
    }

    /// <summary>Kebab-cases an event name into a stable slug (the tracker's row key).</summary>
    internal static string Slugify(string name)
    {
        var slug = NonSlugChars().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        return slug;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlugChars();
}
