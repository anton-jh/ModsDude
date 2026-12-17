using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Import;
using ModsDude.Client.Core.Sync;
using System.Security.Cryptography;
using System.Text;

namespace ModsDude.Client.Core.Tests.Sync;

public class ContentStoreFreeTests
{
    private const long _oneGigabyte = 1024L * 1024 * 1024;


    [Fact]
    public async Task Freeing_waits_for_an_apply_and_lists_the_blobs_only_once_it_holds_the_store()
    {
        using var root = new TempDirectory("free-waits");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        await Store(store, "one");

        var leases = new ResourceLeases();
        var maintenance = Maintenance(store, leases, root);
        var apply = await leases.AcquireSharedAsync([ResourceKeys.Store(store)], "an apply", CancellationToken.None);

        var waited = false;
        var selectedWhileApplyHeld = false;
        var applyReleased = false;

        var free = maintenance.FreeAsync(
            store,
            entries =>
            {
                selectedWhileApplyHeld = applyReleased is false;
                return entries;
            },
            null,
            CancellationToken.None,
            () => waited = true);

        await Task.Delay(50);
        Assert.False(free.IsCompleted);

        applyReleased = true;
        apply.Dispose();

        await free;

        Assert.True(waited);
        Assert.False(selectedWhileApplyHeld);
    }

    [Fact]
    public async Task Cancelling_while_waiting_for_the_store_deletes_nothing()
    {
        using var root = new TempDirectory("free-cancel-waiting");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        var hash = await Store(store, "one");

        var leases = new ResourceLeases();
        var maintenance = Maintenance(store, leases, root);
        using var apply = await leases.AcquireSharedAsync([ResourceKeys.Store(store)], "an apply", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var free = maintenance.FreeAsync(store, entries => entries, null, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => free);
        Assert.True(store.Contains(hash));
    }

    [Fact]
    public async Task Two_frees_at_once_both_finish_and_the_second_finds_nothing_left()
    {
        using var root = new TempDirectory("free-concurrent");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        await Store(store, "one");
        await Store(store, "two");

        var maintenance = Maintenance(store, new ResourceLeases(), root);

        var results = await Task.WhenAll(
            maintenance.FreeAsync(store, entries => entries, null, CancellationToken.None),
            maintenance.FreeAsync(store, entries => entries, null, CancellationToken.None));

        Assert.Equal(2, results.Sum(x => x.Deleted.EntriesDeleted));
        Assert.Empty(store.Enumerate(null, CancellationToken.None));
    }

    [Fact]
    public async Task A_lease_is_released_after_freeing()
    {
        using var root = new TempDirectory("free-releases");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        var leases = new ResourceLeases();

        await Maintenance(store, leases, root).FreeAsync(store, entries => entries, null, CancellationToken.None);

        using var after = leases.TryAcquireExclusive(ResourceKeys.Store(store), "the next one");
        Assert.NotNull(after);
    }


    private static ContentStoreMaintenance Maintenance(ContentStore store, ResourceLeases leases, TempDirectory root) => new(
        new FakeStoreProvider(store),
        new FakeModFolders(),
        new StorePins(new FakeModFolders(), new FakeStoreProvider(store), new SyncManifestStore(root.CreateSubdirectory("manifests")), NullLogger<StorePins>.Instance),
        leases,
        new FakeRecycleBin(),
        new FakeStoreIntegrity(),
        new NoDuplicates(),
        new TestSessionWork(),
        NullLogger<ContentStoreMaintenance>.Instance);

    private static async Task<string> Store(ContentStore store, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = ModContentHasher.Format(SHA256.HashData(bytes));

        await store.IngestAsync(new MemoryStream(bytes), hash, null, CancellationToken.None);

        return hash;
    }
}
