using SpeakerPipeline.Core;
using SpeakerPipeline.Dashboard;

namespace SpeakerPipeline.Api.Tests;

public sealed class BoardLayoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 3, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Each_status_belongs_to_one_view_and_manual_moves_reach_all_previous_destinations()
    {
        Assert.Equal(new[] { OpportunityStatus.SubmitNow, OpportunityStatus.Drafting, OpportunityStatus.Outreach }, BoardLayout.Columns(BoardView.ActiveWork));
        Assert.Equal(new[] { OpportunityStatus.New, OpportunityStatus.Monitor }, BoardLayout.Columns(BoardView.Backlog));
        Assert.Equal(new[] { OpportunityStatus.Accepted, OpportunityStatus.Submitted }, BoardLayout.Columns(BoardView.FollowUp));
        Assert.Equal(new[] { OpportunityStatus.Review }, BoardLayout.Columns(BoardView.Review));
        var all = Enum.GetValues<OpportunityStatus>();
        Assert.Equal(all.Order(), Enum.GetValues<BoardView>().SelectMany(BoardLayout.Columns).Order());
        Assert.Equal(all.Except([OpportunityStatus.Review]).Order(), BoardLayout.MoveDestinations.Order());
    }

    [Fact]
    public void Initial_column_is_the_first_populated_lane_in_view_order_or_the_views_first_lane()
    {
        var items = new[] { Item("outreach", OpportunityStatus.Outreach), Item("draft", OpportunityStatus.Drafting) };
        Assert.Equal(OpportunityStatus.Drafting, BoardLayout.InitialColumn(items, BoardView.ActiveWork));
        Assert.Equal(OpportunityStatus.SubmitNow, BoardLayout.InitialColumn([], BoardView.ActiveWork));
        Assert.Equal(OpportunityStatus.New, BoardLayout.InitialColumn(items, BoardView.Backlog));
    }

    [Theory]
    [InlineData("1", OpportunityStatus.Drafting)]
    [InlineData("unranked", OpportunityStatus.Outreach)]
    [InlineData("3", OpportunityStatus.SubmitNow)]
    public void Initial_column_uses_the_selected_rank_and_falls_back_when_no_items_match(string rank, OpportunityStatus expected)
    {
        var items = new[] {
            Item("submit", OpportunityStatus.SubmitNow) with { OwnerPriority = 2 },
            Item("draft", OpportunityStatus.Drafting) with { OwnerPriority = 1 },
            Item("contact", OpportunityStatus.Outreach),
        };
        Assert.Equal(expected, BoardLayout.InitialColumn(items, BoardView.ActiveWork, rank));
    }

    [Theory]
    [InlineData(BoardView.ActiveWork)]
    [InlineData(BoardView.Backlog)]
    [InlineData(BoardView.FollowUp)]
    public void A_primary_search_finds_names_topics_and_next_actions_across_all_three_views(BoardView view)
    {
        var active = Item("workshop", OpportunityStatus.Drafting);
        var backlog = Item("backlog", OpportunityStatus.Monitor) with { ProposedTalkAngle = "Security workshop" };
        var follow = Item("follow", OpportunityStatus.Accepted) with { OwnerNextAction = "Prepare the workshop" };
        var items = new[] { active, backlog, follow, Item("workshop-review", OpportunityStatus.Review), Item("workshop-dropped", OpportunityStatus.Dropped) };
        Assert.Equal(new[] { "backlog", "follow", "workshop" }, BoardLayout.Search(items, view, "  WoRkShOp ").Select(item => item.Slug));
        Assert.Equal("workshop-review", Assert.Single(BoardLayout.Search(items, BoardView.Review, "workshop")).Slug);
        Assert.Equal("workshop-dropped", Assert.Single(BoardLayout.Search(items, BoardView.Inactive, "workshop")).Slug);
    }

    [Fact]
    public void Rank_and_sort_apply_to_cross_view_results_and_individual_lanes()
    {
        var a = Item("a", OpportunityStatus.Monitor, Now.AddDays(1));
        var b = Item("b", OpportunityStatus.Monitor, Now.AddDays(2)) with { OwnerPriority = 2 };
        var c = Item("c", OpportunityStatus.Monitor, Now.AddDays(3)) with { OwnerPriority = 1 };
        var items = new[] { c, b, a, Item("other-lane", OpportunityStatus.Accepted) };
        Assert.Equal(new[] { a, b, c }, BoardLayout.Lane(items, OpportunityStatus.Monitor));
        Assert.Equal(new[] { c, b, a }, BoardLayout.Lane(items, OpportunityStatus.Monitor, sort: "priority"));
        Assert.Equal(new[] { a, items[3] }, BoardLayout.Search(items, BoardView.ActiveWork, "", "unranked"));
        Assert.Equal(new[] { b }, BoardLayout.Search(items, BoardView.FollowUp, "", "2"));
    }

    [Fact]
    public void Deadline_list_uses_confirmed_evidence_and_includes_a_snoozed_card_without_modifying_it()
    {
        var snoozed = Item("snoozed", OpportunityStatus.Monitor, Now.AddDays(1)) with { SnoozedUntilUtc = Now.AddDays(7) };
        var later = Item("later", OpportunityStatus.New, Now.AddDays(2));
        later = later with { Event = later.Event with { CfpDeadline = Now.AddHours(1) } };
        var tied = Item("also-later", OpportunityStatus.Drafting, Now.AddDays(2));
        var items = new[] {
            later, tied, snoozed,
            Item("suppressed", OpportunityStatus.SubmitNow, Now.AddDays(1)) with { DoNotResurface = true },
            Item("submitted", OpportunityStatus.Submitted, Now.AddDays(1)),
            Item("accepted", OpportunityStatus.Accepted, Now.AddDays(1)),
            Item("review", OpportunityStatus.Review, Now.AddDays(1)),
            Item("dropped", OpportunityStatus.Dropped, Now.AddDays(1)),
        };
        var result = BoardLayout.ClosingSoon(items, Now);
        Assert.Equal(new[] { snoozed, tied, later }, result);
        Assert.Equal(items.Count(item => BoardLayout.IsClosingSoon(item, Now)), result.Count);
        Assert.True(result[0].IsSnoozed(Now));
        Assert.Equal(OpportunityStatus.Monitor, result[0].Status);
    }

    [Fact]
    public void Confirmed_timed_cutoffs_use_the_instant_and_date_only_cutoffs_keep_the_published_day()
    {
        var edge = Now.AddDays(14);
        var timed = Item("edge", OpportunityStatus.Outreach, edge.ToOffset(TimeSpan.FromHours(5)));
        Assert.True(BoardLayout.IsClosingSoon(timed, Now));
        Assert.False(BoardLayout.IsClosingSoon(Item("expired", OpportunityStatus.Outreach, Now), Now));
        Assert.False(BoardLayout.IsClosingSoon(Item("beyond", OpportunityStatus.Outreach, edge.AddTicks(1)), Now));

        // Midnight on the published 15th day is still the 14th UTC day at this positive offset.
        var published = new DateTimeOffset(edge.Year, edge.Month, edge.Day, 0, 0, 0, TimeSpan.FromHours(12));
        Assert.True(BoardLayout.IsClosingSoon(Item("dated", OpportunityStatus.New, published, CfpDeadlinePrecision.DateOnly), Now));
        Assert.False(BoardLayout.IsClosingSoon(Item("next-day", OpportunityStatus.New, published.AddDays(1), CfpDeadlinePrecision.DateOnly), Now));
        var cutoffDay = new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero);
        Assert.False(BoardLayout.IsClosingSoon(Item("recheck", OpportunityStatus.New, cutoffDay, CfpDeadlinePrecision.DateOnly), Now));
    }

    [Fact]
    public void The_same_deadline_leaves_the_list_when_the_clock_reaches_the_cutoff()
    {
        var cutoff = Now.AddMinutes(1);
        var item = Item("closing", OpportunityStatus.SubmitNow, cutoff);
        Assert.Equal(item, Assert.Single(BoardLayout.ClosingSoon([item], Now)));
        Assert.Empty(BoardLayout.ClosingSoon([item], cutoff));
    }

    [Fact]
    public void Unverified_rolling_unknown_stale_and_disputed_deadlines_do_not_appear()
    {
        var record = Item("sample", OpportunityStatus.SubmitNow, Now.AddDays(4));
        var evidence = record.Event.CfpEvidence!;
        var conflict = new CfpConflictingSource("https://other.example.test/cfp", Now, CfpStatus.Closed, null, CfpDeadlinePrecision.Unknown, null);
        CfpEvidenceRecord?[] excluded = [null, evidence with { IsOrganizerSource = false }, evidence with { Deadline = null },
            evidence with { DeadlinePrecision = CfpDeadlinePrecision.Rolling }, evidence with { DeadlinePrecision = CfpDeadlinePrecision.Unknown },
            evidence with { CheckedAtUtc = Now - CfpAvailability.MaxEvidenceAge - TimeSpan.FromMinutes(1) }, evidence with { Conflict = conflict }];
        foreach (var candidate in excluded)
            Assert.False(BoardLayout.IsClosingSoon(record with { Event = record.Event with { CfpEvidence = candidate } }, Now));
    }

    [Fact]
    public void Calendar_only_dates_sort_by_the_published_day_instead_of_an_invented_midnight_cutoff()
    {
        var dated = Item("dated", OpportunityStatus.New, new DateTimeOffset(2026, 3, 6, 0, 0, 0, TimeSpan.FromHours(14)), CfpDeadlinePrecision.DateOnly);
        var earlier = Item("timed", OpportunityStatus.Drafting, new DateTimeOffset(2026, 3, 5, 23, 0, 0, TimeSpan.Zero));
        Assert.Equal(new[] { earlier, dated }, BoardLayout.ClosingSoon([dated, earlier], Now));
    }

    private static OpportunityRecord Item(string slug, OpportunityStatus status, DateTimeOffset? cutoff = null,
        CfpDeadlinePrecision precision = CfpDeadlinePrecision.ZonedTime) => new()
    {
        UserStatus = status,
        Event = new()
        {
            Slug = slug, Name = slug, EventType = EventType.Conference, Category = EventCategory.Monitor, Priority = Priority.Medium,
            CfpStatus = CfpStatus.Open, CfpDeadline = cutoff,
            CfpEvidence = new("https://organizer.example.test/cfp", Now, CfpStatus.Open, cutoff, precision, null, true),
        },
    };
}
