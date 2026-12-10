using Microsoft.Extensions.Time.Testing;
using ModsDude.Client.Core.Import;
using ModsDude.Client.Core.Sync;
using System.Security.Cryptography;
using System.Text;

namespace ModsDude.Client.Core.Tests.Sync;

public class ContentStoreTests
{
    private const long _oneGigabyte = 1024L * 1024 * 1024;


    [Fact]
    public async Task A_folder_that_already_holds_other_files_is_never_written_to()
    {
        using var root = new TempDirectory("store-foreign-folder");
        root.WriteFile("tmp/somebody's.txt", "not the store's");

        var store = new ContentStore("C:\\", root.Path, _oneGigabyte);
        var content = Bytes("a mod archive");

        await Assert.ThrowsAsync<Exceptions.UserFriendlyException>(
            () => store.IngestAsync(new MemoryStream(content), HashOf(content), null, CancellationToken.None));

        Assert.False(store.IsMarked);
        Assert.Equal(["somebody's.txt"], Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void A_folder_that_is_not_a_store_is_never_deleted_from()
    {
        using var root = new TempDirectory("store-foreign-reclaim");
        var foreign = root.WriteFile("tmp/somebody's.txt", "not the store's");
        var lookalike = root.WriteFile("blobs/ab/abcdef", "not a blob either");

        var store = new ContentStore("C:\\", root.Path, maxSizeBytes: 0);

        store.Free([new ContentStoreEntry("abcdef", lookalike, 1, DateTime.UtcNow, IsUniquelyHeld: true)], null, CancellationToken.None);
        store.Evict(new HashSet<string>(), CancellationToken.None);

        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(lookalike));

        // And reports nothing, so the storage page offers nothing to free there.
        Assert.Equal(ContentStoreScan.Empty, store.Scan(null, CancellationToken.None));
    }


    [Fact]
    public async Task Ingest_stores_the_bytes_at_their_own_address()
    {
        using var root = new TempDirectory("store-ingest");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var content = Bytes("a mod archive");
        var hash = HashOf(content);

        await store.IngestAsync(new MemoryStream(content), hash, null, CancellationToken.None);

        Assert.True(store.Contains(hash));
        Assert.Equal(content, await File.ReadAllBytesAsync(store.GetBlobPath(hash)));

        // The two-character prefix keeps directory sizes sane; thousands of versions in one flat
        // directory is a filesystem hazard on Windows.
        Assert.Equal(
            Path.Combine(root.Path, "store", "blobs", hash[..2], hash),
            store.GetBlobPath(hash));
    }

    [Fact]
    public async Task Ingest_refuses_bytes_that_do_not_hash_to_the_declared_address()
    {
        using var root = new TempDirectory("store-verify");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var declared = HashOf(Bytes("what the repo says is there"));

        var exception = await Assert.ThrowsAsync<ContentVerificationException>(
            () => store.IngestAsync(new MemoryStream(Bytes("hostile bytes")), declared, null, CancellationToken.None));

        Assert.Equal(declared, exception.ExpectedHash);
        Assert.NotEqual(declared, exception.ActualHash);

        // Nothing landed - not at the declared address, and not left behind as a temporary file
        // either. This single check is what makes a store shared between repos safe.
        Assert.False(store.Contains(declared));
        Assert.False(store.Contains(exception.ActualHash));
        Assert.DoesNotContain(Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories), x => x.EndsWith("modsdude-store.txt") is false);
    }

    [Fact]
    public async Task Ingesting_a_file_verifies_it_before_taking_it()
    {
        using var root = new TempDirectory("store-ingest-file");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var path = root.WriteFile("mods/fs25_a.zip", "the user's own bytes");
        var declared = HashOf(Bytes("something else entirely"));

        await Assert.ThrowsAsync<ContentVerificationException>(
            () => store.IngestFileAsync(path, declared, CancellationToken.None));

        // A mod-folder file is a file the user could have replaced with anything, so a failed check
        // must leave it where it is rather than consuming it.
        Assert.True(File.Exists(path));
        Assert.False(store.Contains(declared));
    }

    [Fact]
    public async Task Ingesting_a_file_moves_it()
    {
        using var root = new TempDirectory("store-move");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var path = root.WriteFile("mods/fs25_a.zip", "uninstalled mod");
        var hash = HashOf(Bytes("uninstalled mod"));

        await store.IngestFileAsync(path, hash, CancellationToken.None);

        Assert.False(File.Exists(path));
        Assert.True(store.Contains(hash));
    }

