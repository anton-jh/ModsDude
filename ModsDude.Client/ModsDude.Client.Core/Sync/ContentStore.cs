using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Import;
using System.Security.Cryptography;

namespace ModsDude.Client.Core.Sync;

/// <summary>
/// One volume's content-addressed store of mod files: <c>{root}/blobs/{hash[0..2]}/{hash}</c>,
/// shared by every repo and game it serves.
/// </summary>
/// <remarks>
/// <para>
/// Nothing in here records what a file <em>is</em>. The mapping from <c>(repoId, modId, versionId)</c>
/// to a hash lives on the server and arrives with the profile, and that indirection is the entire
/// security property: two repos disagreeing about what <c>modA/v1</c> contains ask for two different
/// addresses, so neither can serve the other's bytes.
/// </para>
/// <para>
/// Which means <b>every lookup here is keyed by hash and nothing else</b>, and <b>every path in
/// verifies</b> - see <see cref="IngestAsync"/>. One unverified write, or one lookup keyed by mod id,
/// and the isolation argument is gone.
/// </para>
/// <para>
/// Blobs are deliberately left writable, and the exposure that opens is answered by <b>detection
/// rather than prevention</b> - see <see cref="VerifyAsync"/>. Marking them read-only would turn an
/// in-place rewrite through a hardlink into a loud failure rather than silent corruption, but on
/// Windows the read-only attribute also blocks unlinking the name, which is exactly the harmless
/// thing an in-game updater does when it renames over a mod file. Everything here is
/// re-downloadable by construction, so catching a rewritten blob promptly costs a download and
/// lands in nearly the same place as preventing one.
/// </para>
/// </remarks>
public sealed class ContentStore
{
    private const string _blobsDirectory = "blobs";
    private const string _temporaryDirectory = "tmp";
    private const string _quarantineDirectory = "quarantine";
    private const string _usedDirectory = "used";
    private const string _linkProbeExtension = ".linkprobe";

    /// <summary>
    /// What makes a folder a store. Written before anything else, and only into an empty folder, so
    /// the store never writes to or deletes from a folder that holds anything of the user's.
    /// </summary>
    private const string _markerFile = "modsdude-store.txt";

    /// <summary>
    /// When an entry was last used is the last-write time of its empty marker in
    /// <c>{root}/used</c>, never of the blob: a blob hardlinked into a mod folder is that folder's
    /// file, and re-stamping it would change the time the sync manifest recorded. Refreshing it on
    /// every hit would cost a metadata write per file per sync, so a hit only re-stamps an entry that
    /// has already gone stale.
    /// </summary>
    private static readonly TimeSpan _timestampRefreshInterval = TimeSpan.FromHours(12);

    private const int _scanParallelism = 4;


    public ContentStore(
        string volumeRoot,
        string rootPath,
        long maxSizeBytes,
        ILogger? logger = null,
        TimeProvider? time = null,
        IContentStoreChanges? changes = null)
    {
        Log = logger ?? NullLogger.Instance;
        Time = time ?? TimeProvider.System;
        Changes = changes;
        VolumeRoot = volumeRoot;
        RootPath = rootPath;
        MaxSizeBytes = maxSizeBytes;
    }


    /// <summary>The volume this store lives on, in the form <see cref="Persistence.ClientSettings"/> keys by.</summary>
    public string VolumeRoot { get; }

    public string RootPath { get; }

    public long MaxSizeBytes { get; }

    /// <summary>Never null: a store built without one is a store nothing is listening to.</summary>
    private ILogger Log { get; }

    private TimeProvider Time { get; }

    private IContentStoreChanges? Changes { get; }

    /// <summary>Whether this folder is a store. Nothing is read from, counted in or deleted from one that is not.</summary>
    public bool IsMarked => File.Exists(Path.Combine(RootPath, _markerFile));


    /// <summary>Whether a store may live at <paramref name="path"/>: nothing there yet, an empty folder, or already a store.</summary>
    public static bool CanBeRootAt(string path)
        => Directory.Exists(path) is false
            || Directory.EnumerateFileSystemEntries(path).Any() is false
            || File.Exists(Path.Combine(path, _markerFile));

