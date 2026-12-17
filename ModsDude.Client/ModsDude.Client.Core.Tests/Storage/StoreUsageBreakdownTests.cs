using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Storage;
using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Tests.Storage;

public class StoreUsageBreakdownTests
{
    private static readonly DateTime _now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid _repoId = Guid.Parse("10000000-0000-0000-0000-000000000000");
    private static readonly Guid _otherRepoId = Guid.Parse("20000000-0000-0000-0000-000000000000");
    private static readonly IReadOnlySet<string> _noReservations = new HashSet<string>();
    private static readonly Guid _live = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid _archived = Guid.Parse("00000000-0000-0000-0000-00000000000b");


    [Fact]
    public void Each_blob_lands_in_the_strongest_bucket_that_applies()
    {
        var scan = Scan(
            Entry("aa01", 10),
            Entry("bb01", 20, shared: true),
            Entry("cc01", 30),
            Entry("dd01", 40),
            Entry("ee01", 50),
            Entry("ff01", 60),
            Entry("0a01", 70));

        var repo = Repo(_repoId, "Farm",
            [Version("applied", "aa01"), Version("live", "cc01"), Version("archived", "dd01"), Version("older", "ee01"), Version("unpinned", "ff01")],
            [Usage("applied", [_live]), Usage("live", [_live]), Usage("archived", [_archived]), Usage("older", [], past: 2)]);

        var report = StoreUsageBreakdown.Compute(scan, 1000, [Manifest("C:\\mods", ("applied", "aa01"))], [], _noReservations, [repo]);

        Assert.Equal(
            [
                (StoreUsageBucket.Applied, "aa01"),
                (StoreUsageBucket.LinkedElsewhere, "bb01"),
                (StoreUsageBucket.LiveProfile, "cc01"),
                (StoreUsageBucket.ArchivedProfile, "dd01"),
                (StoreUsageBucket.OlderRevisions, "ee01"),
                (StoreUsageBucket.Unpinned, "ff01"),
                (StoreUsageBucket.NotInRepos, "0a01")
            ],
            report.Rows.Select(x => (x.Bucket, Assert.Single(x.Items).Entry.Hash)));
        Assert.True(report.IsAttributed);
    }

    [Fact]
    public void Duplicates_count_as_freeable_but_not_as_unused()
    {
        var applied = Entry("aa01", 10);
        var duplicate = new ModFolderDuplicate(applied, new GameModFolder(Keys.Target(), "C:\\mods"), "C:\\mods\\applied.zip");

        var report = StoreUsageBreakdown.Compute(
            Scan(applied, Entry("0a01", 70)), 1000, [Manifest("C:\\mods", ("applied", "aa01"))], [duplicate], _noReservations, []);

        Assert.Equal(70, report.UnusedBytes);
        Assert.Equal(10, report.DuplicateBytes);
        Assert.Equal(80, report.FreeableBytes);
    }

    [Fact]
    public void Free_unused_takes_only_the_stores_own_blobs_nothing_current_needs()
    {
        var scan = Scan(Entry("cc01", 30), Entry("dd01", 40), Entry("ee01", 50), Entry("ff01", 60), Entry("0a01", 70), Entry("bb01", 5, shared: true));

        var repo = Repo(_repoId, "Farm",
            [Version("live", "cc01"), Version("archived", "dd01"), Version("older", "ee01"), Version("unpinned", "ff01")],
            [Usage("live", [_live]), Usage("archived", [_archived]), Usage("older", [], past: 1)]);

        var report = StoreUsageBreakdown.Compute(scan, 1000, [], [], _noReservations, [repo]);

        Assert.Equal(["0a01", "dd01", "ee01", "ff01"], report.Unused.Select(x => x.Entry.Hash).Order(StringComparer.Ordinal));
        Assert.Equal(40 + 50 + 60 + 70, report.UnusedBytes);
    }