    [Fact]
    public async Task Copying_from_another_store_verifies_as_it_streams()
    {
        using var source = new TempDirectory("store-source");
        using var target = new TempDirectory("store-target");

        var from = new ContentStore("D:\\", source.Path, _oneGigabyte);
        var to = new ContentStore("C:\\", target.Path, _oneGigabyte);

        var content = Bytes("a mod both disks want");
        var hash = HashOf(content);

        await from.IngestAsync(new MemoryStream(content), hash, null, CancellationToken.None);
        await to.CopyFromAsync(from, hash, null, CancellationToken.None);

        Assert.True(to.Contains(hash));

        // A store entry that has rotted, or been rewritten through a hardlink, is caught on the way
        // across rather than installed.
        File.Delete(to.GetBlobPath(hash));
        await File.WriteAllTextAsync(from.GetBlobPath(hash), "rewritten underneath us");

        await Assert.ThrowsAsync<ContentVerificationException>(
            () => to.CopyFromAsync(from, hash, null, CancellationToken.None));

        Assert.False(to.Contains(hash));
    }

    [Fact]
    public async Task Copying_from_another_store_leaves_the_source_entry_last_used_when_it_was()
    {
        using var source = new TempDirectory("store-source");
        using var target = new TempDirectory("store-target");

        var from = new ContentStore("D:\\", source.Path, _oneGigabyte);
        var to = new ContentStore("C:\\", target.Path, _oneGigabyte);

        var content = Bytes("a mod both disks want");
        var hash = HashOf(content);
        var lastUsed = new DateTime(2025, 4, 18, 20, 32, 0, DateTimeKind.Utc);

        await from.IngestAsync(new MemoryStream(content), hash, null, CancellationToken.None);
        from.SetLastUsed(hash, lastUsed);

        await to.CopyFromAsync(from, hash, null, CancellationToken.None);

        Assert.Equal(lastUsed, Assert.Single(from.Enumerate(null, CancellationToken.None)).LastUsedUtc);
    }

    [Fact]
    public async Task An_entry_hardlinked_into_a_mod_folder_is_not_uniquely_held()
    {
        using var root = new TempDirectory("store-links");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        var modFolder = root.CreateSubdirectory("mods");

        var content = Bytes("an installed mod");
        var hash = HashOf(content);

        await store.IngestAsync(new MemoryStream(content), hash, null, CancellationToken.None);

        var installed = Path.Combine(modFolder, "fs25_a.zip");
        var linked = FileLinks.TryCreateHardLink(installed, store.GetBlobPath(hash));

        Assert.True(linked,
            $"Could not create a hardlink under '{root.Path}'. The temp directory is not on a filesystem " +
            "that supports them, so store accounting cannot be verified here.");

        var entry = Assert.Single(store.Enumerate(null, CancellationToken.None));

        Assert.Equal(hash, entry.Hash);
        Assert.False(entry.IsUniquelyHeld);

        File.Delete(installed);

        // The store's own name still points at the data - which is what makes uninstalling from a
        // hardlink-served disk free.
        Assert.True(store.Contains(hash));
        Assert.True(Assert.Single(store.Enumerate(null, CancellationToken.None)).IsUniquelyHeld);
    }