    /// <summary>A path in the store's own temporary folder that nothing is using.</summary>
    private string CreateTemporaryPath(string extension = ".part")
    {
        EnsureMarked();

        var path = Path.Combine(RootPath, _temporaryDirectory, $"{Guid.NewGuid():N}{extension}");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        return path;
    }


    public string GetBlobPath(string hash)
    {
        var normalized = Normalize(hash);

        return Path.Combine(RootPath, _blobsDirectory, normalized[..2], normalized);
    }

    public bool Contains(string hash)
    {
        return File.Exists(GetBlobPath(hash));
    }

    /// <summary>The size of the entry, or null when the store does not hold it.</summary>
    public long? GetSize(string hash)
    {
        var info = new FileInfo(GetBlobPath(hash));

        return info.Exists ? info.Length : null;
    }

    public Stream OpenRead(string hash)
    {
        return new FileStream(GetBlobPath(hash), FileMode.Open, FileAccess.Read, FileShare.Read, FileSystemHelper.StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    /// <summary>
    /// Writes <paramref name="content"/> into the store at <paramref name="expectedHash"/>, hashing
    /// as it streams and refusing anything that does not add up.
    /// </summary>
    /// <remarks>
    /// This check is what makes a store shared between repos safe, so it has no fast path and no way
    /// around it. A hostile member of one repo who declares another repo's hash while uploading
    /// different bytes only breaks their own repo's mod: verification fails here and nothing is
    /// stored. Landing content at an address it does not hash to would take a second preimage of
    /// SHA-256.
    /// </remarks>
    /// <exception cref="ContentVerificationException">The bytes do not hash to the declared address.</exception>
    public async Task<long> IngestAsync(Stream content, string expectedHash, IProgress<long>? bytesWritten, CancellationToken cancellationToken)
    {
        var temporaryPath = CreateTemporaryPath();

        try
        {
            var (hash, length) = await WriteAndHashAsync(content, temporaryPath, bytesWritten, cancellationToken);

            if (ModContentHasher.Matches(hash, expectedHash) is false)
            {
                throw new ContentVerificationException(expectedHash, hash);
            }

            Place(temporaryPath, expectedHash);

            return length;
        }
        finally
        {
            FileSystemHelper.TryDeleteFile(temporaryPath, Log);
        }
    }

    /// <summary>
    /// Moves a mod-folder file that is being uninstalled into the store.
    /// </summary>
    /// <remarks>
    /// Hashed before it lands, exactly like a download. A mod-folder file is a file the user could
    /// have replaced with anything, so taking its word for what it contains would put unverified
    /// bytes at a verified address - which is the one thing the store cannot allow. Moved through the
    /// temporary folder for the same reason: across volumes the move is a copy, and one cut short must
    /// never sit at the address. On the same volume both moves are renames, which is what makes
    /// uninstalling from a hardlink-served disk free.
    /// </remarks>
    public async Task<long> IngestFileAsync(string sourcePath, string expectedHash, CancellationToken cancellationToken)
    {
        EnsureMarked();

        var hash = await HashFileAsync(sourcePath, cancellationToken);

        if (ModContentHasher.Matches(hash, expectedHash) is false)
        {
            throw new ContentVerificationException(expectedHash, hash);
        }

        var blobPath = GetBlobPath(expectedHash);

        if (File.Exists(blobPath))
        {
            // Somebody put it there while this was hashing. The address decides the content, so
            // there is nothing to reconcile - and overwriting would break every hardlink into it.
            File.Delete(sourcePath);

            return new FileInfo(blobPath).Length;
        }

        var length = new FileInfo(sourcePath).Length;
        var temporaryPath = CreateTemporaryPath();

        try
        {
            await FileSystemHelper.MoveFileAsync(sourcePath, temporaryPath, Log, cancellationToken);

            Place(temporaryPath, expectedHash);
        }
        finally
        {
            FileSystemHelper.TryDeleteFile(temporaryPath, Log);
        }

        return length;
    }

    /// <summary>
    /// Replaces a mod-folder file with a hardlink to the blob holding the same bytes, so they are on
    /// disk once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both files are hashed first: the replaced one may be deleted only because the store is proven to
    /// hold its exact bytes. The link is made beside the file and moved over it, so the name always
    /// holds a whole file.
    /// </para>
    /// <para>
    /// The blob takes the file's modification time, which every name of a file shares. So the manifest
    /// still describes the file, however far this got. Only for a blob no other folder shares, whose
    /// manifest the change would upset; the caller holds the store's exclusive lease.
    /// </para>
    /// </remarks>
    /// <param name="beforeReplacing">Called once both are verified; throwing leaves the file as it was.</param>
    /// <exception cref="ContentVerificationException">The file or the blob holds something else.</exception>
    /// <exception cref="IOException">The file changed meanwhile, is in use, or can't be linked.</exception>
    public async Task ReplaceWithLinkAsync(string path, ContentStoreEntry blob, Action beforeReplacing, CancellationToken cancellationToken)
    {
        var before = new FileInfo(path);
        var (size, modifiedUtc) = (before.Length, before.LastWriteTimeUtc);

        foreach (var file in new[] { path, blob.Path })
        {
            var hash = await HashFileAsync(file, cancellationToken);

            if (ModContentHasher.Matches(hash, blob.Hash) is false)
            {
                throw new ContentVerificationException(blob.Hash, hash);
            }
        }

        beforeReplacing();

        var now = new FileInfo(path);

        if (now.Exists is false || now.Length != size || now.LastWriteTimeUtc != modifiedUtc)
        {
            throw new IOException($"'{path}' changed while it was being read, so it was left alone.");
        }

        if (IsUniquelyHeld(blob.Path) is false)
        {
            throw new IOException($"The store blob '{blob.Hash}' is shared by now, so '{path}' was left alone.");
        }

        var staging = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}{FileSystemHelper.StagingExtension}");

        // A blob with no marker is ordered by its modification time, which is about to change.
        SetLastUsed(blob.Hash, blob.LastUsedUtc);
        File.SetLastWriteTimeUtc(blob.Path, modifiedUtc);

        try
        {
            if (FileLinks.TryCreateHardLink(staging, blob.Path) is false)
            {
                throw new IOException($"'{path}' could not be linked to the store.");
            }

            File.Move(staging, path, overwrite: true);
        }
        catch
        {
            FileSystemHelper.TryDeleteFile(staging, Log);

            throw;
        }

        Changes?.Notify(RootPath);
    }

    /// <summary>
    /// Copies a blob in from another disk's store, hashing it as it goes.
    /// </summary>
    /// <remarks>
    /// Safe for the same reason cross-repo sharing is safe: every store is content-addressed, so a
    /// blob at address <c>H</c> is by construction content that hashes to <c>H</c>, whichever disk
    /// it sits on. The bytes pass through memory anyway, so verifying costs almost nothing - and it
    /// catches an entry that has rotted or been rewritten through a hardlink.
    /// <para>
    /// Reading is not a use: the source entry keeps its place in its store's eviction order. A
    /// caller that copies because it uses the entry touches the source itself.
    /// </para>
    /// </remarks>
    public async Task<long> CopyFromAsync(ContentStore source, string hash, IProgress<long>? bytesWritten, CancellationToken cancellationToken)
    {
        await using var content = source.OpenRead(hash);

        return await IngestAsync(content, hash, bytesWritten, cancellationToken);
    }

    /// <summary>
    /// Re-reads a blob and asks whether it still hashes to the address it is filed under.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one question a content-addressed store can always answer about itself, and the reason
    /// blobs can be left writable: an entry rewritten in place through a hardlink stops matching its
    /// own name, and nothing else in the system can make that happen.
    /// </para>
    /// <para>
    /// It reads the whole file, so <b>it is never run across a store</b> - a sweep over a full one is
    /// tens of gigabytes. <see cref="StoreIntegrityService"/> narrows to the entries that can
    /// actually have been rewritten first, which is normally none of them.
    /// </para>
    /// </remarks>
    public async Task<BlobVerification> VerifyAsync(string hash, CancellationToken cancellationToken)
    {
        var path = GetBlobPath(hash);

        if (File.Exists(path) is false)
        {
            return BlobVerification.Absent;
        }

        try
        {
            return ModContentHasher.Matches(await HashFileAsync(path, cancellationToken), hash)
                ? BlobVerification.Intact
                : BlobVerification.Corrupt;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A blob the game has open exclusively, or a drive pulled mid-read. Unknown, and
            // deliberately not corrupt: the caller's response to corrupt is to delete it.
            Log.LogDebug(exception, "Could not verify the store blob {Hash}.", hash);

            return BlobVerification.Unreadable;
        }
    }

    /// <summary>
    /// Drops one blob by address, whatever its place in the eviction order.
    /// </summary>
    /// <remarks>
    /// For a blob that has failed <see cref="VerifyAsync"/>, where the bytes at that address are
    /// provably not the content the address names. Deleting the store's name is the whole repair:
    /// under hardlinking the mod folder's name for those same bytes survives untouched, so the
    /// user keeps the file the game updated, and the address goes back to being re-downloadable.
    /// </remarks>
    /// <returns>False where the entry was already gone or would not delete.</returns>
    public bool Remove(string hash)
    {
        try
        {
            var path = GetBlobPath(hash);

            if (IsMarked is false || File.Exists(path) is false)
            {
                return false;
            }

            DeleteBlob(path, hash);

            return true;
        }
        catch (Exception exception)
        {
            // Left in place and reported. It fails verification again on the next check, which is
            // the right amount of persistence for something that costs a download to fix.
            Log.LogWarning(exception, "Could not remove the store blob {Hash}.", hash);

            return false;
        }
    }

    /// <summary>
    /// Records that an entry was used, so eviction drops the ones nothing has wanted for longest.
    /// </summary>
    public void Touch(string hash)
    {
        try
        {
            var marker = GetUsedMarkerPath(hash);
            var now = Time.GetUtcNow().UtcDateTime;

            if (File.Exists(marker) is false)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllBytes(marker, []);
            }
            else if (now - File.GetLastWriteTimeUtc(marker) <= _timestampRefreshInterval)
            {
                return;
            }

            File.SetLastWriteTimeUtc(marker, now);
        }
        catch (Exception exception)
        {
            // Losing a touch costs an entry its place in the eviction order and nothing else.
            Log.LogDebug(exception, "Could not touch the store blob {Hash}.", hash);
        }
    }

