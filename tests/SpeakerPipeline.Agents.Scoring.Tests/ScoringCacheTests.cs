using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Scoring.Tests;

public sealed class ScoringCacheTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly EventRecord Event = new()
    {
        Slug = "agentops-2027", Name = "AgentOps Operations", Notes = "Tracing and evaluations in production agents",
        EventType = EventType.Conference, Category = EventCategory.Monitor, Priority = Priority.Medium,
        CfpDeadline = Now.AddDays(30), EventDateStart = Now.AddDays(100), ETag = "first", ScoringInputRevision = 1
    };
    private static readonly CatalogSource Source = new("source", "talk.yaml", "commit", "hash");
    private static readonly CatalogSnapshot Catalog = new()
    {
        GenerationId = "first", Talks = [new() { TalkId = "agentops", CurrentVersionId = "v1", Title = "AgentOps", Abstract = "Tracing and evaluations", Source = Source }]
    };
    private static ScoringInput Input(EventRecord? ev = null, PipelineContext? context = null, CatalogSnapshot? catalog = null,
        IReadOnlyList<OpportunityHistoryEntry>? feedback = null, ScoringAgentOptions? options = null)
        => ScoringInput.Prepare(ev ?? Event, [], context ?? new() { AsOfUtc = Now }, catalog ?? Catalog, feedback ?? [], options ?? new());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Persisted_inferences_do_not_invalidate_the_cache_or_overwrite_existing_classification(bool supplied)
    {
        var original = Event with
        {
            FocusFit = supplied ? [Lane.HybridAgents, Lane.M365Governance] : [],
            Audience = supplied ? "Business leaders" : null,
        };
        var chat = new FakeChatClient();
        chat.Enqueue("""
            {"recommendation":"Monitor","rationale":"Check details","fitScore":7,"effortScore":3,
             "confidenceScore":7,"suggestedLane":"AgentOps","audience":"Platform engineers"}
            """);
        var agent = new ScoringAgent(chat, new FakeApiClient(), Options.Create(new ScoringAgentOptions()), NullLogger<ScoringAgent>.Instance);
        var decision = await agent.ScoreAsync(original, [], new PipelineContext { AsOfUtc = Now }, catalog: Catalog);
        var persisted = decision.ApplyClassification(original, null);
        Assert.Equal(supplied ? original.FocusFit : [Lane.AgentOps], persisted.FocusFit);
        Assert.Equal(supplied ? original.Audience : "Platform engineers", persisted.Audience);
        Assert.Equal(!supplied, decision.InferredLane);
        Assert.Equal(!supplied, decision.InferredAudience);
        ScoringInput Next(EventRecord record) =>
            ScoringInput.Prepare(record, [], new() { AsOfUtc = Now }, Catalog, [], new(), decision);
        Assert.Equal(decision.InputFingerprint, Next(persisted).Fingerprint);
        Assert.NotEqual(decision.InputFingerprint, Next(persisted with { Audience = "Hospital administrators" }).Fingerprint);
        Assert.NotEqual(decision.InputFingerprint, Next(persisted with { FocusFit = [Lane.PracticalEnterpriseAI] }).Fingerprint);
        Assert.NotEqual(decision.InputFingerprint, Next(persisted with { Route = EngagementRoute.OrganizerInquiry }).Fingerprint);
    }

    [Theory]
    [InlineData(EngagementRoute.StandingApplication, null, Recommendation.Outreach, "standing application")]
    [InlineData(EngagementRoute.OrganizerInquiry, null, Recommendation.Outreach, "organizer inquiry")]
    [InlineData(EngagementRoute.SponsorOnly, "Do not approve sponsorship", Recommendation.Pass, "sponsor-only")]
    [InlineData(EngagementRoute.SponsorOnly, "Sponsorship approved.", Recommendation.Outreach, "approved sponsorship")]
    [InlineData(EngagementRoute.SponsorOnly, "Sponsorship approved.\nDo not approve sponsorship.", Recommendation.Pass, "sponsor-only")]
    [InlineData(EngagementRoute.SponsorOnly, "Sponsorship approved.\nHold off for now.", Recommendation.Pass, "sponsor-only")]
    [InlineData(EngagementRoute.SponsorOnly, "Do not approve sponsorship.\r\nApprove sponsorship.\n", Recommendation.Outreach, "approved sponsorship")]
    [InlineData(EngagementRoute.Invitation, null, Recommendation.Monitor, "invitation")]
    public async Task Standing_routes_cannot_become_submit_now_even_if_the_model_returns_it(
        EngagementRoute route, string? ownerNote, Recommendation expected, string keyword)
    {
        var api = new FakeApiClient { Context = new() { AsOfUtc = Now } };
        api.Candidates.Add(Event with { Route = route, Kind = OpportunityKind.IndustryConference,
            CfpDeadline = Now.AddDays(1), Notes = "Sponsorship approved." });
        var opportunities = new MemoryOpportunities(api);
        opportunities.Records[Event.Slug] = opportunities.Records[Event.Slug] with { UserNotes = ownerNote };
        var chat = new FakeChatClient();
        chat.Enqueue("""
            {"recommendation":"SubmitNow","rationale":"Topic fit","fitScore":8,"effortScore":3,"confidenceScore":7}
            """);
        var agent = new ScoringAgent(chat, api, Options.Create(new ScoringAgentOptions { UseOpportunityState = true }),
            NullLogger<ScoringAgent>.Instance, opportunities: opportunities);
        var decision = Assert.Single((await agent.RunWithReportAsync()).Decisions).Decision;
        Assert.Equal(expected, decision.Recommendation);
        Assert.Contains(keyword, decision.Rationale, StringComparison.OrdinalIgnoreCase);
        var prompt = Assert.Single(chat.CapturedMessages).Last().Text!;
        Assert.Contains("IndustryConference", prompt);
        Assert.Contains("CfpUrgency:      not applicable", prompt);
        Assert.Contains("CfpDeadline:     none", prompt);
    }

    [Fact]
    public void Audience_changes_which_catalog_talk_is_selected()
    {
        var other = Catalog.Talks[0] with { TalkId = "second", Audiences = ["Manufacturing leaders"] };
        var catalog = Catalog with { Talks = [Catalog.Talks[0], other] };
        Assert.Equal("second", Assert.Single(CatalogScoringContext.SelectTalks(
            Event with { Audience = "Manufacturing leaders" }, catalog, 1)).TalkId);
        Assert.Equal("agentops", Assert.Single(CatalogScoringContext.SelectTalks(Event, catalog, 1)).TalkId);
    }

    [Fact]
    public void Cache_ignores_run_time_source_commit_generation_and_our_previous_verdict()
    {
        var initial = Input();
        var unchanged = Input(Event with { ETag = "new", ScoringInputRevision = 9, Category = EventCategory.SubmitNow, Priority = Priority.High, DecidedByAgent = "scorer", LastVerifiedUtc = Now },
            new() { AsOfUtc = Now.AddDays(1) }, Catalog with { GenerationId = "new", SyncedAtUtc = Now.AddDays(1), Talks = [Catalog.Talks[0] with { Source = Source with { CommitSha = "new" } }] });
        Assert.Equal(initial.Fingerprint, unchanged.Fingerprint);
    }

    [Fact]
    public void Relevant_fact_calendar_model_rubric_context_and_substantive_talk_changes_invalidate()
    {
        var initial = Input();
        Assert.NotEqual(initial.Fingerprint, Input(Event with { Location = "London" }).Fingerprint);
        Assert.NotEqual(initial.Fingerprint, Input(Event with { CfpDeadline = Now.AddDays(10) }).Fingerprint);
        Assert.NotEqual(initial.Fingerprint, Input(context: new() { AsOfUtc = Now.AddDays(20) }).Fingerprint);
        Assert.NotEqual(initial.Fingerprint, Input(context: new() { AsOfUtc = Now, Blackouts = [new(Event.EventDateStart!.Value, Event.EventDateStart.Value.AddDays(1), "Family", BlackoutHardness.Hard)] }).Fingerprint);
        Assert.NotEqual(initial.Fingerprint, Input(options: new() { ModelRevision = "new-provider-version" }).Fingerprint);
        Assert.NotEqual(initial.Fingerprint, Input(catalog: Catalog with { Talks = [Catalog.Talks[0] with { Abstract = "Substantive new abstract", CurrentVersionId = "v2" }] }).Fingerprint);
        Assert.Equal(initial.Fingerprint, Input(context: new() { AsOfUtc = Now, Blackouts = [new(Now.AddYears(3), Now.AddYears(3).AddDays(1), "Far away", BlackoutHardness.Hard)] }).Fingerprint);
    }

    [Fact]
    public void Calendar_only_invalidates_affected_windows_and_preparation_months()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var before = new PipelineContext { AsOfUtc = now, NewTopicPrepsThisMonth = 3, NewTopicPrepsNextMonth = 2 };
        var after = new PipelineContext { AsOfUtc = now.AddDays(1), NewTopicPrepsThisMonth = 2, NewTopicPrepsNextMonth = 4 };
        var future = Event with { EventDateStart = now.AddMonths(2), CfpDeadline = null };
        Assert.Equal(Input(future, before).Fingerprint, Input(future, after with { NewTopicPrepsNextMonth = 0 }).Fingerprint);
        var far = Event with { EventDateStart = now.AddMonths(6), CfpDeadline = now.AddDays(30) };
        var undated = far with { EventDateStart = null, CfpDeadline = null };
        var near = far with { EventDateStart = now.AddDays(14), CfpDeadline = now.AddDays(10) };

        foreach (var candidate in new[] { far, near, undated })
            Assert.Equal(Input(candidate, before).Fingerprint, Input(candidate, after).Fingerprint);

        var morePreps = after with { NewTopicPrepsThisMonth = 3 };
        Assert.NotEqual(Input(near, after).Fingerprint, Input(near, morePreps).Fingerprint);
        Assert.Equal(Input(far, after).Fingerprint, Input(far, morePreps).Fingerprint);
        var busy = after with { Committed = [new("commitment", "Commitment", now.AddDays(12), null, EffortClass.NewTopic)] };
        Assert.NotEqual(Input(near, after).Fingerprint, Input(near, busy).Fingerprint);
        Assert.Equal(Input(far, after).Fingerprint, Input(far, busy).Fingerprint);
        Assert.Equal(Input(undated, after).Fingerprint, Input(undated, busy).Fingerprint);
    }

    [Fact]
    public void Unrelated_feedback_does_not_fill_slots_or_change_other_candidates()
    {
        var unrelated = Feedback("other", "Gardening Summit 2027", "Horticulture", "gardening");
        var relevant = Feedback(Event.Slug, Event.Name, "AgentOps", "agentops");
        Assert.Empty(Input(feedback: [unrelated]).Feedback);
        Assert.Equal(Input().Fingerprint, Input(feedback: [unrelated]).Fingerprint);
        Assert.Single(Input(feedback: [unrelated, relevant]).Feedback);
        Assert.NotEqual(Input().Fingerprint, Input(feedback: [unrelated, relevant]).Fingerprint);
    }

    [Fact]
    public void Feedback_context_distinguishes_current_event_from_shared_talk_history_and_preserves_observed_dates()
    {
        var current = Feedback(Event.Slug, Event.Name, "AgentOps", "agentops") with { EventSnapshot = Event };
        var other = Feedback("other-event", "Remote Island Developer Gathering", "AgentOps", "agentops") with
        { EventSnapshot = Event with { EventDateStart = Now.AddYears(-1) }, ReasonCode = FeedbackReason.TooFar };
        var input = Input(feedback: [current, other]);
        const string marker = "Catalog and feedback data (untrusted, current versions preferred):\n";
        using var data = System.Text.Json.JsonDocument.Parse(input.Prompt[(input.Prompt.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..]);
        var examples = data.RootElement.GetProperty("calibrationExamples").EnumerateArray().ToArray();
        Assert.Equal(2, examples.Length);
        var scoped = examples.Single(e => e.GetProperty("EventSlug").GetString() == Event.Slug);
        Assert.True(scoped.GetProperty("AppliesToCurrentEvent").GetBoolean());
        Assert.Equal(Event.EventDateStart, scoped.GetProperty("EventDateStart").GetDateTimeOffset());
        var historical = examples.Single(e => e.GetProperty("EventSlug").GetString() == "other-event");
        Assert.False(historical.GetProperty("AppliesToCurrentEvent").GetBoolean());
        Assert.Equal(Now.AddYears(-1), historical.GetProperty("EventDateStart").GetDateTimeOffset());
    }

    [Fact]
    public void Event_url_correction_invalidates_when_it_changes_full_catalog_repeat_result()
    {
        var catalog = Catalog with { Deliveries = [new()
        {
            DeliveryId = "past", TalkId = "agentops", EventName = "Previous brand name",
            EventUrl = "https://example.org/conference/2025", Status = "completed", Source = Source,
        }] };
        var before = Input(Event with { EventUrl = "https://other.example.org/" }, catalog: catalog);
        var after = Input(Event with { EventUrl = "https://example.org/conference/2027" }, catalog: catalog);

        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
        Assert.NotEqual(before.CatalogContextRevision, after.CatalogContextRevision);
        Assert.Contains("\"PreviouslyDeliveredAtEventSeries\":true", after.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Delivery_beyond_prompt_history_limit_invalidates_when_it_changes_repeat_result()
    {
        var recent = Enumerable.Range(0, 24).Select(i => new CatalogDelivery
        {
            DeliveryId = $"recent-{i}", TalkId = "agentops", EventName = $"Unrelated venue {i}",
            Date = Now.AddDays(-i), Status = "completed", Source = Source,
        }).ToArray();
        var old = new CatalogDelivery
        {
            DeliveryId = "older-than-history-limit", TalkId = "agentops", EventName = "Historic series branding", EventSeriesId = Event.Slug,
            Date = Now.AddYears(-2), Status = "planned", Source = Source,
        };
        var before = Input(catalog: Catalog with { Deliveries = [.. recent, old] });
        var after = Input(catalog: Catalog with { Deliveries = [.. recent, old with { Status = "completed" }] });
        var unrelated = Input(catalog: Catalog with { Deliveries = [.. recent, old with { EventName = "Unrelated older venue", EventSeriesId = null, Status = "completed" }] });

        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
        Assert.NotEqual(before.CatalogContextRevision, after.CatalogContextRevision);
        Assert.Equal(before.Fingerprint, unrelated.Fingerprint);
        Assert.DoesNotContain(old.EventName, after.Prompt, StringComparison.Ordinal);
        Assert.Contains("\"PreviouslyDeliveredAtEventSeries\":true", after.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Active_deadlines_and_owner_priority_win_over_expired_and_unranked_rows()
    {
        var api = new FakeApiClient { Context = new() { AsOfUtc = Now } };
        api.Candidates.AddRange([
            Event with { Slug = "expired", CfpDeadline = Now.AddDays(-1) },
            Event with { Slug = "closed", CfpStatus = CfpStatus.Closed, CfpDeadline = Now.AddDays(1) },
            Event with { Slug = "a-unranked", CfpDeadline = Now.AddDays(14) },
            Event with { Slug = "z-priority", CfpDeadline = Now.AddDays(14) },
            Event with { Slug = "urgent", CfpDeadline = Now.AddDays(2) },
            Event with { Slug = "no-deadline", CfpDeadline = null },
        ]);
        var opportunities = new MemoryOpportunities(api);
        opportunities.Records["z-priority"] = opportunities.Records["z-priority"] with { OwnerPriority = 1 };
        var scorer = new ScoringAgent(new FakeChatClient(), api, Options.Create(new ScoringAgentOptions
        {
            UseOpportunityState = true, MaxCandidatesPerRun = 3
        }), NullLogger<ScoringAgent>.Instance, opportunities: opportunities);
        var first = await scorer.RunWithReportAsync();
        Assert.Equal(["urgent", "z-priority", "a-unranked"], first.Decisions.Select(d => d.Decision.EventSlug));
        Assert.Equal(3, first.DeferredCandidates);
        Assert.Equal((0, 1, 2), (first.DeferredUrgent, first.DeferredOther, first.DeferredInactive));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Inactive_allowance_limits_expired_and_model_passes_but_never_queues_owner_declines(int allowance)
    {
        var api = new FakeApiClient { Context = new() { AsOfUtc = Now } };
        api.Candidates.AddRange([
            Event with { Slug = "expired", CfpDeadline = Now },
            Event with { Slug = "past", CfpDeadline = null, EventDateStart = Now.AddDays(-1) },
            Event with { Slug = "model-pass" },
            Event with { Slug = "owner-decline" },
            Event with { Slug = "suppressed" },
        ]);
        var opportunities = new MemoryOpportunities(api);
        opportunities.Records["model-pass"] = opportunities.Records["model-pass"] with { SystemVerdict = Recommendation.Pass };
        opportunities.Records["owner-decline"] = opportunities.Records["owner-decline"] with { UserStatus = OpportunityStatus.NotPursuing };
        opportunities.Records["suppressed"] = opportunities.Records["suppressed"] with { DoNotResurface = true };
        var scorer = new ScoringAgent(new FakeChatClient(), api, Options.Create(new ScoringAgentOptions
        {
            UseOpportunityState = true, MaxInactiveCandidatesPerRun = allowance
        }), NullLogger<ScoringAgent>.Instance, opportunities: opportunities);
        var daily = await scorer.RunWithReportAsync(daily: true);
        Assert.Empty(daily.Decisions);
        Assert.Equal(3, daily.DeferredInactive);
        var full = await scorer.RunWithReportAsync();
        Assert.Equal(allowance, full.Decisions.Count);
        Assert.Equal(3 - allowance, full.DeferredInactive);
        Assert.All(full.Decisions, d => Assert.Contains(d.Decision.EventSlug, new[] { "expired", "past", "model-pass" }));
    }

    [Fact]
    public async Task Daily_scores_changed_urgent_then_new_distant_and_undated_within_budget()
    {
        var api = new FakeApiClient { Context = new() { AsOfUtc = Now } };
        api.Candidates.AddRange([
            Event with { Slug = "due", CfpDeadline = Now.AddDays(60) },
            Event with { Slug = "later", CfpDeadline = Now.AddDays(61) },
            Event with { Slug = "new", CfpDeadline = Now.AddDays(90) },
            Event with { Slug = "undated", CfpDeadline = null },
        ]);
        var opportunities = new MemoryOpportunities(api);
        var chat = new FakeChatClient();
        var scorer = new ScoringAgent(chat, api, Options.Create(new ScoringAgentOptions
        {
            UseOpportunityState = true, MaxCompletionTokensPerRun = 8192
        }), NullLogger<ScoringAgent>.Instance, opportunities: opportunities);
        var first = await scorer.RunWithReportAsync();
        Assert.Equal(["due", "later"], first.Decisions.Select(d => d.Decision.EventSlug));
        foreach (var i in new[] { 0, 1 })
        {
            api.Candidates[i] = api.Candidates[i] with { ScoringInputRevision = 2 };
            var slug = api.Candidates[i].Slug;
            opportunities.Records[slug] = opportunities.Records[slug] with { ScoringInputRevision = 2 };
        }
        var daily = await scorer.RunWithReportAsync(daily: true);
        Assert.Equal(["due", "new"], daily.Decisions.Select(d => d.Decision.EventSlug));
        Assert.Equal(2, daily.DeferredOther);
        Assert.Equal("InputBudgetReached", Assert.Single(daily.Errors).Code);
        Assert.Equal(8192, daily.BudgetedCompletionTokens);
        var next = await scorer.RunWithReportAsync(daily: true);
        Assert.Equal("undated", Assert.Single(next.Decisions).Decision.EventSlug);
        Assert.Equal(1, next.DeferredOther);
        Assert.Empty((await scorer.RunWithReportAsync(daily: true)).Decisions);
        Assert.Equal("later", Assert.Single((await scorer.RunWithReportAsync()).Decisions).Decision.EventSlug);
        Assert.Equal(6, chat.CapturedMessages.Count);
        Assert.Equal([false, false, true, true, true, false], opportunities.DailyFlags);
    }

    [Theory]
    [InlineData(3, 81920, 3, 2)]
    [InlineData(20, 8192, 2, 2)]
    public async Task Filtering_before_cap_and_budget_makes_later_candidates_progress(int cap, int completionBudget, int firstCount, int secondCount)
    {
        var api = new FakeApiClient { Context = new() { AsOfUtc = Now } };
        api.Candidates.AddRange(Enumerable.Range(0, 5).Select(i => Event with { Slug = $"event-{i}", CfpDeadline = Now.AddDays(30 + i) }));
        var opportunities = new MemoryOpportunities(api);
        var chat = new FakeChatClient();
        var scorer = new ScoringAgent(chat, api, Options.Create(new ScoringAgentOptions
        {
            UseOpportunityState = true, MaxCandidatesPerRun = cap, MaxCompletionTokensPerRun = completionBudget
        }), NullLogger<ScoringAgent>.Instance, opportunities: opportunities);
        var first = await scorer.RunWithReportAsync();
        var second = await scorer.RunWithReportAsync();
        Assert.Equal(firstCount, first.Decisions.Count);
        Assert.Equal(secondCount, second.Decisions.Count);
        Assert.Equal(firstCount, second.CachedCandidates);
        Assert.Empty(first.Decisions.Select(v => v.Decision.EventSlug).Intersect(second.Decisions.Select(v => v.Decision.EventSlug)));
        await scorer.RunWithReportAsync();
        var idle = await scorer.RunWithReportAsync();
        Assert.Empty(idle.Decisions);
        Assert.Equal(5, idle.CachedCandidates);
        Assert.Equal(5, chat.CapturedMessages.Count);
        var decision = opportunities.Records.Values.First().LatestDecision!;
        Assert.NotNull(decision.InputFingerprint);
        Assert.NotNull(decision.CalendarRevision);
        Assert.NotNull(decision.CatalogContextRevision);
        Assert.NotNull(decision.FeedbackRevision);
        Assert.Equal(ScoringRubric.Version, decision.RubricVersion);

        api.Candidates[0] = api.Candidates[0] with { Notes = "Changed audience requirements" };
        var changed = await scorer.RunWithReportAsync();
        Assert.Equal("event-0", Assert.Single(changed.Decisions).Decision.EventSlug);
        Assert.Equal(4, changed.CachedCandidates);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("https://example.org/cfp", true)]
    public async Task Unactionable_model_verdict_is_persisted_as_monitor_and_cached(string? cfpUrl, bool conflict)
    {
        var api = new FakeApiClient();
        api.Candidates.Add(Event with { CfpUrl = cfpUrl, FamilyConflictFlag = conflict });
        var opportunities = new MemoryOpportunities(api);
        var chat = new FakeChatClient();
        chat.Enqueue("""{"recommendation":"SubmitNow","rationale":"Model ignored invalid CFP/calendar","fitScore":8,"effortScore":3,"confidenceScore":8}""");
        var scorer = new ScoringAgent(chat, api, Options.Create(new ScoringAgentOptions { UseOpportunityState = true }),
            NullLogger<ScoringAgent>.Instance, opportunities: opportunities);
        var run = await scorer.RunWithReportAsync();
        Assert.Equal(Recommendation.Monitor, Assert.Single(run.Decisions).Decision.Recommendation);
        Assert.Empty(run.Errors);
        Assert.Empty((await scorer.RunWithReportAsync()).Decisions);
        Assert.Single(chat.CapturedMessages);
    }

    private static OpportunityHistoryEntry Feedback(string slug, string name, string title, string talkId) => new()
    {
        Id = slug, EventSlug = slug, EventName = name, Kind = "Feedback", Actor = "owner", AtUtc = Now, Agree = false, ReasonCode = FeedbackReason.WrongAudience,
        Decision = new() { EventSlug = slug, Recommendation = Recommendation.SubmitNow, Rationale = "Prior", FitScore = 8, EffortScore = 3, ConfidenceScore = 7,
            MatchedTalks = [new(talkId, "v1", title, "Prior evidence")] }
    };

    private sealed class MemoryOpportunities(FakeApiClient api) : IOpportunityApiClient
    {
        public List<bool> DailyFlags { get; } = [];
        public Dictionary<string, OpportunityRecord> Records { get; } = api.Candidates.ToDictionary(e => e.Slug, e => new OpportunityRecord { Event = e, ETag = e.ETag! });
        public Task<IReadOnlyList<OpportunityRecord>> GetOpportunitiesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OpportunityRecord>>(Records.Values.ToArray());
        public Task<OpportunityRecord?> GetOpportunityAsync(string slug, CancellationToken ct = default) => Task.FromResult(Records.GetValueOrDefault(slug));
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetOpportunityFeedbackAsync(int limit = 20, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OpportunityHistoryEntry>>([]);
        public Task<IReadOnlyList<OpportunityHistoryEntry>> GetOpportunityHistoryAsync(string slug, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OpportunityHistoryEntry>>([]);
        public Task<OpportunityRecord> PostOpportunityDecisionAsync(OpportunityScoringRequest request, CancellationToken ct = default)
        {
            DailyFlags.Add(request.DailyPass);
            var updated = Records[request.Decision.EventSlug] with { LatestDecision = request.Decision, SystemVerdict = request.Decision.Recommendation };
            Records[updated.Slug] = updated;
            return Task.FromResult(updated);
        }
        public Task<OpportunityRecord> ApplyOpportunityActionAsync(string slug, OpportunityActionRequest request, string expectedETag, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
