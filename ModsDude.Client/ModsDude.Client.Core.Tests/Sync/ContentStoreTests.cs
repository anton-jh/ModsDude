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

        store.Reclaim(CancellationToken.None);
        store.Evict(new HashSet<string>(), CancellationToken.None);

        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(lookalike));

        // And reports nothing, so the settings page offers nothing to reclaim or empty there.
        Assert.Equal(ContentStoreUsage.Empty, store.Measure());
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

        Assert.Equal(lastUsed, Assert.Single(from.Enumerate()).LastUsedUtc);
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

        var entry = Assert.Single(store.Enumerate());

        Assert.Equal(hash, entry.Hash);
        Assert.False(entry.IsUniquelyHeld);

        File.Delete(installed);

        // The store's own name still points at the data - which is what makes uninstalling from a
        // hardlink-served disk free.
        Assert.True(store.Contains(hash));
        Assert.True(Assert.Single(store.Enumerate()).IsUniquelyHeld);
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
        Assert.Equal(time.GetUtcNow().UtcDateTime, store.Enumerate().Single(x => x.Hash == used).LastUsedUtc);

        // Never used, so its own time stands in, and the used one is now the newer of the two.
        Assert.Equal(File.GetLastWriteTimeUtc(store.GetBlobPath(unused)), store.Enumerate().Single(x => x.Hash == unused).LastUsedUtc);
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
    public async Task Measuring_separates_what_is_held_from_what_emptying_would_give_back()
    {
        using var root = new TempDirectory("store-measure");
        var modFolder = root.CreateSubdirectory("mods");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var installedHash = await Store(store, "this one is installed and hardlinked");
        await Store(store, "this one is only in the store");

        Assert.True(
            FileLinks.TryCreateHardLink(Path.Combine(modFolder, "fs25_a.zip"), store.GetBlobPath(installedHash)),
            $"Could not create a hardlink under '{root.Path}'; the accounting cannot be verified here.");

        var usage = store.Measure();

        Assert.Equal(2, usage.Entries);
        Assert.Equal(Bytes("this one is installed and hardlinked").Length + Bytes("this one is only in the store").Length, usage.TotalBytes);

        // The number the size limit is about, and the only one deleting would actually free: the
        // hardlinked entry costs no bytes of its own.
        Assert.Equal(Bytes("this one is only in the store").Length, usage.ReclaimableBytes);
    }

    [Fact]
    public async Task Reclaiming_drops_the_unheld_blobs_and_leaves_the_rescued_files_alone()
    {
        using var root = new TempDirectory("store-reclaim");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var first = await Store(store, "one mod");
        var second = await Store(store, "another mod");

        var quarantine = store.GetQuarantineDirectory(DateTimeOffset.UtcNow);
        Directory.CreateDirectory(quarantine);
        File.WriteAllText(Path.Combine(quarantine, "something-nobody-registered.zip"), "rescued");

        var result = store.Reclaim(CancellationToken.None);

        Assert.Equal(2, result.EntriesDeleted);
        Assert.Equal(0, result.Failed);
        Assert.False(store.Contains(first));
        Assert.False(store.Contains(second));

        // The one part of a store that nothing can fetch back, so reclaiming never touches it -
        // deleting it is a separate act with its own question.
        Assert.True(File.Exists(Path.Combine(quarantine, "something-nobody-registered.zip")));
        Assert.True(store.Measure().QuarantineBytes > 0);
    }

    /// <summary>
    /// The whole of what separates reclaiming from emptying.
    /// </summary>
    /// <remarks>
    /// An entry hardlinked into a mod folder is one file under two names, so deleting the store's name
    /// frees not a single byte - the folder still holds the data. Dropping it would buy a guaranteed
    /// re-download for nothing, which is exactly what the old "Empty store" did to everything a
    /// profile was running while offering only the reclaimable figure back.
    /// </remarks>
    [Fact]
    public async Task Reclaiming_keeps_what_a_mod_folder_is_running()
    {
        using var root = new TempDirectory("store-reclaim-installed");
        var modFolder = root.CreateSubdirectory("mods");
        var store = new ContentStore("C:\\", root.CreateSubdirectory("store"), _oneGigabyte);

        var installed = await Store(store, "this one is installed and hardlinked");
        var spare = await Store(store, "this one is only in the store");

        Assert.True(
            FileLinks.TryCreateHardLink(Path.Combine(modFolder, "fs25_a.zip"), store.GetBlobPath(installed)),
            $"Could not create a hardlink under '{root.Path}'; the distinction cannot be verified here.");

        var reclaimable = store.Measure().ReclaimableBytes;

        var result = store.Reclaim(CancellationToken.None);

        // Only the spare one goes, and what came back is exactly what was offered.
        Assert.Equal(1, result.EntriesDeleted);
        Assert.Equal(reclaimable, result.BytesReclaimed);
        Assert.Equal(Bytes("this one is only in the store").Length, result.BytesReclaimed);

        Assert.True(store.Contains(installed));
        Assert.False(store.Contains(spare));

        // And the mod folder is untouched either way - which was true of emptying too, but emptying
        // left the next sync to fetch this back for no gain at all.
        Assert.True(File.Exists(Path.Combine(modFolder, "fs25_a.zip")));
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