    /// <summary>Writes down an entry's place in the eviction order, where its own file can't carry it.</summary>
    public void SetLastUsed(string hash, DateTime lastUsedUtc)
    {
        try
        {
            var marker = GetUsedMarkerPath(hash);

            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);

            if (File.Exists(marker) is false)
            {
                File.WriteAllBytes(marker, []);
            }

            File.SetLastWriteTimeUtc(marker, lastUsedUtc);
        }
        catch (Exception exception)
        {
            Log.LogDebug(exception, "Could not carry over when the store blob {Hash} was last used.", hash);
        }
    }

    /// <summary>
    /// Re-reads every blob in the store and drops the ones that no longer hash to their own address.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The exhaustive form of <see cref="VerifyAsync"/>, and <b>the only thing here that catches a
    /// blob nothing was watching</b>. The drift-driven check in <see cref="StoreIntegrityService"/>
    /// only ever looks at files a mod folder reported changed, so a blob damaged by a failing disk or
    /// rewritten by some tool that never touched a mod folder is invisible to it. This looks at all
    /// of them.
    /// </para>
    /// <para>
    /// It costs a full read of the store - tens of gigabytes on a large one - which is why nothing
    /// calls it on a schedule and why it takes a <paramref name="cancellationToken"/> that is
    /// expected to be used. It is a button somebody presses.
    /// </para>
    /// <para>
    /// A corrupt entry is deleted: the bytes at that address are provably not what the address names,
    /// so the entry is worse than useless - every repo on the volume would be served it - and what it
    /// should have held is registered in a repo and downloads again. <b>What this cannot repair is a mod folder</b>: where the entry was
    /// hardlinked, the folder's name for those same bytes is still there and still wrong, and only
    /// re-applying that profile fixes it.
    /// </para>
    /// </remarks>
    public async Task<ContentStoreVerificationResult> VerifyAllAsync(
        IProgress<ContentStoreVerificationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var entries = Enumerate(null, cancellationToken);
        var total = entries.Sum(x => x.Length);

        var corrupt = new List<string>();
        var removed = 0;
        var unreadable = 0;
        var done = 0;
        long read = 0;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (await VerifyEntryAsync(entry, cancellationToken))
            {
                case BlobVerification.Corrupt:
                    Log.LogWarning("The store blob {Hash} no longer matches its address. Removing it.", entry.Hash);

                    corrupt.Add(entry.Hash);

                    if (Remove(entry.Hash))
                    {
                        removed++;
                    }

                    break;

                // Absent counts here too: something deleted it between the listing and the read,
                // which is not damage and not worth reporting as any kind of failure.
                case BlobVerification.Unreadable:
                    unreadable++;
                    break;
            }

            done++;
            read += entry.Length;

            progress?.Report(new ContentStoreVerificationProgress(done, entries.Count, read, total));
        }

        return new ContentStoreVerificationResult(done, read, corrupt, removed, unreadable);
    }

    /// <summary>
    /// Every blob in the store, with whether deleting it would free its bytes.
    /// </summary>
    /// <remarks>
    /// One walk of the blob tree, reading link counts for several prefix folders at once: on a store of
    /// thousands of files the link counts are most of the cost. Sorted by hash afterwards, so the result
    /// never depends on which folder finished first.
    /// </remarks>
    public IReadOnlyList<ContentStoreEntry> Enumerate(
        IProgress<ContentStoreScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var blobs = Path.Combine(RootPath, _blobsDirectory);

        if (IsMarked is false || Directory.Exists(blobs) is false)
        {
            return [];
        }

        var used = Directory.Exists(UsedPath)
            ? new DirectoryInfo(UsedPath).EnumerateFiles().ToDictionary(x => x.Name, x => x.LastWriteTimeUtc, StringComparer.OrdinalIgnoreCase)
            : [];

        var folders = new DirectoryInfo(blobs).GetDirectories();
        var found = new List<ContentStoreEntry>[folders.Length];
        var done = 0;

        progress?.Report(new ContentStoreScanProgress(0, folders.Length));

        Parallel.For(
            0,
            folders.Length,
            new ParallelOptions() { MaxDegreeOfParallelism = _scanParallelism, CancellationToken = cancellationToken },
            index =>
            {
                found[index] = [.. folders[index]
                    .EnumerateFiles("*", SearchOption.AllDirectories)
                    .Select(x => new ContentStoreEntry(
                        x.Name,
                        x.FullName,
                        x.Length,
                        used.TryGetValue(x.Name, out var lastUsed) ? lastUsed : x.LastWriteTimeUtc,
                        IsUniquelyHeld(x.FullName)))];

                progress?.Report(new ContentStoreScanProgress(Interlocked.Increment(ref done), folders.Length));
            });

        return [.. found.SelectMany(x => x).OrderBy(x => x.Hash, StringComparer.Ordinal)];
    }

    /// <summary>Every blob, plus what the store holds beside them.</summary>
    public ContentStoreScan Scan(IProgress<ContentStoreScanProgress>? progress, CancellationToken cancellationToken)
    {
        // A folder that is not a store holds nothing of the store's, whatever is in it.
        if (IsMarked is false)
        {
            return ContentStoreScan.Empty;
        }

        return new ContentStoreScan(
            Enumerate(progress, cancellationToken),
            MeasureDirectory(Path.Combine(RootPath, _temporaryDirectory)),
            MeasureQuarantine());
    }

    /// <summary>
    /// Deletes the given blobs and the temporary files a failed write left behind.
    /// </summary>
    /// <remarks>
    /// Each blob's link count is read again right before it goes: one that a mod folder now shares is
    /// skipped, since deleting the store's name would free nothing. A blob that will not delete, such as
    /// one open in the game, is counted and skipped.
    /// </remarks>
    /// <param name="finished">Called after each blob, whether or not it was deleted.</param>
    public ContentStoreFreeResult Free(
        IReadOnlyCollection<ContentStoreEntry> entries,
        Action? finished,
        CancellationToken cancellationToken)
    {
        if (IsMarked is false)
        {
            return new ContentStoreFreeResult(0, 0, 0);
        }

        var count = 0;
        var failed = 0;
        long freed = 0;

        foreach (var entry in entries.OrderBy(x => x.Hash, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsUniquelyHeld(entry.Path) is false)
            {
                finished?.Invoke();

                continue;
            }

            try
            {
                DeleteBlob(entry.Path, entry.Hash);

                count++;
                freed += entry.Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.LogWarning(exception, "Could not delete the store blob {File}.", entry.Path);

                failed++;
            }

            finished?.Invoke();
        }

        freed += DeleteDirectory(Path.Combine(RootPath, _temporaryDirectory));

        return new ContentStoreFreeResult(count, freed, failed);
    }

    public long MeasureQuarantine() => MeasureDirectory(QuarantinePath);

    /// <summary>Where rescued files pile up, whether or not it exists yet.</summary>
    public string QuarantinePath => Path.Combine(RootPath, _quarantineDirectory);

    /// <summary>
    /// Drops least-recently-used entries until the store is back inside its size limit.
    /// </summary>
    /// <param name="pinned">
    /// Hashes a mod folder this store serves is running. Evicting one would not break the folder, but
    /// would guarantee a re-download on the next apply.
    /// </param>
    public ContentStoreEvictionResult Evict(IReadOnlySet<string> pinned, CancellationToken cancellationToken)
    {
        var plan = EvictionPlan.Compute(Enumerate(null, cancellationToken), pinned, MaxSizeBytes);
        var remaining = plan.OwnBytes;
        var evicted = 0;
        long reclaimed = 0;

        foreach (var entry in plan.Evict)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                DeleteBlob(entry.Path, entry.Hash);

                remaining -= entry.Length;
                reclaimed += entry.Length;
                evicted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Something else is reading it. The next sweep tries again.
                Log.LogDebug(exception, "Could not evict the store blob {File}.", entry.Path);
            }
        }

        return new ContentStoreEvictionResult(evicted, reclaimed, remaining);
    }

    /// <summary>
    /// Where a file goes when it cannot be recycled - a drive with the Recycle Bin turned off, or a
    /// network path. Timestamped per sync run, so one run's rescued files stay together.
    /// </summary>
    public string GetQuarantineDirectory(DateTimeOffset runStartedAt)
    {
        EnsureMarked();

        return Path.Combine(RootPath, _quarantineDirectory, runStartedAt.ToUnixTimeMilliseconds().ToString());
    }

    /// <summary>
    /// Deletes what interrupted writes left in the temporary folder. Only under the store's
    /// exclusive lease, when no fetch can be writing there; the hardlink probe, which runs without
    /// the lease, is left alone.
    /// </summary>
    public void DeleteTemporaryFiles()
    {
        var temporary = Path.Combine(RootPath, _temporaryDirectory);

        if (IsMarked is false || Directory.Exists(temporary) is false)
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(temporary).Where(x => x.Contains(_linkProbeExtension, StringComparison.OrdinalIgnoreCase) is false))
        {
            FileSystemHelper.TryDeleteFile(file, Log);
        }
    }

    /// <summary>
    /// Removes the store's own folders and its marker, and then the folder itself where nothing else is
    /// left in it. Anything else somebody put in the folder stays.
    /// </summary>
    public void RemoveOwnFiles()
    {
        if (IsMarked is false)
        {
            return;
        }

        foreach (var directory in new[] { _blobsDirectory, _temporaryDirectory, _usedDirectory, _quarantineDirectory })
        {
            FileSystemHelper.TryDeleteDirectory(Path.Combine(RootPath, directory), Log);
        }

        FileSystemHelper.TryDeleteFile(Path.Combine(RootPath, _markerFile), Log);

        if (Directory.Exists(RootPath) && Directory.EnumerateFileSystemEntries(RootPath).Any() is false)
        {
            FileSystemHelper.TryDeleteDirectory(RootPath, Log);
        }
    }

    /// <summary>A path in the store's temporary folder for probing whether it can be hardlinked into.</summary>
    public string CreateLinkProbePath() => CreateTemporaryPath(_linkProbeExtension);


    /// <summary>The SHA-256 of a file on disk, in the encoding the repo records.</summary>
    /// <param name="bytesRead">How much of the file has been read so far, for a hash that takes long enough to watch.</param>
    public static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken, IProgress<long>? bytesRead = null)
    {
        await using var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileSystemHelper.StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        return await ModContentHasher.ComputeAsync(content, bytesRead, cancellationToken);
    }


    /// <summary>
    /// One entry of a full pass, tolerating a name that is not an address at all.
    /// </summary>
    /// <remarks>
    /// Only a walk of the directory can turn up such a name - every other route in is keyed by a
    /// hash the caller supplied. It is reported as unreadable and left alone: something put it there,
    /// this is not the code that knows what, and a verification pass is not the place to start
    /// deleting files it does not understand.
    /// </remarks>
    private async Task<BlobVerification> VerifyEntryAsync(ContentStoreEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            return await VerifyAsync(entry.Hash, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            Log.LogDebug(exception, "The store holds {File}, which is not a content address.", entry.Path);

            return BlobVerification.Unreadable;
        }
    }

    /// <summary>
    /// Moves a verified temporary file to its address. An entry that appeared meanwhile is left
    /// alone rather than overwritten: the content is the same by construction, and replacing the
    /// file would break every hardlink already pointing at it.
    /// </summary>
    private string UsedPath => Path.Combine(RootPath, _usedDirectory);

    private string GetUsedMarkerPath(string hash) => Path.Combine(UsedPath, Normalize(hash));

    private void DeleteBlob(string path, string hash)
    {
        File.Delete(path);
        FileSystemHelper.TryDeleteFile(GetUsedMarkerPath(hash), Log);
        Changes?.Notify(RootPath);
    }

    // Null (unreadable) counts as shared: a file that cannot be inspected is not one to delete on a guess.
    private static bool IsUniquelyHeld(string path) => FileLinks.TryGetLinkCount(path) is int links && links <= 1;

    private void Place(string temporaryPath, string hash)
    {
        var blobPath = GetBlobPath(hash);

        Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);

        if (File.Exists(blobPath))
        {
            return;
        }

        try
        {
            File.Move(temporaryPath, blobPath);
            Changes?.Notify(RootPath);
        }
        catch (IOException exception) when (File.Exists(blobPath))
        {
            // Lost the race with another sync writing the same address.
            Log.LogDebug(exception, "Another writer got to the store blob {Hash} first.", hash);
        }
    }

    private async Task<(string Hash, long Length)> WriteAndHashAsync(
        Stream content,
        string temporaryPath,
        IProgress<long>? bytesWritten,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(temporaryPath)!);

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long length = 0;

        await using (var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, FileOptions.Asynchronous))
        {
            while (true)
            {
                var read = await content.ReadAsync(buffer, cancellationToken);

                if (read == 0)
                {
                    break;
                }

                digest.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                length += read;
                bytesWritten?.Report(length);
            }
        }

        return (ModContentHasher.Format(digest.GetHashAndReset()), length);
    }

    /// <summary>Refuses a folder this store may never write to, without writing anything itself.</summary>
    /// <exception cref="UserFriendlyException">The folder holds other things and is not a store.</exception>
    public void EnsureUsable()
    {
        if (CanBeRootAt(RootPath) is false)
        {
            throw new UserFriendlyException(
                "The store folder has other files in it",
                $"'{RootPath}' is not empty and is not a ModsDude store, so nothing was written to it. Choose an empty folder for the store on {VolumeRoot} in Settings.")
            {
                Hint = $"Choose an empty folder for the store on {VolumeRoot} in Settings."
            };
        }
    }

    /// <exception cref="UserFriendlyException">The folder holds other things and is not a store.</exception>
    private void EnsureMarked()
    {
        if (IsMarked)
        {
            return;
        }

        EnsureUsable();

        Directory.CreateDirectory(RootPath);

        try
        {
            using var marker = new StreamWriter(new FileStream(Path.Combine(RootPath, _markerFile), FileMode.CreateNew, FileAccess.Write));

            marker.Write("This folder is a ModsDude mod store. ModsDude adds, replaces and deletes files in it.");
        }
        catch (IOException) when (IsMarked)
        {
            // Another fetch marked it first.
        }
    }

    /// <summary>The bytes under a directory, or zero where there is no such directory.</summary>
    private long MeasureDirectory(string path)
    {
        try
        {
            return Directory.Exists(path)
                ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(x => x.Length)
                : 0;
        }
        catch (Exception exception)
        {
            // A folder that cannot be walked is reported as empty rather than failing the page it
            // was measured for.
            Log.LogDebug(exception, "Could not measure {Directory}.", path);

            return 0;
        }
    }

    /// <returns>The bytes the directory held, whether or not every last file went.</returns>
    private long DeleteDirectory(string path)
    {
        var size = MeasureDirectory(path);

        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception)
        {
            Log.LogDebug(exception, "Could not delete {Directory}.", path);
        }

        return size - MeasureDirectory(path);
    }

    private static string Normalize(string hash)
    {
        if (hash.Length < 3 || hash.Any(x => char.IsAsciiHexDigit(x) is false))
        {
            throw new ArgumentException($"'{hash}' is not a content address.", nameof(hash));
        }

        // Lower-cased here rather than trusted from the caller, so the same content never lands at
        // two addresses because two servers spelled the same hash differently.
        return hash.ToLowerInvariant();
    }
}


