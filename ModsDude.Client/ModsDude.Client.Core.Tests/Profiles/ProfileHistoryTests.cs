using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Profiles;

namespace ModsDude.Client.Core.Tests.Profiles;

public class ProfileHistoryTests
{
    [Fact]
    public void An_older_page_goes_below_what_is_read_and_keeps_the_first_head()
    {
        var history = Page(head: 9, "next", 9, 8).Append(Page(head: 10, null, 6, 5));

        Assert.Equal([9, 8, 6, 5], history.Revisions.Select(x => x.Number));
        Assert.Equal(9, history.HeadRevision);
        Assert.False(history.HasOlder);
        Assert.Equal(5, history.Oldest);
    }

    [Fact]
    public void A_revision_below_what_is_read_is_not_reached_while_older_pages_remain()
    {
        var history = Page(head: 9, "next", 9, 8);

        Assert.True(history.Reaches(8));
        Assert.False(history.Reaches(7));
    }

    /// <summary>A pruned revision, or one that never existed, must not keep a deep link paging forever.</summary>
    [Fact]
    public void Every_revision_is_reached_once_nothing_older_remains()
    {
        var history = Page(head: 9, null, 9, 8);

        Assert.True(history.Reaches(3));
    }

    [Fact]
    public void An_empty_history_has_no_oldest_and_reaches_everything()
    {
        var history = Page(head: 0, null);

        Assert.Null(history.Oldest);
        Assert.True(history.Reaches(1));
    }


    private static ProfileHistory Page(int head, string? next, params int[] numbers)
        => new([.. numbers.Select(x => new ProfileRevisionDto { Number = x })], head, next);
}
