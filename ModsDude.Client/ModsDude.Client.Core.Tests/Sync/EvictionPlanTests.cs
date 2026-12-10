using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Tests.Sync;

public class EvictionPlanTests
{
    private static readonly DateTime _now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);


    [Fact]
    public void Nothing_is_dropped_inside_the_limit()
    {
        var plan = EvictionPlan.Compute([Entry("aa", 10, daysAgo: 5)], Pinned(), maxSizeBytes: 10);

        Assert.Empty(plan.Evict);
        Assert.False(plan.IsOverLimit);
        Assert.Equal(10, plan.OwnBytesAfter);
    }

    [Fact]
    public void The_least_recently_used_go_first_until_the_store_fits()
    {
        var plan = EvictionPlan.Compute(
            [Entry("aa", 10, daysAgo: 1), Entry("bb", 10, daysAgo: 30), Entry("cc", 10, daysAgo: 20)],
            Pinned(),
            maxSizeBytes: 15);

        Assert.Equal(["bb", "cc"], plan.Evict.Select(x => x.Hash));
        Assert.Equal(20, plan.BytesFreed);
        Assert.Equal(10, plan.OwnBytesAfter);
    }

    [Fact]
    public void A_tie_in_last_use_is_broken_by_hash()
    {
        var plan = EvictionPlan.Compute(
            [Entry("bb", 10, daysAgo: 3), Entry("aa", 10, daysAgo: 3)],
            Pinned(),
            maxSizeBytes: 10);

        Assert.Equal(["aa"], plan.Evict.Select(x => x.Hash));
    }

    [Fact]
    public void Shared_blobs_neither_count_nor_go()
    {
        var plan = EvictionPlan.Compute(
            [Entry("aa", 100, daysAgo: 30, shared: true), Entry("bb", 10, daysAgo: 1)],
            Pinned(),
            maxSizeBytes: 10);

        Assert.Empty(plan.Evict);
        Assert.Equal(10, plan.OwnBytes);
    }

    [Fact]
    public void Pinned_blobs_are_skipped_and_the_next_oldest_goes_instead()
    {
        var plan = EvictionPlan.Compute(
            [Entry("aa", 10, daysAgo: 30), Entry("bb", 10, daysAgo: 20), Entry("cc", 10, daysAgo: 1)],
            Pinned("AA"),
            maxSizeBytes: 20);

        Assert.Equal(["bb"], plan.Evict.Select(x => x.Hash));
    }


    private static ContentStoreEntry Entry(string hash, long length, int daysAgo, bool shared = false)
        => new(hash, $"/store/blobs/{hash[..2]}/{hash}", length, _now.AddDays(-daysAgo), IsUniquelyHeld: shared is false);

    private static HashSet<string> Pinned(params string[] hashes) => new(hashes, StringComparer.OrdinalIgnoreCase);
}