/// <param name="IsUniquelyHeld">
/// Whether this store holds the only name for these bytes. False for anything hardlinked into a mod
/// folder, where deleting the store's name reclaims nothing.
/// </param>
public sealed record ContentStoreEntry(string Hash, string Path, long Length, DateTime LastUsedUtc, bool IsUniquelyHeld);

/// <summary>Whether a blob still is what its address says it is.</summary>
public enum BlobVerification
{
    /// <summary>It hashes to its own name. Nothing has written through it.</summary>
    Intact,

    /// <summary>
    /// It does not. The bytes at a verified address are not the content that address names, which
    /// makes the entry worse than useless - every repo on the volume would be served it.
    /// </summary>
    Corrupt,

    /// <summary>The store does not hold that address, so there was nothing to check.</summary>
    Absent,

    /// <summary>
    /// It could not be read - open in the game, or a drive that went away mid-check. Unknown, and
    /// pointedly not <see cref="Corrupt"/>: the response to corrupt is deletion.
    /// </summary>
    Unreadable
}

/// <param name="RemainingBytes">What the store uniquely holds afterwards - the number the limit is about.</param>
public sealed record ContentStoreEvictionResult(int EntriesEvicted, long BytesReclaimed, long RemainingBytes);

/// <param name="Failed">Blobs something else was holding open.</param>
public sealed record ContentStoreFreeResult(int EntriesDeleted, long BytesFreed, int Failed);

