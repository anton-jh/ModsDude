using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Tests.Sync;

/// <summary>
/// Freeing space where a mod is on disk twice: a file the folder already had when it was applied, and
/// the store's own copy of the same bytes.
/// </summary>
public class ModFolderDuplicatesTests
{
    private const string _name = "fs25_a.zip";
    private static readonly string _content = SyncTestContent.File("1.0.0", "a");


    [Fact]
    public async Task A_copy_becomes_a_link_and_the_folder_stays_in_sync()
    {
        using var fixture = await DuplicatedAsync();
        var modified = File.GetLastWriteTimeUtc(fixture.Folder.Combine(_name));

        var result = await FreeAsync(fixture);

        Assert.Equal(new { Linked = 1, Bytes = (long)_content.Length, Failed = 0 }, new { result.Linked.Linked, Bytes = result.BytesFreed, result.Failed });
        Assert.Empty(result.Linked.Refusals);
        AssertLinked(fixture);
        Assert.Equal(modified, File.GetLastWriteTimeUtc(fixture.Folder.Combine(_name)));
        Assert.Equal([_name], fixture.FolderContents());
        Assert.Equal(DriftStatus.InSync, (await fixture.CheckDriftAsync()).Status);
        Assert.False((await fixture.PlanAsync()).HasWork);
    }

    [Fact]
    public async Task Freeing_again_finds_nothing_left()
    {
        using var fixture = await DuplicatedAsync();
        await FreeAsync(fixture);

        var result = await FreeAsync(fixture);

        Assert.Equal(0, result.Linked.Linked);
        Assert.Equal(0, result.BytesFreed);
        AssertLinked(fixture);
    }

    [Fact]
    public async Task A_running_game_keeps_its_files_and_is_named()
    {
        using var fixture = await DuplicatedAsync();
        fixture.Guard.Running = true;

        var result = await FreeAsync(fixture);

        Assert.Equal(["Test Game is running. Close it and try again."], result.Linked.Refusals);
        AssertSeparate(fixture);
    }

    [Fact]
    public async Task A_game_started_while_a_file_is_read_keeps_it()
    {
        using var fixture = await DuplicatedAsync();
        fixture.Guard.StartsAfterChecks = fixture.Guard.Checks + 1;

        var result = await FreeAsync(fixture);

        Assert.Single(result.Linked.Refusals);
        AssertSeparate(fixture);
    }

    [Fact]
    public async Task A_folder_being_applied_to_is_left_alone()
    {
        using var fixture = await DuplicatedAsync();
        using var apply = fixture.Leases.TryAcquireExclusive(ResourceKeys.Target(fixture.Target), "an apply");

        var result = await FreeAsync(fixture);

        Assert.Single(result.Linked.Refusals);
        AssertSeparate(fixture);
    }

    [Fact]
    public async Task A_target_that_does_not_allow_links_has_no_duplicates()
    {
        using var fixture = await DuplicatedAsync(supportsHardlinks: false);

        Assert.Empty(Duplicates(fixture).Find(fixture.ServingStore, fixture.ServingStore.Enumerate(null, CancellationToken.None)));
    }

    [Fact]
    public async Task A_file_changed_since_the_apply_is_not_a_duplicate()
    {
        using var fixture = await DuplicatedAsync();
        fixture.Install(_name, "the user's own version");

        var result = await FreeAsync(fixture);

        Assert.Equal(0, result.Linked.Linked);
        Assert.Equal("the user's own version", fixture.ReadInstalled(_name));
    }

    [Fact]
    public async Task A_file_whose_bytes_changed_under_the_same_size_and_time_is_kept()
    {
        using var fixture = await DuplicatedAsync();
        var path = fixture.Folder.Combine(_name);
        var modified = File.GetLastWriteTimeUtc(path);
        var other = SyncTestContent.File("1.0.0", "b");
        fixture.Install(_name, other);
        File.SetLastWriteTimeUtc(path, modified);

        var result = await FreeAsync(fixture);

        Assert.Equal(1, result.Failed);
        Assert.Equal(other, fixture.ReadInstalled(_name));
        Assert.Equal([_name], fixture.FolderContents());
    }

