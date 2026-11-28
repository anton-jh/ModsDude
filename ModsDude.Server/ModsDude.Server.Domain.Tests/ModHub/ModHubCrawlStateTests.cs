using ModsDude.Server.Domain.ModHub;

namespace ModsDude.Server.Domain.Tests.ModHub;

public class ModHubCrawlStateTests
{
    private static readonly DateTimeOffset _now = new(2026, 6, 1, 19, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _interval = TimeSpan.FromDays(7);


    [Fact]
    public void A_sweep_is_due_before_the_first_one_has_finished()
    {
        var state = new ModHubCrawlState { Game = "fs2025" };

        Assert.True(state.IsSweepDue(_now, _interval));
        Assert.Equal(0, state.SweepPage);
    }

    [Fact]
    public void A_sweep_in_progress_is_due_however_recently_the_last_one_finished()
    {
        var state = new ModHubCrawlState { Game = "fs2025" };
        state.CompleteSweep(_now);
        state.RecordSweptPage([1, 2]);

        Assert.True(state.IsSweepDue(_now, _interval));
    }

    [Fact]
    public void A_sweep_is_not_due_until_the_interval_has_passed()
    {
        var state = new ModHubCrawlState { Game = "fs2025" };
        state.CompleteSweep(_now);

        Assert.False(state.IsSweepDue(_now + _interval - TimeSpan.FromSeconds(1), _interval));
        Assert.True(state.IsSweepDue(_now + _interval, _interval));
    }

    [Fact]
    public void The_first_page_of_the_first_sweep_becomes_the_head()
    {
        var state = new ModHubCrawlState { Game = "fs2025" };

        state.RecordSweptPage([3, 2, 1]);
        state.RecordSweptPage([9, 8]);

        Assert.Equal([3, 2, 1], state.HeadModIds);
        Assert.Equal(2, state.SweepNextPage);
    }

    [Fact]
    public void A_later_sweep_leaves_the_head_to_the_polls()
    {
        var state = new ModHubCrawlState { Game = "fs2025" };
        state.RecordPoll([5, 4], _now);

        state.RecordSweptPage([7, 6]);

        Assert.Equal([5, 4], state.HeadModIds);
        Assert.Equal(1, state.SweepNextPage);
    }

    [Fact]
    public void Completing_a_sweep_ends_it()
    {
        var state = new ModHubCrawlState { Game = "fs2025" };
        state.RecordSweptPage([1]);

        state.CompleteSweep(_now);

        Assert.Null(state.SweepNextPage);
        Assert.Equal(0, state.SweepPage);
        Assert.Equal(_now, state.SweepCompletedAt);
    }

    [Fact]
    public void The_data_is_current_only_after_a_poll_follows_a_finished_sweep()
    {
        var state = new ModHubCrawlState { Game = "fs2025" };
        state.RecordPoll([1], _now);

        Assert.Null(state.CurrentAsOf);

        state.CompleteSweep(_now.AddHours(1));
        state.RecordPoll([1], _now.AddHours(2));

        Assert.Equal(_now.AddHours(2), state.CurrentAsOf);
    }
}
