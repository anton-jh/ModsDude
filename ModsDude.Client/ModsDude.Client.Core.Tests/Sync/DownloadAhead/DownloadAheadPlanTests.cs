using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Sync.DownloadAhead;

namespace ModsDude.Client.Core.Tests.Sync.DownloadAhead;

public class DownloadAheadPlanTests : IDisposable
{
    private static readonly DownloadAheadKey _key = new(Guid.Parse("10000000-0000-0000-0000-000000000000"), Guid.NewGuid(), 5);
    private static readonly DateTime _now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _root = new("download-ahead-plan");


    public void Dispose() => _root.Dispose();


    [Fact]
    public async Task Missing_blobs_are_items_and_every_needed_blob_is_reserved()
    {
        var store = new ContentStore("C:\\", _root.CreateSubdirectory("store"), maxSizeBytes: 1L << 30);
        await store.IngestAsync(new MemoryStream(SyncTestContent.Bytes("held")), SyncTestContent.HashOf("held"), null, CancellationToken.None);

        var plan = DownloadAheadPlan.Compute([Need([Mod("a", "held"), Mod("b", "missing")])], _ => store, new HashSet<(DownloadAheadKey, string)>());

        var item = Assert.Single(plan.Items);
        Assert.Equal(SyncTestContent.HashOf("missing"), item.Fetch.Hash);
        Assert.Equal([_key], item.Keys);
        Assert.Equal(
            [SyncTestContent.HashOf("held"), SyncTestContent.HashOf("missing")],
            Assert.Single(plan.Reserved).Value.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_blob_two_revisions_need_is_one_item_for_both()
    {
        var store = new ContentStore("C:\\", _root.CreateSubdirectory("store"), maxSizeBytes: 1L << 30);
        var other = _key with { ProfileId = Guid.NewGuid() };

        var plan = DownloadAheadPlan.Compute(
            [Need([Mod("a", "shared")]), Need([Mod("a", "shared")], other)],
            _ => store,
            new HashSet<(DownloadAheadKey, string)>());

        Assert.Equal([_key, other], Assert.Single(plan.Items).Keys.OrderBy(x => x.ProfileId == _key.ProfileId ? 0 : 1));
    }

    [Fact]
    public void A_blob_the_server_does_not_have_is_left_to_the_apply()
    {
        var store = new ContentStore("C:\\", _root.CreateSubdirectory("store"), maxSizeBytes: 1L << 30);
        var lost = new HashSet<(DownloadAheadKey, string)> { (_key, SyncTestContent.HashOf("lost")) };

        var plan = DownloadAheadPlan.Compute([Need([Mod("a", "lost")])], _ => store, lost);

        Assert.Empty(plan.Items);
    }

    [Fact]
    public void A_blob_is_needed_until_every_folder_the_store_serves_holds_the_file()
    {
        var store = new ContentStore("C:\\", _root.CreateSubdirectory("store"), maxSizeBytes: 1L << 30);

        var plan = DownloadAheadPlan.Compute(
            [Need([Mod("a", "both"), Mod("b", "one")], null, ("C:\\client", ["both", "one"]), ("C:\\server", ["both"]))],
            _ => store,
            new HashSet<(DownloadAheadKey, string)>());

        Assert.Equal(SyncTestContent.HashOf("one"), Assert.Single(plan.Items).Fetch.Hash);
    }

    [Fact]
    public void What_fits_counts_what_a_sweep_could_drop()
    {
        var entries = new[] { Entry("aa01", 60, daysAgo: 3), Entry("bb01", 30, daysAgo: 1) };

        Assert.True(DownloadAheadPlan.Fits(entries, new HashSet<string>(), maxSizeBytes: 100, neededBytes: 60));
        Assert.False(DownloadAheadPlan.Fits(entries, new HashSet<string>(["aa01"]), maxSizeBytes: 100, neededBytes: 60));
        Assert.False(DownloadAheadPlan.Fits(entries, new HashSet<string>(), maxSizeBytes: 100, neededBytes: 101));
    }


    private static DownloadAheadNeed Need(IReadOnlyList<DesiredMod> mods, DownloadAheadKey? key = null)
        => Need(mods, key, ("C:\\games\\mods", []));

    private static DownloadAheadNeed Need(IReadOnlyList<DesiredMod> mods, DownloadAheadKey? key, params (string Path, string[] InPlace)[] folders)
        => new(
            new DownloadAheadTarget(Keys.Game(), key ?? _key, [.. folders.Select(x => new DownloadAheadFolder(x.Path, Applied(x.Path)))]),
            mods,
            folders.ToDictionary(x => x.Path, x => (IReadOnlySet<string>)x.InPlace.Select(SyncTestContent.HashOf).ToHashSet()));

    private static SyncManifest Applied(string folder) => new()
    {
        Target = Keys.Target(),
        RepoId = _key.RepoId,
        ProfileId = _key.ProfileId,
        SyncedAt = DateTimeOffset.UnixEpoch,
        ModFolder = folder,
        Entries = []
    };

    private static DesiredMod Mod(string id, string content)
        => new(Keys.Mod(id), Keys.V("1"), SyncTestContent.HashOf(content), Locked: false) { SizeBytes = SyncTestContent.Bytes(content).Length };

    private static ContentStoreEntry Entry(string hash, long length, int daysAgo)
        => new(hash, $"C:\\store\\{hash}", length, _now.AddDays(-daysAgo), IsUniquelyHeld: true);
}
