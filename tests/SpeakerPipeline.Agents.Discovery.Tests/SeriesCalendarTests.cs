using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public partial class DiscoveryAgentTests
{
    private static readonly DateTimeOffset SeriesNow = DateTimeOffset.Parse("2033-02-16T05:00:00Z");
    private static OpportunityRecord Pine => new()
    {
        Event = Event("pine-2032", EventCategory.Monitor) with
        {
            Name = "Pine Forum 2032", EventDateStart = DateTimeOffset.Parse("2032-05-05T00:00:00Z"),
            EventUrl = "https://pine.example.test/", CfpUrl = "https://sessionize.com/pine-2032",
            CfpDeadline = DateTimeOffset.Parse("2032-03-08T17:00:00Z"),
        },
    };

    private static TrackedSeries PineCalendar => new()
    {
        Key = "pine", PriorSlug = Pine.Slug,
        Calls = [new() { EditionYear = 2032, OpenedUtc = DateTimeOffset.Parse("2032-02-01T00:00:00Z"),
            ClosedUtc = Pine.Event.CfpDeadline!.Value }],
    };

    [Fact]
    public void Annual_seeds_catch_up_after_a_missing_year_without_advancing_explicit_revisits()
    {
        var now = SeriesNow.AddYears(1);
        var forecast = Assert.Single(SeriesCalendar.Build([Pine], [], [PineCalendar], now));
        Assert.Equal(2034, forecast.Year);
        Assert.Equal("https://sessionize.com/pine-2034", forecast.PlatformUrl);
        Assert.True(forecast.InWindow(now));
        Assert.Empty(SeriesCalendar.Build([Pine with { RevisitYear = 2033 }], [], [PineCalendar], now));
        Assert.Equal(2035, Assert.Single(SeriesCalendar.Build([Pine with { RevisitYear = 2035 }], [], [PineCalendar], now)).Year);
    }

    [Theory]
    [InlineData("Pine Forum 2033. Proposals welcome until March 8 at 17:00 UTC.", true)]
    [InlineData("Pine Forum 2033. Proposals welcome until March 8, 2033 at 17:00 UTC. Copyright 2032", true)]
    [InlineData("Pine Forum 2033. Proposals welcome until March 8 at 17:00 UTC. Community founded in 2008. Sponsors since 2015.", true)]
    [InlineData("Pine Forum 2033 soon. 2032 CFP: Proposals welcome until March 8 at 17:00 UTC.", false)]
    [InlineData("Pine Forum 2033 soon. Archived 2032. Proposals welcome until March 8 at 17:00 UTC.", false)]
    [InlineData("Pine Forum 2033 soon. Applications for 2032. Proposals welcome until March 8 at 17:00 UTC.", false)]
    [InlineData("Pine Forum 2033 soon. Archive | 2032 Program | Proposals welcome until March 8 at 17:00 UTC.", false)]
    [InlineData("Pine Forum 2033. Proposals welcome until March 8 at 17:00 UTC. Conference founded in 2008.", true)]
    [InlineData("Pine Forum 2033. Proposals welcome until March 8 at 17:00 UTC. © 2019–2032", true)]
    [InlineData("Pine Forum 2033 soon. Archive: Pine Forum 2032. Proposals welcome until March 8 at 17:00 UTC. Copyright 2032", false)]
    [InlineData("Pine Forum 2033 – dates coming soon. Archive: Pine Forum 2032 – Proposals welcome until March 8 at 17:00 UTC.", false)]
    [InlineData("Pine Forum 2032 – Proposals welcome until March 8 at 17:00 UTC. Pine Forum 2033 soon.", false)]
    public void A_current_title_cannot_reuse_archived_call_evidence(string text, bool expected)
    {
        var forecast = Assert.Single(SeriesCalendar.Build([Pine], [], [PineCalendar], SeriesNow));
        var call = new ExtractedEvent
        {
            IsEvent = true, EventName = "Pine Forum 2033", Confidence = 9, IsOrganizerPage = true,
            CfpUrl = forecast.OrganizerUrl, CfpStatus = CfpStatus.Open, CfpEvidenceText = "Proposals welcome",
            DeadlineText = text.Contains("March 8, 2033") ? "March 8, 2033 at 17:00 UTC" : "March 8 at 17:00 UTC",
            CfpDeadline = DateTimeOffset.Parse("2033-03-08T17:00:00Z"),
            DeadlinePrecision = CfpDeadlinePrecision.ZonedTime,
        };
        var page = new SourcePage(forecast.OrganizerUrl!, SourceSeenOn.Direct, text);
        var verified = DiscoveryAgent.VerifySeriesPage(forecast, call, page, SeriesNow);
        if (expected) Assert.Equal(call.CfpDeadline, verified?.CfpDeadline);
        else Assert.Null(verified);
    }

    [Fact]
    public void Series_checks_start_thirty_days_before_opening_and_stop_when_the_edition_is_saved()
    {
        var forecasts = SeriesCalendar.Build([Pine], [], [PineCalendar], SeriesNow);
        var forecast = Assert.Single(forecasts);
        var opening = DateTimeOffset.Parse("2033-02-01T00:00:00Z");
        Assert.Equal(opening, forecast.Opens);
        Assert.Equal(Pine.Event.CfpDeadline!.Value.AddYears(1), forecast.Closes);
        Assert.Empty(TrackedCfpRechecks.Select([Pine], [], opening.AddDays(-30).AddTicks(-1), 2, forecasts));
        var first = TrackedCfpRechecks.Select([Pine], [], opening.AddDays(-30), 2, forecasts);
        Assert.Equal(2, first.Count);
        Assert.Contains(first, t => t.Url == "https://sessionize.com/pine-2033");
        Assert.Contains(first, t => t.Url == Pine.Event.EventUrl);
        Assert.Empty(TrackedCfpRechecks.Select([Pine], [], forecast.Closes.AddTicks(1), 2, forecasts));
        Assert.Empty(SeriesForecast.Missing(forecasts, [], opening.AddDays(14).AddTicks(-1)));
        var missing = Assert.Single(SeriesForecast.Missing(forecasts, [], opening.AddDays(14)));
        Assert.Equal(missing, Assert.Single(SeriesForecast.Missing(forecasts, [], SeriesNow)));
        Assert.Matches("^[0-9a-f]{64}$", missing.Id);
        Assert.Equal(2033, missing.ForecastYear);
        var next = Pine with { Event = Pine.Event with { Name = "Pine Forum 2033", Slug = "pine-2033",
            EventDateStart = SeriesNow.AddMonths(3), CfpDeadline = null } };
        Assert.Empty(SeriesForecast.Missing(forecasts, [next.Event], SeriesNow));
        Assert.Empty(SeriesCalendar.Build([Pine, next], [], [PineCalendar], SeriesNow));
    }

    [Fact]
    public void Series_calendar_respects_owner_intent_and_falls_back_from_an_irregular_platform_slug()
    {
        var prior = Pine with { Event = Pine.Event with { CfpUrl = "https://sessionize.com/pine-spring" } };
        var derived = Assert.Single(SeriesCalendar.Build([prior], [], [], SeriesNow));
        Assert.Equal(prior.Event.EventUrl, Assert.Single(derived.Pages()));
        Assert.Equal(derived.Closes.AddDays(-30), derived.Opens);
        var inactive = prior with { UserStatus = OpportunityStatus.Delivered };
        Assert.Empty(SeriesCalendar.Build([inactive], [], [], SeriesNow));
        Assert.Single(SeriesCalendar.Build([inactive with { OwnerPriority = 1 }], [], [], SeriesNow));
        var deferred = inactive with { UserStatus = OpportunityStatus.NotPursuing, RevisitYear = 2034 };
        Assert.Equal(2034, Assert.Single(SeriesCalendar.Build([deferred], [], [], SeriesNow)).Year);
        Assert.Empty(SeriesCalendar.Build([deferred with { DoNotResurface = true }], [], [PineCalendar], SeriesNow));
        Assert.Empty(SeriesCalendar.Build([prior with { SnoozedUntilUtc = SeriesNow.AddDays(1) }], [], [], SeriesNow));
    }

    [Fact]
    public void A_reviewed_catalog_delivery_can_seed_a_series_but_a_delivery_date_alone_is_not_a_call_date()
    {
        var delivery = new CatalogDelivery { DeliveryId = "d1", EventSeriesId = "pine", EventName = Pine.Event.Name,
            Date = Pine.Event.EventDateStart, EventUrl = Pine.Event.EventUrl, Source = new("repo", "path", "sha", "hash") };
        var settings = PineCalendar;
        settings.CfpUrlPattern = "https://sessionize.com/forest-{year}";
        Assert.Empty(SeriesCalendar.Build([], [delivery], [], SeriesNow));
        Assert.Empty(SeriesCalendar.Build([], [delivery with { NeedsReview = true }], [settings], SeriesNow));
        var forecast = Assert.Single(SeriesCalendar.Build([], [delivery], [settings], SeriesNow));
        Assert.Equal("https://sessionize.com/forest-2033", forecast.PlatformUrl);
        Assert.Equal(Pine.Event.EventUrl, forecast.OrganizerUrl);
        var delivered = Pine with { UserStatus = OpportunityStatus.Delivered };
        Assert.Equal(forecast.Id, Assert.Single(SeriesCalendar.Build([delivered], [delivery], [], SeriesNow)).Id);
    }

    [Fact]
    public void Series_probes_share_the_budget_leave_urgent_calls_first_and_rotate_both_pages()
    {
        var urgent = new OpportunityRecord { Event = Event("urgent", EventCategory.Monitor) with
            { CfpUrl = "https://urgent.example.test/", CfpDeadline = SeriesNow.AddHours(5) } };
        var older = new OpportunityRecord { Event = Event("older", EventCategory.Monitor) with
            { CfpUrl = "https://older.example.test/" } };
        var forecasts = SeriesCalendar.Build([Pine], [], [PineCalendar], SeriesNow);
        var selected = TrackedCfpRechecks.Select([Pine, urgent, older], [], SeriesNow, 1, forecasts);
        Assert.Equal(urgent.Slug, Assert.Single(selected).Slug);
        var turns = Enumerable.Range(0, 4).Select(i =>
            Assert.Single(TrackedCfpRechecks.Select([Pine, older], [], SeriesNow.AddDays(i), 1, forecasts))).ToArray();
        Assert.Equal(2, turns.Where(t => t.Forecast is not null).Select(t => t.Url).Distinct().Count());
        Assert.Equal(2, turns.Count(t => t.Slug == older.Slug));
        Assert.Single(TrackedCfpRechecks.Select([Pine], [Pine.Event.EventUrl!], SeriesNow, 2, forecasts));
    }

    [Theory]
    [InlineData(2033, true)]
    [InlineData(2032, false)]
    public async Task Series_discovery_reports_only_missing_editions_after_processing_organizer_evidence(int year, bool found)
    {
        var handler = new SeriesHandler($"Pine Forum {year} Proposals welcome until March 8 at 17:00 UTC");
        using var http = new HttpClient(handler);
        var prior = Pine with { Event = Pine.Event with { CfpUrl = null } };
        var api = new RecordingApiClient(prior.Event);
        var chat = new ExtractionChatClient($$"""
            {"isEvent":true,"eventName":"Pine Forum {{year}}","cfpStatus":"Open","isOrganizerPage":true,
             "cfpEvidenceText":"Proposals welcome","cfpUrl":"https://pine.example.test/","confidence":9,
             "cfpDeadline":"{{year}}-03-08T17:00:00Z","deadlineText":"March 8 at 17:00 UTC","deadlinePrecision":"ZonedTime"}
            """);
        var agent = new DiscoveryAgent(chat, api, [], Options.Create(new DiscoveryOptions { Series = [PineCalendar] }),
            Options.Create(new SearchOptions()), NullLogger<DiscoveryAgent>.Instance,
            rechecks: new(http, new OpportunityFixture(prior)), timeProvider: new SeriesTime());
        var run = await agent.RunAsync();
        Assert.Equal(["/robots.txt", "/"], handler.Paths);
        if (found)
        {
            var row = Assert.Single(api.UpsertedEvents);
            Assert.NotEqual(prior.Slug, row.Slug);
            Assert.Equal(DateTimeOffset.Parse("2033-03-08T17:00:00Z"), row.CfpDeadline);
            Assert.Empty(run.MissingSeries);
        }
        else
        {
            Assert.Empty(api.UpsertedEvents);
            Assert.Equal(1, run.Funnel.Dropped["recheck_unconfirmed"]);
            Assert.Equal(2033, Assert.Single(run.MissingSeries).ForecastYear);
        }
    }

    [Fact]
    public async Task A_disallowed_probe_is_never_requested_and_robots_is_cached_per_origin()
    {
        var config = PineCalendar;
        config.CfpUrlPattern = "https://pine.example.test/private/{year}";
        var forecasts = SeriesCalendar.Build([Pine], [], [config], SeriesNow);
        var handler = new SeriesHandler("Pine Forum", "User-agent: *\nDisallow: /private/*");
        using var http = new HttpClient(handler);
        var result = await new TrackedCfpRechecks(http, new OpportunityFixture(Pine))
            .FetchAsync([Pine], [], SeriesNow, 2, new(), default, forecasts);
        Assert.Equal(Pine.Event.EventUrl, Assert.Single(result).Url);
        Assert.Equal(["/robots.txt", "/"], handler.Paths);
    }

    private sealed class SeriesTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => SeriesNow;
    }

    private sealed class SeriesHandler(string page, string? rules = null) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            var content = Paths[^1] == "/robots.txt" ? rules : page;
            return Task.FromResult(new HttpResponseMessage(content is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                { Content = new StringContent(content ?? "") });
        }
    }
}