    [Fact]
    public async Task Eviction_counts_only_what_the_store_uniquely_holds()
    {
        using var root = new TempDirectory("store-eviction-accounting");
        var modFolder = root.CreateSubdirectory("mods");

        // A limit of ten bytes against two entries of well over that: whether anything is dropped
        // comes down entirely to which of them the accounting counts.
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), maxSizeBytes: 10);

        var installedHash = await Store(store, "this one is installed and hardlinked");
        var idleHash = await Store(store, "this one is only in the store");

        Assert.True(
            FileLinks.TryCreateHardLink(Path.Combine(modFolder, "fs25_a.zip"), store.GetBlobPath(installedHash)),
            $"Could not create a hardlink under '{root.Path}'; the eviction rule cannot be verified here.");

        var result = store.Evict(new HashSet<string>(), CancellationToken.None);

        // Only the idle entry counted, and only the idle entry went: evicting a hardlinked entry
        // reclaims nothing, because the mod folder still names the same bytes.
        Assert.Equal(1, result.EntriesEvicted);
        Assert.True(store.Contains(installedHash));
        Assert.False(store.Contains(idleHash));
    }

    [Fact]
    public async Task Eviction_drops_the_least_recently_used_first_and_never_what_a_profile_needs()
    {
        using var root = new TempDirectory("store-eviction-order");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), maxSizeBytes: 40);

        var oldest = await Store(store, "aaaaaaaaaaaaaaaaaaaa");
        var middle = await Store(store, "bbbbbbbbbbbbbbbbbbbb");
        var newest = await Store(store, "cccccccccccccccccccc");

        Age(store, oldest, TimeSpan.FromDays(30));
        Age(store, middle, TimeSpan.FromDays(20));
        Age(store, newest, TimeSpan.FromDays(1));

        var result = store.Evict(new HashSet<string>(), CancellationToken.None);

        Assert.Equal(1, result.EntriesEvicted);
        Assert.False(store.Contains(oldest));
        Assert.True(store.Contains(middle));
        Assert.True(store.Contains(newest));

        // Pinning what an active profile needs: the sweep skips it and takes the next oldest, since
        // evicting it would guarantee a re-download on the very next sync.
        var tighter = new ContentStore("C:\\", root.CreateSubdirectory("store"), maxSizeBytes: 20);

        Age(store, middle, TimeSpan.FromDays(20));
        tighter.Evict(new HashSet<string>([middle], StringComparer.OrdinalIgnoreCase), CancellationToken.None);

        Assert.True(store.Contains(middle));
        Assert.False(store.Contains(newest));
    }

    [Fact]
    public async Task Using_an_entry_records_it_without_touching_the_blob()
    {
        using var root = new TempDirectory("store-touch");
        var time = new FakeTimeProvider();
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte, time: time);

        var used = await Store(store, "aaaaaaaaaaaaaaaaaaaa");
        var unused = await Store(store, "bbbbbbbbbbbbbbbbbbbb");

        Age(store, used, TimeSpan.FromDays(30));
        Age(store, unused, TimeSpan.FromDays(1));

        var blobWritten = File.GetLastWriteTimeUtc(store.GetBlobPath(used));

        store.Touch(used);

        // A hardlinked blob is a mod folder's file, whose time the sync manifest recorded.
        Assert.Equal(blobWritten, File.GetLastWriteTimeUtc(store.GetBlobPath(used)));
        Assert.Equal(time.GetUtcNow().UtcDateTime, store.Enumerate(null, CancellationToken.None).Single(x => x.Hash == used).LastUsedUtc);

        // Never used, so its own time stands in, and the used one is now the newer of the two.
        Assert.Equal(File.GetLastWriteTimeUtc(store.GetBlobPath(unused)), store.Enumerate(null, CancellationToken.None).Single(x => x.Hash == unused).LastUsedUtc);
    }

    [Fact]
    public async Task Ingest_leaves_an_existing_entry_alone()
    {
        using var root = new TempDirectory("store-existing");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        var modFolder = root.CreateSubdirectory("mods");

        var content = Bytes("shared by two repos");
        var hash = HashOf(content);

        await store.IngestAsync(new MemoryStream(content), hash, null, CancellationToken.None);

        var installed = Path.Combine(modFolder, "fs25_a.zip");

        Assert.True(
            FileLinks.TryCreateHardLink(installed, store.GetBlobPath(hash)),
            $"Could not create a hardlink under '{root.Path}'.");

        await store.IngestAsync(new MemoryStream(content), hash, null, CancellationToken.None);

        // Replacing the file would break every hardlink already pointing at it, and the content is
        // the same by construction, so there is nothing to gain by writing.
        Assert.Equal(2, FileLinks.TryGetLinkCount(store.GetBlobPath(hash)));
    }


    [Fact]
    public async Task Scanning_separates_what_the_store_alone_holds_from_what_it_shares()
    {
        using var root = new TempDirectory("store-scan");
        var modFolder = root.CreateSubdirectory("mods");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var installedHash = await Store(store, "this one is installed and hardlinked");
        await Store(store, "this one is only in the store");

        Assert.True(
            FileLinks.TryCreateHardLink(Path.Combine(modFolder, "fs25_a.zip"), store.GetBlobPath(installedHash)),
            $"Could not create a hardlink under '{root.Path}'; the accounting cannot be verified here.");

        var scan = store.Scan(null, CancellationToken.None);

        Assert.Equal(2, scan.Entries.Count);
        Assert.Equal(Bytes("this one is only in the store").Length, scan.OwnBytes);
        Assert.Equal(Bytes("this one is installed and hardlinked").Length, scan.SharedBytes);
    }

    [Fact]
    public async Task Scanning_lists_every_blob_in_hash_order_and_reports_each_prefix_folder()
    {
        using var root = new TempDirectory("store-scan-order");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var hashes = new List<string>();

        for (var i = 0; i < 40; i++)
        {
            hashes.Add(await Store(store, $"mod number {i}"));
        }

        var reports = new List<ContentStoreScanProgress>();
        var scan = store.Scan(new SynchronousProgress<ContentStoreScanProgress>(reports.Add), CancellationToken.None);

        Assert.Equal(hashes.Order(StringComparer.Ordinal), scan.Entries.Select(x => x.Hash));

        var folders = hashes.Select(x => x[..2]).Distinct().Count();
        Assert.Equal(folders, reports.Max(x => x.FoldersScanned));
        Assert.All(reports, x => Assert.Equal(folders, x.TotalFolders));
    }

    [Fact]
    public async Task A_cancelled_scan_stops()
    {
        using var root = new TempDirectory("store-scan-cancel");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        await Store(store, "a mod");

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.ThrowsAny<OperationCanceledException>(() => store.Scan(null, cancellation.Token));
    }

    [Fact]
    public async Task Scanning_reports_rescued_and_temporary_files_apart_from_blobs()
    {
        using var root = new TempDirectory("store-scan-extras");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);
        await Store(store, "a mod");

        var quarantine = store.GetQuarantineDirectory(DateTimeOffset.UtcNow);
        Directory.CreateDirectory(quarantine);
        File.WriteAllText(Path.Combine(quarantine, "rescued.zip"), "rescued");
        File.WriteAllText(Path.Combine(root.Path, "store", "tmp", "half.part"), "half");

        var scan = store.Scan(null, CancellationToken.None);

        Assert.Single(scan.Entries);
        Assert.Equal("rescued".Length, scan.QuarantineBytes);
        Assert.Equal("half".Length, scan.TemporaryBytes);
    }

    [Fact]
    public async Task Freeing_deletes_the_given_blobs_and_temporary_files_and_leaves_rescued_files_alone()
    {
        using var root = new TempDirectory("store-free");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var first = await Store(store, "one mod");
        var kept = await Store(store, "another mod");

        var quarantine = store.GetQuarantineDirectory(DateTimeOffset.UtcNow);
        Directory.CreateDirectory(quarantine);
        File.WriteAllText(Path.Combine(quarantine, "something-nobody-registered.zip"), "rescued");
        File.WriteAllText(Path.Combine(root.Path, "store", "tmp", "half.part"), "half");

        var entries = store.Enumerate(null, CancellationToken.None);
        var result = store.Free([.. entries.Where(x => x.Hash == first)], null, CancellationToken.None);

        Assert.Equal(1, result.EntriesDeleted);
        Assert.Equal(0, result.Failed);
        Assert.Equal(Bytes("one mod").Length + "half".Length, result.BytesFreed);
        Assert.False(store.Contains(first));
        Assert.True(store.Contains(kept));
        Assert.True(File.Exists(Path.Combine(quarantine, "something-nobody-registered.zip")));
    }

    [Fact]
    public async Task Freeing_skips_a_blob_a_mod_folder_has_linked_since_it_was_listed()
    {
        using var root = new TempDirectory("store-free-linked");
        var modFolder = root.CreateSubdirectory("mods");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var hash = await Store(store, "listed while only the store held it");
        var listed = store.Enumerate(null, CancellationToken.None);

        Assert.True(
            FileLinks.TryCreateHardLink(Path.Combine(modFolder, "fs25_a.zip"), store.GetBlobPath(hash)),
            $"Could not create a hardlink under '{root.Path}'.");

        var result = store.Free(listed, null, CancellationToken.None);

        Assert.Equal(0, result.EntriesDeleted);
        Assert.True(store.Contains(hash));
    }

    [Fact]
    public async Task Freeing_again_after_a_cancel_reaches_the_same_end()
    {
        using var root = new TempDirectory("store-free-cancel");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        for (var i = 0; i < 5; i++)
        {
            await Store(store, $"mod {i}");
        }

        using var cancellation = new CancellationTokenSource();
        var entries = store.Enumerate(null, CancellationToken.None);

        Assert.ThrowsAny<OperationCanceledException>(() => store.Free(
            entries,
            new SynchronousProgress<int>(deleted => { if (deleted == 2) cancellation.Cancel(); }),
            cancellation.Token));

        Assert.Equal(3, store.Enumerate(null, CancellationToken.None).Count);

        store.Free(store.Enumerate(null, CancellationToken.None), null, CancellationToken.None);
        var again = store.Free(entries, null, CancellationToken.None);

        Assert.Empty(store.Enumerate(null, CancellationToken.None));
        Assert.Equal(0, again.EntriesDeleted);
    }

    private static async Task<string> Store(ContentStore store, string content)
    {
        var bytes = Bytes(content);
        var hash = HashOf(bytes);

        await store.IngestAsync(new MemoryStream(bytes), hash, null, CancellationToken.None);

        return hash;
    }

    private static void Age(ContentStore store, string hash, TimeSpan by)
        => File.SetLastWriteTimeUtc(store.GetBlobPath(hash), DateTime.UtcNow - by);

    private static byte[] Bytes(string content) => Encoding.UTF8.GetBytes(content);

    private static string HashOf(byte[] content) => ModContentHasher.Format(SHA256.HashData(content));
}