    [Fact]
    public async Task A_damaged_blob_never_replaces_the_good_file()
    {
        using var fixture = await DuplicatedAsync();
        File.WriteAllText(fixture.ServingStore.GetBlobPath(SyncTestContent.HashOf(_content)), "damaged");

        var result = await FreeAsync(fixture);

        Assert.Equal(1, result.Failed);
        Assert.Equal(_content, fixture.ReadInstalled(_name));
    }

    [Fact]
    public async Task A_file_in_use_is_counted_and_left()
    {
        using var fixture = await DuplicatedAsync();

        using (new FileStream(fixture.Folder.Combine(_name), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(1, (await FreeAsync(fixture)).Failed);
        }

        AssertSeparate(fixture);
        Assert.Equal([_name], fixture.FolderContents());
        Assert.Equal(DriftStatus.InSync, (await fixture.CheckDriftAsync()).Status);
    }

    [Fact]
    public async Task A_cancelled_run_leaves_the_file_whole_and_the_next_one_finishes()
    {
        using var fixture = await DuplicatedAsync();
        var duplicates = Duplicates(fixture);
        var found = duplicates.Find(fixture.ServingStore, fixture.ServingStore.Enumerate(null, CancellationToken.None));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => duplicates.LinkAsync(fixture.ServingStore, found, () => { }, new CancellationToken(canceled: true)));

        AssertSeparate(fixture);

        await FreeAsync(fixture);

        AssertLinked(fixture);
    }


    /// <summary>A folder that already held the mod when it was applied, and a store that got its own copy later.</summary>
    private static async Task<SyncFixture> DuplicatedAsync(bool supportsHardlinks = true)
    {
        var fixture = new SyncFixture(supportsHardlinks);
        fixture.Server.Pin("fs25_a", "1.0.0", _content);
        fixture.Install(_name, _content);
        await fixture.Service.RecordAlreadyMatchedAsync(await fixture.PlanAsync());
        await fixture.SeedIntoStoreAsync(_content);
        AssertSeparate(fixture);

        return fixture;
    }

    private static Task<StoreFreeResult> FreeAsync(SyncFixture fixture)
        => new ContentStoreMaintenance(
            new FakeStoreProvider(fixture.ServingStore),
            Folders(fixture),
            Pins(fixture),
            fixture.Leases,
            fixture.RecycleBin,
            fixture.Integrity,
            Duplicates(fixture),
            new TestSessionWork(),
            NullLogger<ContentStoreMaintenance>.Instance)
            .FreeAsync(fixture.ServingStore, _ => [], null, CancellationToken.None);

    private static ModFolderDuplicates Duplicates(SyncFixture fixture) => new(
        Pins(fixture),
        new FakeModTargetAdapters(_ => new ResolvedModTarget(fixture.Adapter, fixture.Adapter.Target)),
        new FakeDriftCandidates(new DriftCandidate(fixture.Game, "Test Game", Folders(fixture).GetAll(), null)),
        fixture.Guard,
        fixture.Leases,
        NullLogger<ModFolderDuplicates>.Instance);

    private static StorePins Pins(SyncFixture fixture)
        => new(Folders(fixture), new FakeStoreProvider(fixture.ServingStore), fixture.Manifests, NullLogger<StorePins>.Instance);

    private static FakeModFolders Folders(SyncFixture fixture) => new(new GameModFolder(fixture.Target, fixture.Folder.Path));

    private static void AssertLinked(SyncFixture fixture)
    {
        Assert.Equal(BlobIdentity(fixture), FileLinks.TryGetFileIdentity(fixture.Folder.Combine(_name)));
        Assert.Equal(_content, fixture.ReadInstalled(_name));
    }

    private static void AssertSeparate(SyncFixture fixture)
    {
        Assert.NotEqual(BlobIdentity(fixture), FileLinks.TryGetFileIdentity(fixture.Folder.Combine(_name)));
        Assert.Equal(_content, fixture.ReadInstalled(_name));
    }

    private static FileIdentity? BlobIdentity(SyncFixture fixture)
        => FileLinks.TryGetFileIdentity(fixture.ServingStore.GetBlobPath(SyncTestContent.HashOf(_content)));
}