    [Fact]
    public void A_live_profile_in_any_repo_outranks_an_archived_one_in_another()
    {
        var scan = Scan(Entry("cc01", 30));

        var archivedHere = Repo(_repoId, "Alpha", [Version("shared", "cc01")], [Usage("shared", [_archived])]);
        var liveThere = Repo(_otherRepoId, "Beta", [Version("shared", "CC01")], [Usage("shared", [_live])]);

        var report = StoreUsageBreakdown.Compute(scan, 1000, [], [], _noReservations, [archivedHere, liveThere]);

        var item = Assert.Single(Assert.Single(report.Rows).Items);
        Assert.Equal(StoreUsageBucket.LiveProfile, item.Bucket);
        Assert.Equal(
            [
                new StoreUsageClaim(StoreUsageClaimKind.LiveProfile, "Beta", "Live profile"),
                new StoreUsageClaim(StoreUsageClaimKind.ArchivedProfile, "Alpha", "Archived profile")
            ],
            item.Claims);
    }

    [Fact]
    public void A_head_profile_the_snapshot_does_not_know_counts_as_live()
    {
        var unknown = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
        var scan = Scan(Entry("cc01", 30));
        var repo = Repo(_repoId, "Farm", [Version("mystery", "cc01")], [Usage("mystery", [unknown])]);

        var report = StoreUsageBreakdown.Compute(scan, 1000, [], [], _noReservations, [repo]);

        Assert.Equal(StoreUsageBucket.LiveProfile, Assert.Single(report.Rows).Bucket);
        Assert.Empty(report.Unused);
    }

    [Fact]
    public void Usage_matches_versions_whatever_the_casing()
    {
        var scan = Scan(Entry("cc01", 30));
        var repo = Repo(_repoId, "Farm", [Version("FS25_Mod", "cc01")], [Usage("fs25_mod", [_live])]);

        var report = StoreUsageBreakdown.Compute(scan, 1000, [], [], _noReservations, [repo]);

        Assert.Equal(StoreUsageBucket.LiveProfile, Assert.Single(report.Rows).Bucket);
    }

    [Fact]
    public void Offline_only_what_this_machine_knows_is_attributed_and_nothing_is_unused()
    {
        var scan = Scan(Entry("aa01", 10), Entry("bb01", 20, shared: true), Entry("cc01", 30));

        var report = StoreUsageBreakdown.Compute(scan, 1000, [Manifest("C:\\mods", ("applied", "aa01"))], [], _noReservations, repos: null);

        Assert.Equal(
            [StoreUsageBucket.Applied, StoreUsageBucket.LinkedElsewhere, StoreUsageBucket.Unknown],
            report.Rows.Select(x => x.Bucket));
        Assert.False(report.IsAttributed);
        Assert.Empty(report.Unused);
    }

    [Fact]
    public void Rows_split_what_the_store_alone_holds_from_what_it_shares()
    {
        var scan = Scan(Entry("aa01", 10), Entry("aa02", 15, shared: true));

        var report = StoreUsageBreakdown.Compute(
            scan, 1000, [Manifest("C:\\mods", ("one", "aa01"), ("two", "aa02"))], [], _noReservations, repos: null);

        var row = Assert.Single(report.Rows);
        Assert.Equal(2, row.Files);
        Assert.Equal(10, row.OwnBytes);
        Assert.Equal(15, row.SharedBytes);
    }

    [Fact]
    public void Items_are_ordered_by_size_then_name_then_hash()
    {
        var scan = Scan(Entry("aa01", 10), Entry("aa02", 30), Entry("aa03", 10), Entry("aa04", 10));

        var report = StoreUsageBreakdown.Compute(
            scan, 1000, [Manifest("C:\\mods", ("zeta", "aa01"), ("big", "aa02"), ("alpha", "aa03"), ("alpha", "aa04"))], [], _noReservations, repos: null);

        Assert.Equal(["aa02", "aa03", "aa04", "aa01"], Assert.Single(report.Rows).Items.Select(x => x.Entry.Hash));
    }

