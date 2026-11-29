using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Savegames;

namespace ModsDude.Client.Core.Tests.Savegames;

public class SavegameTimelineTests
{
    private static readonly DateTimeOffset _day = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);


    [Fact]
    public void Both_logs_read_to_the_end_show_everything()
    {
        var timeline = Timeline(Snapshots(null, 5, 3), Claims(null, 4, 1));

        Assert.Null(timeline.Frontier);
        Assert.False(timeline.HasOlder);
        Assert.Equal([5, 3], timeline.ShownSnapshots.Select(x => x.Number));
        Assert.Equal([At(4), At(1)], timeline.ShownClaims.Select(x => x.TakenAt));
    }

    /// <summary>
    /// The snapshots are read down to day 5 and more remain; the claims go back to day 1. A claim on
    /// day 2 may have a snapshot either side of it not read yet, so it waits.
    /// </summary>
    [Fact]
    public void Rows_older_than_the_log_with_more_to_read_wait_for_it()
    {
        var timeline = Timeline(Snapshots("more", 7, 5), Claims(null, 6, 2));

        Assert.Equal(At(5), timeline.Frontier);
        Assert.True(timeline.NeedsOlderSnapshots);
        Assert.False(timeline.NeedsOlderClaims);
        Assert.Equal([7], timeline.ShownSnapshots.Select(x => x.Number));
        Assert.Equal([At(6)], timeline.ShownClaims.Select(x => x.TakenAt));
    }

    [Fact]
    public void The_frontier_is_the_higher_of_the_two_logs_with_more_to_read()
    {
        var timeline = Timeline(Snapshots("more", 9, 6), Claims("more", 8, 4));

        Assert.Equal(At(6), timeline.Frontier);
        Assert.True(timeline.NeedsOlderSnapshots);
        Assert.False(timeline.NeedsOlderClaims);
    }

    [Fact]
    public void Logs_ending_at_the_same_moment_are_both_read_further()
    {
        var timeline = Timeline(Snapshots("more", 9, 6), Claims("more", 8, 6));

        Assert.True(timeline.NeedsOlderSnapshots);
        Assert.True(timeline.NeedsOlderClaims);
    }

    /// <summary>
    /// What makes appending rows to the view safe: reading further only reveals rows older than
    /// everything already shown.
    /// </summary>
    [Fact]
    public void Reading_further_only_reveals_rows_older_than_everything_shown()
    {
        var before = Timeline(Snapshots("more", 9, 6), Claims("more", 8, 4));
        var after = before.Append(Snapshots(null, 5, 2), null);

        var shownBefore = Moments(before);
        var revealed = Moments(after).Except(shownBefore).ToList();

        Assert.NotEmpty(revealed);
        Assert.All(revealed, x => Assert.True(x < shownBefore.Min()));
        Assert.Equal(At(4), after.Frontier);
        Assert.True(after.NeedsOlderClaims);
    }

    [Fact]
    public void Appending_keeps_the_first_head_and_the_untouched_logs_cursor()
    {
        var before = Timeline(Snapshots("more", 9, 6), Claims("claims", 8, 4));
        var after = before.Append(Snapshots(null, 5) with { HeadSnapshot = 12 }, null);

        Assert.Equal(9, after.HeadSnapshot);
        Assert.Null(after.SnapshotsCursor);
        Assert.Equal("claims", after.ClaimsCursor);
    }

    [Fact]
    public void A_reload_reaches_the_old_depth_once_its_frontier_is_no_higher()
    {
        var shallow = Timeline(Snapshots("more", 9, 6), Claims(null, 8));
        var deeper = Timeline(Snapshots("more", 9, 6, 4), Claims(null, 8));
        var whole = Timeline(Snapshots(null, 9, 6, 4), Claims(null, 8));

        Assert.True(deeper.Reaches(shallow.Frontier));
        Assert.False(shallow.Reaches(deeper.Frontier));
        Assert.False(deeper.Reaches(null));
        Assert.True(whole.Reaches(null));
    }

    [Fact]
    public void An_ending_is_shown_with_its_claim()
    {
        var claim = new SavegameCheckoutDto { Id = Guid.NewGuid(), TakenAt = At(7), EndedAt = At(8) };
        var timeline = SavegameTimeline.From(Snapshots("more", 6), new GetSavegameCheckoutsResponse { Checkouts = [claim] });

        Assert.Same(claim, Assert.Single(timeline.ShownEndings));
    }


    private static DateTimeOffset At(int day) => _day.AddDays(day);

    private static SavegameTimeline Timeline(GetSavegameSnapshotsResponse snapshots, GetSavegameCheckoutsResponse claims)
        => SavegameTimeline.From(snapshots, claims);

    /// <summary>Snapshot n is taken on day n, so numbers and moments read the same.</summary>
    private static GetSavegameSnapshotsResponse Snapshots(string? next, params int[] numbers) => new()
    {
        Snapshots = [.. numbers.Select(x => new SavegameSnapshotDto { Number = x, Created = At(x) })],
        HeadSnapshot = numbers.Length == 0 ? 0 : numbers[0],
        NextCursor = next
    };

    private static GetSavegameCheckoutsResponse Claims(string? next, params int[] days) => new()
    {
        Checkouts = [.. days.Select(x => new SavegameCheckoutDto { Id = Guid.NewGuid(), TakenAt = At(x) })],
        NextCursor = next
    };

    private static List<DateTimeOffset> Moments(SavegameTimeline timeline)
        => [.. timeline.ShownSnapshots.Select(x => x.Created).Concat(timeline.ShownClaims.Select(x => x.TakenAt))];
}
