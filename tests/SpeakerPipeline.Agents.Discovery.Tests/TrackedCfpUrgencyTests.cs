using SpeakerPipeline.Core;

namespace SpeakerPipeline.Agents.Discovery.Tests;

public sealed class TrackedCfpUrgencyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 5, 0, 0, TimeSpan.Zero);
    private static readonly OpportunityRecord[] Routine = Enumerable.Range(0, 15)
        .Select(i => Row($"routine-{i:00}")).ToArray();

    [Fact]
    public void Scheduled_refresh_expands_only_for_deadlines_and_respects_the_total_cap()
    {
        var due = Enumerable.Range(0, 4).Select(i => Row($"due-{i}", Now.AddHours(2))).ToArray();
        var budget = new DiscoveryOptions().MaxCfpRechecksPerRun;
        var selected = TrackedCfpRechecks.Select([.. Routine, .. due], [], Now, budget, expandForDeadlines: true);
        Assert.Equal(4, selected.Count(t => t.Slug.StartsWith("due-", StringComparison.Ordinal)));
        Assert.Equal(3, TrackedCfpRechecks.Select(Routine, [], Now, budget, expandForDeadlines: true).Count);
        Assert.Equal(2, TrackedCfpRechecks.Select(due, [], Now, 2, expandForDeadlines: true).Count);
    }

    [Theory]
    [InlineData(CfpDeadlinePrecision.ZonedTime, 10080, true)]
    [InlineData(CfpDeadlinePrecision.ZonedTime, 10081, true)]
    [InlineData(CfpDeadlinePrecision.ZonedTime, 20160, true)]
    [InlineData(CfpDeadlinePrecision.ZonedTime, 20161, false)]
    [InlineData(CfpDeadlinePrecision.ZonedTime, 0, false)]
    [InlineData(CfpDeadlinePrecision.DateOnly, -300, true)]
    [InlineData(CfpDeadlinePrecision.DateOnly, -301, true)]
    [InlineData(CfpDeadlinePrecision.DateOnly, -1741, false)]
    [InlineData(CfpDeadlinePrecision.DateOnly, 10100, true)]
    [InlineData(CfpDeadlinePrecision.DateOnly, 11520, true)]
    [InlineData(CfpDeadlinePrecision.DateOnly, 20160, true)]
    [InlineData(CfpDeadlinePrecision.DateOnly, 21600, false)]
    [InlineData(CfpDeadlinePrecision.Unknown, 60, false)]
    [InlineData(CfpDeadlinePrecision.Rolling, 60, false)]
    public void Only_published_cutoffs_inside_the_window_receive_the_reserved_slot(
        CfpDeadlinePrecision precision, int minutes, bool expected)
    {
        var lead = Row("upcoming", Now.AddMinutes(minutes), precision);
        var selected = Select([.. Routine, lead], Now);
        Assert.Equal(3, selected.Count);
        Assert.Equal(expected, selected.Any(t => t.Slug == lead.Slug));
        Assert.Equal(selected.Count, selected.Select(t => t.Url).Distinct().Count());
    }

    [Theory]
    [InlineData(CfpDeadlinePrecision.ZonedTime, 1440)]
    [InlineData(CfpDeadlinePrecision.DateOnly, 1500)]
    public void A_call_that_may_close_by_tomorrows_run_precedes_other_approaching_calls(
        CfpDeadlinePrecision precision, int minutes)
    {
        var urgent = Enumerable.Range(1, 8).Select(i => Row($"approaching-{i}", Now.AddDays(6)));
        var lastChance = Row("last-chance", Now.AddMinutes(minutes), precision);
        var selected = Select([.. Routine, .. urgent, lastChance], Now);
        Assert.Equal(lastChance.Slug, selected[0].Slug);
        Assert.Single(selected, t => t.Slug.StartsWith("routine-", StringComparison.Ordinal));
        Assert.Single(selected, t => t.Slug.StartsWith("approaching-", StringComparison.Ordinal));
    }

    [Fact]
    public void Rotates_approaching_urls_and_ordinary_work_when_a_broken_url_stays_unverified()
    {
        var imminent = Enumerable.Range(0, 4).Select(i => Row($"lead-{i}", Now.AddDays(6).AddMinutes(i))).ToArray();
        var runs = Enumerable.Range(0, 4).Select(day => Select([.. Routine, .. imminent], Now.AddDays(day))).ToArray();
        Assert.Equal(4, runs.Select(r => r[0].Url).Distinct().Count());
        Assert.Equal(4, runs.Select(r => r[2].Url).Distinct().Count());
        Assert.All(runs, r => Assert.StartsWith("routine-", r[2].Slug));
        Assert.All(runs, r => Assert.Equal(3, r.Count));
    }

    [Theory]
    [InlineData(4, 58, 0)]
    [InlineData(14, 0, 1)]
    public void Last_chance_uses_the_next_actual_five_utc_timer_for_off_schedule_invocations(int hour, int minute, int dayOffset)
    {
        var now = new DateTimeOffset(2026, 12, 5, hour, minute, 0, TimeSpan.Zero);
        var nextTimer = Now.AddDays(dayOffset);
        var exact = Row("closes-at-timer", nextTimer);
        var later = Enumerable.Range(1, 3).Select(i => Row($"later-{i}", nextTimer.AddHours(i)));
        Assert.Equal(exact.Slug, Select([.. Routine, exact, .. later], now)[0].Slug);
    }

    [Fact]
    public void Unknown_zone_preserves_the_last_possible_local_day_and_earliest_possible_cutoff()
    {
        var yesterday = Row("west", Now.AddDays(-1), CfpDeadlinePrecision.DateOnly);
        var noonUtc = Now.AddHours(7);
        Assert.Equal(yesterday.Slug, Select([.. Routine, yesterday], noonUtc.AddSeconds(-1))[0].Slug);
        Assert.DoesNotContain(Select([.. Routine, yesterday], noonUtc), t => t.Slug == yesterday.Slug);

        // The Saturday two weeks away at 10:00 UTC is already Sunday for a UTC+14 organizer.
        var sunday = Row("east", Now.AddDays(15), CfpDeadlinePrecision.DateOnly);
        var tenUtc = Now.AddHours(5);
        Assert.Equal(sunday.Slug, Select([.. Routine, sunday], tenUtc)[0].Slug);
        Assert.DoesNotContain(Select([.. Routine, sunday], tenUtc.AddSeconds(-1)), t => t.Slug == sunday.Slug);
    }

    [Fact]
    public void Imported_deadlines_compete_with_directory_and_organizer_rechecks_without_expanding_the_budget()
    {
        var imported = Row("imported", Now.AddDays(13));
        imported = imported with { OwnerPriority = 1, Event = imported.Event with { CfpEvidence = null, CfpStatus = CfpStatus.Unknown } };
        var directory = Row("directory", Now.AddDays(13));
        var stale = Row("stale", Now.AddDays(10));
        stale = stale with { Event = stale.Event with { CfpEvidence = stale.Event.CfpEvidence! with
            { IsOrganizerSource = true, CheckedAtUtc = Now.AddDays(-8), SourceUrl = stale.Event.CfpUrl! } } };
        var selected = Select([.. Routine, directory, imported, stale], Now);
        Assert.Equal(3, selected.Count);
        Assert.Equal("stale", selected[0].Slug);
        Assert.Equal("imported", selected[1].Slug);
        Assert.StartsWith("routine-", selected[2].Slug);
    }

    [Fact]
    public void Shared_page_keeps_the_most_urgent_edition_before_url_deduplication()
    {
        var urgent = Row("z-today", Now.AddHours(1));
        var later = Row("a-later", Now.AddDays(13));
        later = later with { Event = later.Event with { CfpUrl = urgent.Event.CfpUrl } };
        Assert.Equal(urgent.Slug, Assert.Single(Select([later, urgent], Now)).Slug);
    }

    [Fact]
    public void Last_chances_can_use_all_slots_and_a_shared_url_goes_to_the_urgent_edition()
    {
        var first = Row("first", Now.AddHours(1));
        var duplicate = Row("duplicate");
        duplicate = duplicate with { Event = duplicate.Event with { CfpUrl = first.Event.CfpUrl } };
        var second = Row("second", Now.AddHours(3));
        var selected = Select([.. Routine, duplicate, first, second], Now, 2);
        Assert.Equal(["first", "second"], selected.Select(t => t.Slug).Order());
    }

    [Fact]
    public void Reuses_spare_capacity_and_preserves_the_existing_rotation_without_an_urgent_url()
    {
        var lead = Row("upcoming", Now.AddDays(7));
        Assert.Equal(2, Select([Routine[0], lead], Now).Count);
        Assert.Empty(Select([lead], Now, 0));
        Assert.Equal(3, Select([lead, Row("soon2", Now.AddDays(6)), Row("soon3", Now.AddDays(5))], Now).Count);

        var normal = Routine.Append(Row("upcoming")).ToArray();
        var day = DateOnly.FromDateTime(Now.UtcDateTime).DayNumber;
        var offset = day * 3 % normal.Length;
        Assert.Equal(normal.Skip(offset).Concat(normal.Take(offset)).Take(3).Select(e => e.Slug),
            Select(normal, Now).Select(t => t.Slug));
    }

    [Fact]
    public void Uses_only_an_actionable_distinct_organizer_link_and_respects_exclusions()
    {
        var lead = Row("upcoming", Now.AddHours(18));
        var row = lead.Event;
        var evidence = row.CfpEvidence!;
        foreach (var ineligible in new[] {
            lead with { DoNotResurface = true }, lead with { SnoozedUntilUtc = Now.AddDays(2) },
            lead with { UserStatus = OpportunityStatus.Submitted }, lead with { Event = row with { EventDateEnd = Now.AddDays(-1) } },
            lead with { Event = row with { CfpStatus = CfpStatus.Closed } },
            lead with { Event = row with { CfpEvidence = evidence with { IsOrganizerSource = true } } },
            lead with { Event = row with { CfpEvidence = evidence with { SourceUrl = row.CfpUrl + "?utm_source=directory" } } },
            lead with { Event = row with { CfpUrl = null, EventUrl = row.CfpUrl } }
        })
            Assert.DoesNotContain(Select([.. Routine, ineligible], Now), target => target.Slug == lead.Slug);
        var alreadyFetching = new[] { row.CfpUrl + "?utm_source=watch" };
        Assert.DoesNotContain(TrackedCfpRechecks.Select([.. Routine, lead], alreadyFetching, Now, 3),
            target => target.Slug == lead.Slug);
    }

    private static IReadOnlyList<CfpRecheckTarget> Select(IReadOnlyList<OpportunityRecord> rows, DateTimeOffset now, int limit = 3)
        => TrackedCfpRechecks.Select(rows, [], now, limit);

    private static OpportunityRecord Row(string slug, DateTimeOffset? cutoff = null,
        CfpDeadlinePrecision precision = CfpDeadlinePrecision.ZonedTime)
        => new()
        {
            UserStatus = OpportunityStatus.Monitor,
            Event = new EventRecord
            {
                Slug = slug, Name = slug + " 2027", EventType = EventType.Conference,
                Category = EventCategory.Monitor, Priority = Priority.NA, EventDateStart = Now.AddMonths(3),
                CfpStatus = CfpStatus.Open, CfpDeadline = cutoff, CfpUrl = $"https://organizer.example/{slug}",
                CfpEvidence = cutoff is null ? null : new($"https://listing.example/{slug}", Now.AddHours(-1),
                    CfpStatus.Open, cutoff, precision, null, IsOrganizerSource: false)
            }
        };
}
