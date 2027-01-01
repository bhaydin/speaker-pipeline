using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpeakerPipeline.Agents.Discovery;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public partial class DiscoveryAgentTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private const string Agent = "discovery-agent-v1";

    // --- Reconcile: new events ----------------------------------------------

    [Fact]
    public void Reconcile_new_event_enters_as_monitor_candidate()
    {
        var extracted = new ExtractedEvent
        {
            IsEvent = true,
            EventName = "Northwoods Tech Summit 2027",
            EventType = EventType.Conference,
            Location = "Minocqua, WI",
            Format = EventFormat.InPerson,
            CfpStatus = CfpStatus.Open,
            CfpDeadline = Now.AddDays(30),
            Confidence = 9,
        };

        var (upsert, summary, isNew) = DiscoveryAgent.Reconcile(
            existing: null, extracted, "northwoods-tech-summit-2027", SourceSeenOn.Sessionize, Now, Agent);

        Assert.True(isNew);
        Assert.Equal("new", summary);
        Assert.NotNull(upsert);
        Assert.Equal(EventCategory.Monitor, upsert!.Category);          // enters the scoring pool
        Assert.Equal(CfpStatus.Open, upsert.CfpStatus);
        Assert.Equal(SourceSeenOn.Sessionize, upsert.SourceSeenOn);
        Assert.Equal(Agent, upsert.DiscoveredByAgent);
        Assert.Equal(Now, upsert.LastVerifiedUtc);
    }

    // --- Reconcile: existing events -----------------------------------------

    [Fact]
    public void Reconcile_do_not_resurface_is_skipped()
    {
        var existing = Event("x", EventCategory.Pass) with { DoNotResurface = true };
        var extracted = new ExtractedEvent { IsEvent = true, EventName = "X", CfpStatus = CfpStatus.Open, Confidence = 9 };

        var (upsert, summary, _) = DiscoveryAgent.Reconcile(existing, extracted, "x", SourceSeenOn.Sessionize, Now, Agent);

        Assert.Null(upsert);
        Assert.Contains("do-not-resurface", summary);
    }

    [Fact]
    public void Reconcile_no_new_information_is_idempotent()
    {
        var existing = Event("x", EventCategory.Monitor) with { CfpStatus = CfpStatus.Open, Location = "Duluth" };
        // Extraction with no fresh signal (Unknown status, null location).
        var extracted = new ExtractedEvent { IsEvent = true, EventName = "X", CfpStatus = CfpStatus.Unknown, Location = null, Confidence = 8 };

        var (upsert, summary, _) = DiscoveryAgent.Reconcile(existing, extracted, "x", SourceSeenOn.Sessionize, Now, Agent);

        Assert.Null(upsert);
        Assert.Equal("no change", summary);
    }

    [Fact]
    public void Reconcile_cfp_status_change_updates_without_touching_category()
    {
        var existing = Event("x", EventCategory.SubmitNow) with { CfpStatus = CfpStatus.Open };
        var extracted = new ExtractedEvent { IsEvent = true, EventName = "X", CfpStatus = CfpStatus.Closed, Confidence = 9 };

        var (upsert, summary, isNew) = DiscoveryAgent.Reconcile(existing, extracted, "x", SourceSeenOn.Sessionize, Now, Agent);

        Assert.False(isNew);
        Assert.NotNull(upsert);
        Assert.Equal(CfpStatus.Closed, upsert!.CfpStatus);
        Assert.Equal(EventCategory.SubmitNow, upsert.Category);   // scoring's decision preserved
        Assert.Contains("CfpStatus", summary);
    }

    [Fact]
    public void Reconcile_unknown_extraction_never_overwrites_known_values()
    {
        var existing = Event("x", EventCategory.Monitor) with { CfpStatus = CfpStatus.Open, Location = "Duluth" };
        var extracted = new ExtractedEvent { IsEvent = true, EventName = "X", CfpStatus = CfpStatus.Unknown, Location = null, Confidence = 8 };

        var (upsert, _, _) = DiscoveryAgent.Reconcile(existing, extracted, "x", SourceSeenOn.Sessionize, Now, Agent);

        Assert.Null(upsert); // nothing to write — the known Open/Duluth values stand
    }

    [Fact]
    public void Reconcile_writes_new_event_under_requested_category()
    {
        var extracted = new ExtractedEvent
        {
            IsEvent = true, EventName = "Maybe Conf 2027", CfpStatus = CfpStatus.Open, Confidence = 3,
        };

        var (upsert, _, isNew) = DiscoveryAgent.Reconcile(
            existing: null, extracted, "maybe-conf-2027", SourceSeenOn.Sessionize, Now, Agent,
            newCategory: EventCategory.Quarantine);

        Assert.True(isNew);
        Assert.NotNull(upsert);
        Assert.Equal(EventCategory.Quarantine, upsert!.Category); // held for review, not a scoring candidate
    }

    [Fact]
    public async Task RunAsync_drops_invalid_candidate_without_extracting_or_upserting()
    {
        var api = new RecordingApiClient();
        var agent = new DiscoveryAgent(
            new ExtractionChatClient(),
            api,
            [new StubSourceAdapter(new DiscoveryCandidate
            {
                Url = "https://example.org/bad",
                Source = SourceSeenOn.Direct,
            })],
            Options.Create(new DiscoveryOptions { AgentName = "discovery-agent", AgentVersion = "test" }),
            Options.Create(new SearchOptions()),
            NullLogger<DiscoveryAgent>.Instance);

        var report = await agent.RunAsync();

        Assert.Empty(report.Changed);
        Assert.Empty(report.Quarantined);
        Assert.Equal(1, report.Funnel.Dropped["invalid_candidate"]);
        Assert.Empty(api.UpsertedEvents);
    }

    [Fact]
    public async Task Url_ingest_keeps_one_record_on_retry_and_scheduled_discovery_reuses_it()
    {
        const string url = "https://organizer.test/cfp";
        const string output = """{"isEvent":true,"eventName":"Pine Summit","eventStartDate":"2028-07-12","cfpStatus":"Open","isOrganizerPage":true,"cfpEvidenceText":"Call now open","eventUrl":"https://organizer.test/","confidence":9}""";
        var api = new RecordingApiClient();
        var options = Options.Create(new DiscoveryOptions());
        using var http = new HttpClient(new PageHandler());
        var ingest = new EventIngestor(http, new ExtractionChatClient(output), api, options, NullLogger<EventIngestor>.Instance);
        var prepared = await ingest.PrepareAsync(url, null, null);
        Assert.Equal(IngestStatus.Created, prepared.Result.Status);
        Assert.Equal("pine-summit-2028", prepared.Facts!.Slug);
        Assert.Null(prepared.ExpectedETag);
        Assert.Empty(api.UpsertedEvents);
        var first = await ingest.IngestAsync(url, "Look at the travel dates");
        Assert.Equal(IngestStatus.Created, first.Status);
        Assert.Equal("pine-summit-2028", first.Slug);
        var retry = await ingest.IngestAsync(url);
        Assert.Equal(IngestStatus.AlreadyTracked, retry.Status);
        Assert.Single(api.UpsertedEvents);
        var repeatPlan = await ingest.PrepareAsync(url, null, null);
        Assert.Equal(IngestStatus.AlreadyTracked, repeatPlan.Result.Status);
        Assert.Null(repeatPlan.Facts);
        Assert.Equal((await api.GetEventAsync(first.Slug!))!.ETag, repeatPlan.ExpectedETag);
        var scheduled = new DiscoveryAgent(new ExtractionChatClient(output), api,
            [new StubSourceAdapter(DiscoveryCandidate.ForPage(new SourcePage(url, SourceSeenOn.Direct, "Call now open")))],
            options, Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance);
        var repeated = await scheduled.RunAsync();
        Assert.Empty(repeated.Changed);
        Assert.Single(api.UpsertedEvents);
    }

    [Fact]
    public async Task Both_ingest_paths_return_review_before_an_ambiguous_edition_can_be_changed()
    {
        const string url = "https://organizer.test/cfp";
        var row = Event("legacy-a", EventCategory.Monitor) with { Name = "Pine Summit 2028", ETag = "\"one\"", CfpUrl = url };
        var api = new RecordingApiClient(row, row with { Slug = "legacy-b", ETag = "\"two\"" });
        var options = Options.Create(new DiscoveryOptions());
        using var http = new HttpClient(new PageHandler());
        const string output = """{"isEvent":true,"eventName":"Pine Summit 2028","cfpStatus":"Open","confidence":9}""";
        var ingest = new EventIngestor(http, new ExtractionChatClient(output), api, options, NullLogger<EventIngestor>.Instance);
        var ambiguous = await ingest.IngestAsync(url);
        Assert.Equal(IngestStatus.NeedsReview, ambiguous.Status);
        Assert.Equal(new[] { "legacy-a", "legacy-b" }, ambiguous.CandidateSlugs);
        var stale = await ingest.IngestReviewedAsync(url, null, new("legacy-a", "\"old\""));
        Assert.Equal(IngestStatus.NeedsReview, stale.Status);
        var ambiguousPlan = await ingest.PrepareAsync(url, null, null);
        Assert.Null(ambiguousPlan.Facts);
        Assert.Null(ambiguousPlan.ExpectedETag);
        var selectedPlan = await ingest.PrepareAsync(url, null, new(row.Slug, row.ETag!));
        Assert.Equal(IngestStatus.Updated, selectedPlan.Result.Status);
        Assert.Equal(row.Slug, selectedPlan.Facts!.Slug);
        Assert.Equal(row.ETag, selectedPlan.ExpectedETag);
        var scheduled = new DiscoveryAgent(new ExtractionChatClient(output), api,
            [new StubSourceAdapter(DiscoveryCandidate.ForPage(new SourcePage(url, SourceSeenOn.Direct, "Call now open")))],
            options, Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance);
        Assert.Equal(1, (await scheduled.RunAsync()).Funnel.Dropped["edition_needs_review"]);
        Assert.Empty(api.UpsertedEvents);
        var confirmed = await ingest.IngestReviewedAsync(url, null, new(row.Slug, row.ETag!));
        Assert.Equal(IngestStatus.Updated, confirmed.Status);
        Assert.Equal(row.Slug, Assert.Single(api.UpsertedEvents).Slug);
    }

    [Fact]
    public async Task Recheck_uses_one_existing_extraction_slot_and_only_writes_availability()
    {
        var year = DateTimeOffset.UtcNow.Year + 1;
        var row = Event("stable", EventCategory.Monitor) with
        {
            Name = $"Pine Summit {year}", CfpUrl = "https://organizer.test/cfp", EventUrl = "https://organizer.test",
            Format = EventFormat.InPerson, Notes = "Prior history", ETag = "\"old\"",
        };
        var board = new OpportunityFixture(new OpportunityRecord { Event = row, ETag = row.ETag! });
        var api = new RecordingApiClient(row);
        using var http = new HttpClient(new PageHandler());
        var otherPage = DiscoveryCandidate.ForPage(new SourcePage("https://other.test/cfp", SourceSeenOn.Manual, "Other"));
        var output = $$"""{"isEvent":true,"eventName":"Pine Summit {{year}}","eventUrl":"https://organizer.test","isOrganizerPage":true,"cfpStatus":"Open","cfpEvidenceText":"Call now open","format":"Virtual","confidence":9}""";
        var chat = new ExtractionChatClient(output);
        var agent = new DiscoveryAgent(chat, api, [new StubSourceAdapter(otherPage)],
            Options.Create(new DiscoveryOptions { MaxTargetsPerRun = 1, MaxCfpRechecksPerRun = 10 }),
            Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance, rechecks: new(http, board));
        var result = await agent.RunAsync();
        Assert.Equal(1, result.Funnel.Dropped["extraction_budget"]);
        Assert.Equal(1, chat.Calls);
        var updated = Assert.Single(api.UpsertedEvents);
        Assert.True(CfpAvailability.IsConfirmedOpen(updated, DateTimeOffset.UtcNow));
        Assert.Equal(EventFormat.InPerson, updated.Format);
        Assert.Equal(row.Notes, updated.Notes);
        Assert.Equal(row.StatusDetail, updated.StatusDetail);
    }

    [Fact]
    public async Task Targeted_recheck_cannot_create_a_mismatched_edition_or_verify_an_aggregator()
    {
        var year = DateTimeOffset.UtcNow.Year + 1;
        var row = Event("stable", EventCategory.Monitor) with { Name = $"Pine Summit {year}", CfpUrl = "https://listings.test/pine" };
        var board = new OpportunityFixture(new OpportunityRecord { Event = row });
        using var http = new HttpClient(new PageHandler());
        var api = new RecordingApiClient(row);
        foreach (var output in new[]
        {
            $$"""{"isEvent":true,"eventName":"Pine Summit {{year}}","cfpStatus":"Open","isOrganizerPage":false,"cfpEvidenceText":"Call now open","eventUrl":"https://organizer.test","confidence":9}""",
            $$"""{"isEvent":true,"eventName":"Pine Summit {{year+1}}","cfpStatus":"Open","isOrganizerPage":true,"cfpEvidenceText":"Call now open","eventUrl":"https://listings.test","confidence":9}""",
        })
        {
            var agent = new DiscoveryAgent(new ExtractionChatClient(output), api, [], Options.Create(new DiscoveryOptions()),
                Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance, rechecks: new(http, board));
            Assert.Equal(1, (await agent.RunAsync()).Funnel.Dropped["recheck_unconfirmed"]);
        }
        Assert.Empty(api.UpsertedEvents);
    }

    [Fact]
    public async Task Unannounced_deferred_edition_is_discovered_only_when_its_series_year_and_organizer_are_confirmed()
    {
        var year = DateTimeOffset.UtcNow.Year;
        var row = Event("stable", EventCategory.Pass) with { Name = $"Pine Summit {year}", EventUrl = "https://organizer.test/pine" };
        var owner = new OpportunityRecord { Event = row, UserStatus = OpportunityStatus.NotPursuing, RevisitYear = year + 1 };
        var board = new OpportunityFixture(owner);
        using var http = new HttpClient(new PageHandler());
        var api = new RecordingApiClient(row);
        var output = $$"""{"isEvent":true,"eventName":"Pine Summit {{year+1}}","cfpStatus":"Open","isOrganizerPage":true,"cfpEvidenceText":"Call now open","eventUrl":"https://organizer.test/pine","confidence":9}""";
        var agent = new DiscoveryAgent(new ExtractionChatClient(output), api, [], Options.Create(new DiscoveryOptions()),
            Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance, rechecks: new(http, board));
        var report = await agent.RunAsync();
        Assert.True(Assert.Single(report.Changed).IsNew);
        var upcoming = Assert.Single(api.UpsertedEvents);
        Assert.NotEqual(row.Slug, upcoming.Slug);
        Assert.Equal(RevisitState.Open, Assert.Single(OpportunityRevisits.Find([owner, new() { Event = upcoming }], DateTimeOffset.UtcNow)).State);
    }

    // --- ClassifyDrop --------------------------------------------------------

    [Theory]
    [InlineData("skipped: do-not-resurface", "do_not_resurface")]
    [InlineData("skipped: cfp closed", "cfp_closed")]
    [InlineData("no change", "unchanged")]
    public void ClassifyDrop_maps_reconcile_summaries_to_reason_codes(string summary, string expected)
        => Assert.Equal(expected, DiscoveryAgent.ClassifyDrop(summary));

    // --- Slugify -------------------------------------------------------------

    [Theory]
    [InlineData("Northwoods Tech Summit 2027", "northwoods-tech-summit-2027")]
    [InlineData("  Great Lakes Cloud Conf  ", "great-lakes-cloud-conf")]
    [InlineData("AI & Agents!", "ai-agents")]
    [InlineData("Driftless.AI.Days", "driftless-ai-days")]
    public void Slugify_produces_stable_kebab_slugs(string name, string expected)
        => Assert.Equal(expected, DiscoveryAgent.Slugify(name));

    // --- ParseExtracted ------------------------------------------------------

    [Fact]
    public void ParseExtracted_reads_valid_json()
    {
        var e = DiscoveryAgent.ParseExtracted("""
            {"isEvent":true,"eventName":"X","cfpStatus":"Open","confidence":7}
            """);
        Assert.True(e.IsEvent);
        Assert.Equal(CfpStatus.Open, e.CfpStatus);
    }

    [Fact]
    public void ParseExtracted_tolerates_json_fences()
    {
        var e = DiscoveryAgent.ParseExtracted("```json\n{\"isEvent\":true,\"eventName\":\"X\"}\n```");
        Assert.True(e.IsEvent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("not json at all")]
    [InlineData("{\"isEvent\": tru")]
    public void ParseExtracted_returns_non_event_on_unusable_output(string content)
        => Assert.False(DiscoveryAgent.ParseExtracted(content).IsEvent);

    // --- HTML normalization --------------------------------------------------

    [Fact]
    public void Normalize_strips_scripts_tags_and_decodes_entities()
    {
        var html = "<html><head><style>.x{}</style></head><body><script>evil()</script>" +
                   "<h1>Contoso&nbsp;Conf</h1><p>Submit &amp; win</p></body></html>";

        var text = WatchlistSource.Normalize(html);

        Assert.DoesNotContain("evil()", text);
        Assert.DoesNotContain("<", text);
        Assert.Contains("Contoso", text);
        Assert.Contains("Submit & win", text);
    }

    [Fact]
    public void Normalize_prefers_main_region_over_chrome()
    {
        var html = "<html><body><nav>Home About <a>Sponsors</a></nav>" +
                   "<main><h1>Contoso Conf</h1><p>CFP closes June 1</p></main>" +
                   "<footer>Cookie banner accept all</footer></body></html>";

        var text = WatchlistSource.Normalize(html);

        Assert.Contains("Contoso Conf", text);
        Assert.Contains("CFP closes June 1", text);
        Assert.DoesNotContain("Cookie banner", text);   // footer chrome dropped
        Assert.DoesNotContain("Sponsors", text);         // nav chrome dropped
    }

    [Fact]
    public void Multiple_session_format_cards_keep_the_surrounding_call_and_deadline()
    {
        const string html = "<h1>Northwoods Data Days</h1><section><article>Keynote</article>" +
            "<article>Hands-on workshop</article></section><section>CFP closes December 21.</section>";

        var page = WatchlistSource.Normalize(html);

        Assert.Contains("Northwoods Data Days", page);
        Assert.Contains("Hands-on workshop", page);
        Assert.Contains("CFP closes December 21.", page);
    }

    [Fact]
    public async Task Organizer_and_directory_reconcile_to_one_edition_with_the_organizers_deadline()
    {
        const string url = "https://organizer.example/2027/call";
        const string listing = "https://directory.example/conferences/pine-2027";
        const string output = """{"isEvent":true,"eventName":"Pine Summit","eventStartDate":"2027-06-11","cfpStatus":"Open","isOrganizerPage":true,"cfpEvidenceText":"Proposals welcome","cfpDeadline":"2027-01-15","deadlinePrecision":"DateOnly","deadlineText":"January 15","cfpUrl":"https://organizer.example/2027/call","confidence":9}""";
        var organizer = DiscoveryCandidate.ForPage(new(url, SourceSeenOn.Direct, "Proposals welcome through January 15"));
        var directory = DiscoveryCandidate.ForExtracted(listing, SourceSeenOn.CommunityDays,
            DiscoveryAgent.ParseExtracted(output), listingUrl: listing);
        var store = new RecordingApiClient();
        var source = new StubSourceAdapter(directory, organizer, organizer);
        var chat = new ExtractionChatClient(output);
        var agent = new DiscoveryAgent(chat, store, [source], Options.Create(new DiscoveryOptions()),
            Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance);

        var report = await agent.RunAsync();

        Assert.Equal(1, report.Funnel.New);
        Assert.Equal(1, chat.Calls);
        Assert.Equal(1, report.Funnel.Dropped["duplicate_page"]);
        var saved = Assert.Single(await store.GetEventsAsync());
        Assert.Equal(url, saved.CfpEvidence!.SourceUrl);
        Assert.Null(saved.SourceSeenOn);
        Assert.Equal("CommunityDays", saved.DiscoveryDirectory);
        Assert.Equal("CommunityDays", saved.DiscoverySource);
        Assert.Equal(listing, saved.DiscoveryListingUrl);
        Assert.NotNull(saved.DiscoveryFirstSeenUtc);
        Assert.Equal(1, report.Funnel.SourceMetrics["new from CommunityDays"]);
        Assert.Equal(1, report.Funnel.SourceMetrics["updated from CommunityDays"]);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        var legacy = JsonSerializer.Deserialize<LegacyEvent>(JsonSerializer.Serialize(saved, json), json);
        Assert.Equal(saved.Slug, legacy!.Slug);
        Assert.Null(legacy.SourceSeenOn);
        Assert.True(saved.CfpEvidence.IsOrganizerSource);
        Assert.Equal(CfpDeadlinePrecision.DateOnly, saved.CfpEvidence.DeadlinePrecision);
        Assert.Equal("January 15", saved.CfpEvidence.DeadlineText);
        Assert.Contains(listing, saved.EditionSourceUrls!);
        Assert.Equal(0, (await agent.RunAsync()).Funnel.New);
    }

    private enum LegacySource { Sessionize, PaperCall, CfpNinja, Meetup, GlobalAI, ConfsTech, Direct, Manual }
    private sealed record LegacyEvent(string Slug, LegacySource? SourceSeenOn);

    [Fact]
    public void Empty_inventory_is_distinct_from_an_unobserved_board()
    {
        var source = new DiscoverySourceMetrics();
        Assert.Empty(source.Metrics);
        source.ObserveBoard([], DateTimeOffset.UtcNow);
        Assert.Equal(1, source.Metrics["source inventory empty"]);
    }

    [Fact]
    public void Source_decline_share_uses_full_observation_windows_and_only_recorded_owner_actions()
    {
        var now = new DateTimeOffset(2027, 2, 1, 12, 0, 0, TimeSpan.Zero);
        OpportunityRecord Row(string slug) => new()
        {
            Event = Event(slug, EventCategory.Monitor) with
            {
                DiscoverySource = "CallingAllPapers", DiscoveryFirstSeenUtc = now.AddDays(-28)
            }
        };
        var recent = Row("recent");
        var untracked = Row("unknown");
        var source = new DiscoverySourceMetrics();
        source.ObserveBoard([
            Row("early") with { FirstOwnerDeclinedAtUtc = now.AddDays(-14), UserTouchedAtUtc = now },
            Row("late") with { FirstOwnerDeclinedAtUtc = now.AddDays(-13) },
            Row("pass") with { SystemVerdict = Recommendation.Pass },
            recent with { Event = recent.Event with { DiscoveryFirstSeenUtc = now.AddDays(-2) }, FirstOwnerDeclinedAtUtc = now },
            untracked with { Event = untracked.Event with { DiscoveryFirstSeenUtc = null, DiscoverySource = "private-marker" } },
        ], now);
        Assert.Equal(3, source.Metrics["owner declined from CallingAllPapers"]);
        Assert.Equal(3, source.Metrics["eligible 14d from CallingAllPapers"]);
        Assert.Equal(1, source.Metrics["declined 14d from CallingAllPapers"]);
        Assert.Equal(3333, source.Metrics["decline basis points 14d from CallingAllPapers"]);
        Assert.DoesNotContain("decline basis points 14d from unknown", source.Metrics.Keys);
        Assert.DoesNotContain(source.Metrics.Keys, key => key.Contains("private-marker", StringComparison.Ordinal));
    }

    [Fact]
    public void Normalize_falls_back_to_whole_page_without_landmarks()
    {
        var html = "<html><body><div><h1>Northwoods Summit</h1></div></body></html>";

        Assert.Contains("Northwoods Summit", WatchlistSource.Normalize(html));
    }

    [Fact]
    public void Normalize_caps_length_at_24k()
    {
        var html = "<main>" + new string('x', 40_000) + "</main>";

        Assert.Equal(24_000, WatchlistSource.Normalize(html).Length);
    }

    private static EventRecord Event(string slug, EventCategory category) => new()
    {
        Slug = slug,
        Name = slug,
        EventType = EventType.Conference,
        Category = category,
        Priority = Priority.Medium,
    };

    private sealed class StubSourceAdapter(params DiscoveryCandidate[] candidates) : ISourceAdapter
    {
        public Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DiscoveryCandidate>>(candidates);
    }

    [Fact]
    public async Task Shortlist_skips_do_not_count_as_emitted_or_dropped_candidates()
    {
        var diagnostics = new DiscoveryDiagnostics();
        var agent = new DiscoveryAgent(new ExtractionChatClient(), new RecordingApiClient(),
            [new ShortlistedSource(diagnostics)], Options.Create(new DiscoveryOptions()), Options.Create(new SearchOptions()),
            NullLogger<DiscoveryAgent>.Instance, diagnostics);

        var report = await agent.RunAsync();
        diagnostics.Reset();

        Assert.Equal(1, report.Funnel.Targets);
        Assert.Equal(1, report.Funnel.New);
        Assert.Empty(report.Funnel.Dropped);
        Assert.Equal(40, report.Funnel.ShortlistSkips["listing"]);
        Assert.Empty(report.Issues!);
    }

    private sealed class ShortlistedSource(DiscoveryDiagnostics diagnostics) : ISourceAdapter
    {
        public Task<IReadOnlyList<DiscoveryCandidate>> FetchAsync(CancellationToken ct = default)
        {
            diagnostics.BudgetSkipped("listing", 40);
            return Task.FromResult<IReadOnlyList<DiscoveryCandidate>>(
                [DiscoveryCandidate.ForExtracted("https://example.org/summit", SourceSeenOn.Direct,
                    new ExtractedEvent { EventName = "Summit 2027", IsEvent = true, Confidence = 9 })]);
        }
    }

    private sealed class PageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("Call now open") });
    }

    private sealed class ExtractionChatClient(string? output = null, Func<string, string>? respond = null) : IChatClient
    {
        public int Calls { get; private set; }
        public ChatClientMetadata Metadata { get; } = new("fake", new Uri("https://fake.invalid"), "fake-model");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            if (respond is not null)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(messages.Last().Text!))));
            return output is not null ? Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, output)))
                : throw new InvalidOperationException("Extraction should not run for invalid candidates.");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class OpportunityFixture(params OpportunityRecord[] board) : IOpportunityApiClient
    {
        public Task<IReadOnlyList<OpportunityRecord>> GetOpportunitiesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OpportunityRecord>>(board);
        public Task<OpportunityRecord?> GetOpportunityAsync(string slug, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetOpportunityHistoryAsync(string slug, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetOpportunityFeedbackAsync(int limit = 20, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OpportunityRecord> ApplyOpportunityActionAsync(string slug, OpportunityActionRequest request, string expectedETag, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OpportunityRecord> PostOpportunityDecisionAsync(OpportunityScoringRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class RecordingApiClient(params EventRecord[] initial) : ISpeakerPipelineApiClient
    {
        public List<EventRecord> UpsertedEvents { get; } = [];
        private readonly Dictionary<string, EventRecord> stored = initial.ToDictionary(e => e.Slug);

        public Task<IReadOnlyList<EventRecord>> GetEventsAsync(IReadOnlyList<EventCategory>? categories = null, TimeSpan? deadlineWindow = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<EventRecord>>([.. stored.Values]);

        public Task<EventRecord?> GetEventAsync(string slug, CancellationToken ct = default) => Task.FromResult(stored.GetValueOrDefault(slug));

        public Task<EventRecord> UpsertEventAsync(EventRecord record, CancellationToken ct = default)
        {
            UpsertedEvents.Add(record);
            stored[record.Slug] = record with { ETag = Guid.NewGuid().ToString() };
            return Task.FromResult(stored[record.Slug]);
        }

        public Task<IReadOnlyList<SubmissionRecord>> GetSubmissionsForEventAsync(string eventSlug, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SubmissionRecord>>([]);
        public Task<SubmissionRecord> UpsertSubmissionAsync(SubmissionRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<IReadOnlyList<TalkRecord>> GetTalksAsync(Lane? lane = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TalkRecord>>([]);
        public Task<TalkRecord?> GetTalkAsync(string slug, CancellationToken ct = default) => Task.FromResult<TalkRecord?>(null);
        public Task<TalkRecord> UpsertTalkAsync(TalkRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<IReadOnlyList<EventRecord>> GetScoringCandidatesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EventRecord>>([]);
        public Task PostScoringDecisionAsync(ScoringDecision decision, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PipelineContext> GetPipelineContextAsync(CancellationToken ct = default) => Task.FromResult(PipelineContext.Empty);
        public Task<IReadOnlyList<TopicRecord>> GetTopicsAsync(TopicStage? stage = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TopicRecord>>([]);
        public Task<TopicRecord?> GetTopicAsync(string topicId, CancellationToken ct = default) => Task.FromResult<TopicRecord?>(null);
        public Task<TopicRecord> UpsertTopicAsync(TopicRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<IReadOnlyList<BlackoutRecord>> GetBlackoutsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BlackoutRecord>>([]);
        public Task<BlackoutRecord> UpsertBlackoutAsync(BlackoutRecord record, CancellationToken ct = default) => Task.FromResult(record);
        public Task<EventRecord> ApplyPipelineActionAsync(string slug, PipelineActionRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<NotificationLogRecord>> GetNotificationsAsync(string period, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<NotificationLogRecord>>([]);
        public Task<NotificationLogRecord> LogNotificationAsync(NotificationLogRecord record, CancellationToken ct = default) => Task.FromResult(record);
    }
}