/// <param name="Checked">Entries read to the end, so a cancelled pass says how far it got.</param>
/// <param name="Corrupt">
/// The addresses whose bytes no longer hash to them. Addresses and nothing else, because a store
/// does not know what a file <em>is</em> - naming the mods needs the manifests, which is
/// <see cref="ContentStoreMaintenance"/>'s half of the answer.
/// </param>
/// <param name="Removed">
/// How many of those actually went. Lower than <paramref name="Corrupt"/> where something has the
/// file open; the rest are caught by the next pass.
/// </param>
/// <param name="Unreadable">
/// Entries that could not be read, or that vanished mid-pass, or whose name is not a content address
/// at all. Not damage, and pointedly not counted as corrupt.
/// </param>
public sealed record ContentStoreVerificationResult(
    int Checked,
    long BytesRead,
    IReadOnlyList<string> Corrupt,
    int Removed,
    int Unreadable)
{
    public bool FoundProblems => Corrupt.Count > 0;
}

/// <summary>
/// How far a verification pass has got. Both counts and both byte totals, because file counts and
/// bytes disagree wildly across a store where one mod is 4 KB and the next is 400 MB.
/// </summary>
public sealed record ContentStoreVerificationProgress(int Checked, int Total, long BytesRead, long TotalBytes);


/// <summary>
/// Bytes that do not hash to the address they were offered under. Never stored, never installed.
/// </summary>
public sealed class ContentVerificationException(string expected, string actual)
    : Exception($"Content offered as '{expected}' hashes to '{actual}'. It was not stored.")
{
    public string ExpectedHash { get; } = expected;
    public string ActualHash { get; } = actual;
}