    [Fact]
    public void The_eviction_preview_pins_what_mod_folders_run()
    {
        var scan = Scan(Entry("aa01", 50, daysAgo: 30), Entry("cc01", 50, daysAgo: 20), Entry("dd01", 50, daysAgo: 1));

        var report = StoreUsageBreakdown.Compute(scan, 100, [Manifest("C:\\mods", ("applied", "aa01"))], [], _noReservations, repos: null);

        Assert.Equal(["cc01"], report.Eviction.Evict.Select(x => x.Hash));
    }

    [Fact]
    public void The_eviction_preview_keeps_what_downloading_ahead_reserved()
    {
        var scan = Scan(Entry("aa01", 60, daysAgo: 3), Entry("bb01", 60, daysAgo: 2), Entry("cc01", 60, daysAgo: 1));

        var report = StoreUsageBreakdown.Compute(scan, 100, [], [], new HashSet<string>(["aa01"]), repos: null);

        Assert.Equal(["bb01", "cc01"], report.Eviction.Evict.Select(x => x.Hash));
    }

    [Fact]
    public void The_same_inputs_give_the_same_report()
    {
        var scan = Scan(Entry("cc01", 30), Entry("dd01", 30), Entry("ee01", 30));
        var first = Repo(_repoId, "Farm", [Version("a", "cc01"), Version("b", "dd01")], [Usage("a", [_live, _archived])]);
        var second = Repo(_otherRepoId, "Barn", [Version("c", "dd01")], [Usage("c", [], past: 1)]);

        var once = StoreUsageBreakdown.Compute(scan, 1000, [], [], _noReservations, [first, second]);
        var again = StoreUsageBreakdown.Compute(scan, 1000, [], [], _noReservations, [second, first]);

        Assert.Equal(Describe(once), Describe(again));
    }


    private static string Describe(StoreUsageReport report)
        => string.Join("|", report.Rows.SelectMany(row => row.Items.Select(item =>
            $"{row.Bucket}:{item.Entry.Hash}:{item.ModName}:{string.Join(",", item.Claims)}")));

    private static ContentStoreScan Scan(params ContentStoreEntry[] entries) => new(entries, 0, 0);

    private static ContentStoreEntry Entry(string hash, long length, bool shared = false, int daysAgo = 1)
        => new(hash, $"/store/blobs/{hash[..2]}/{hash}", length, _now.AddDays(-daysAgo), IsUniquelyHeld: shared is false);

    private static ModDto Version(string modId, string hash) => new()
    {
        ModId = modId,
        VersionId = "1.0.0",
        ContentHash = hash,
        DisplayName = modId
    };

    private static ModVersionUsage Usage(string modId, IReadOnlyList<Guid> head, int past = 0)
        => new(modId, "1.0.0", head, past);

    private static RepoUsageSnapshot Repo(Guid id, string name, IReadOnlyList<ModDto> versions, IReadOnlyList<ModVersionUsage> usage)
        => new(id, name, versions, usage, new Dictionary<Guid, StoreProfile>
        {
            [_live] = new("Live profile", IsArchived: false),
            [_archived] = new("Archived profile", IsArchived: true)
        });

    private static SyncManifest Manifest(string folder, params (string ModId, string Hash)[] entries) => new()
    {
        Target = new ModTargetRef(new GameIdentity("farmingSimulator", "fs25"), new TargetKey("mods")),
        RepoId = _repoId,
        ProfileId = _live,
        ProfileName = "Live profile",
        SyncedAt = DateTimeOffset.UnixEpoch,
        ModFolder = folder,
        Entries = [.. entries.Select(x => new SyncManifestEntry(x.ModId, "1.0.0", x.Hash, $"{x.ModId}.zip", 1, DateTimeOffset.UnixEpoch) { DisplayName = x.ModId })]
    };
}
