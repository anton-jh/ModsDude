using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Sessions;

namespace ModsDude.Client.Core.Sync;

/// <param name="ModFolder">The folder still holding the bad bytes, whatever the store now says.</param>
/// <param name="ProfileName">What the manifest recorded was applied there, where it recorded one.</param>
/// <param name="Mods">How many of the failed addresses that folder is running.</param>
public sealed record AffectedModFolder(string ModFolder, string? ProfileName, int Mods);

/// <param name="Affected">
/// The mod folders that need re-applying. Empty is the good answer and the usual one - a corrupt
/// blob nothing was running is repaired completely by dropping it.
/// </param>
public sealed record StoreVerificationReport(
    ContentStoreVerificationResult Result,
    IReadOnlyList<AffectedModFolder> Affected);

/// <summary>
/// Everything done to a content store that is not a sync. <see cref="SweepAllAsync"/> runs unasked and
/// skips busy stores; the rest are user actions, which wait for the store's exclusive lease.
/// </summary>
public sealed class ContentStoreMaintenance(
    IContentStoreProvider storeProvider,
    IModFolders modFolders,
    ISyncManifestStore manifestStore,
    IResourceLeases leases,
    IRecycleBin recycleBin,
    IStoreIntegrityService storeIntegrity,
    ISessionWork session,
    ILogger<ContentStoreMaintenance> logger) : IContentStoreMaintenance
{
    public IReadOnlyList<ContentStore> GetStores()
    {
        var serving = modFolders.GetAll()
            .Select(x => x.ModFolder)
            .Select(storeProvider.GetStoreServing);

        return [.. serving
            .Concat(storeProvider.GetAllStores())
            .DistinctBy(x => FileSystemHelper.NormalizePathForComparison(x.RootPath))
            .OrderBy(x => x.VolumeRoot, StringComparer.OrdinalIgnoreCase)];
    }

    // On the thread pool: the work is synchronous (the claim is a try, the evict walks and deletes
    // files), and some callers await this from the UI thread.
    public async Task<long> SweepAllAsync(CancellationToken cancellationToken)
    {
        using var stop = LinkToSession(cancellationToken);

        return await Task.Run(() => SweepAll(stop.Token), stop.Token);
    }

    private long SweepAll(CancellationToken cancellationToken)
    {
        long reclaimed = 0;

        foreach (var store in GetStores())
        {
            cancellationToken.ThrowIfCancellationRequested();

            reclaimed += SweepIfIdle(store, cancellationToken);
        }

        return reclaimed;
    }

    /// <summary>One store, if nothing else is using it. Returns the bytes it gave back.</summary>
    private long SweepIfIdle(ContentStore store, CancellationToken cancellationToken)
    {
        try
        {
            using var lease = leases.TryAcquireExclusive(
                ResourceKeys.Store(store), $"Tidying the store on {store.VolumeRoot}");

            if (lease is null)
            {
                logger.LogDebug("Skipped tidying the store on {Volume}: it is busy.", store.VolumeRoot);

                return 0;
            }

            var result = store.Evict(GetPinnedHashes(store), cancellationToken);

            if (result.EntriesEvicted > 0)
            {
                logger.LogInformation(
                    "Tidied the store on {Volume}: dropped {Entries} files and freed {Bytes} bytes.",
                    store.VolumeRoot, result.EntriesEvicted, result.BytesReclaimed);
            }

            return result.BytesReclaimed;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested is false)
        {
            // A store that could not be tidied is a store that is too big, which is not worth failing
            // whatever triggered this. The next trigger tries again.
            logger.LogWarning(exception, "Could not tidy the store on {Volume}.", store.VolumeRoot);

            return 0;
        }
    }

    public async Task<ContentStoreFreeResult> FreeAsync(
        ContentStore store,
        Func<IReadOnlyList<ContentStoreEntry>, IReadOnlyCollection<ContentStoreEntry>> select,
        IProgress<int>? deleted,
        CancellationToken cancellationToken,
        Action? onWaiting = null)
    {
        using var stop = LinkToSession(cancellationToken);
        using var lease = await Claim(store, "Freeing space in", onWaiting, stop.Token);

        return await Task.Run(
            () => store.Free(select(store.Enumerate(null, stop.Token)), deleted, stop.Token),
            stop.Token);
    }

    public async Task<long?> RecycleQuarantineAsync(
        ContentStore store,
        CancellationToken cancellationToken,
        Action? onWaiting = null)
    {
        using var stop = LinkToSession(cancellationToken);
        using var lease = await Claim(store, "Emptying rescued files from", onWaiting, stop.Token);

        if (store.IsMarked is false || Directory.Exists(store.QuarantinePath) is false)
        {
            return 0;
        }

        var bytes = store.MeasureQuarantine();

        return recycleBin.TryRecycle(store.QuarantinePath) ? bytes : null;
    }

    public async Task<StoreVerificationReport> VerifyAsync(
        ContentStore store,
        IProgress<ContentStoreVerificationProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null)
    {
        // Exclusive because the pass *repairs*: an address that no longer matches its contents is
        // dropped, and dropping it out from under a sync that is linking it into a mod folder is the
        // one way this could make things worse than it found them.
        using var stop = LinkToSession(cancellationToken);
        using var lease = await Claim(store, "Checking", onWaiting, stop.Token);

        var result = await store.VerifyAllAsync(progress, stop.Token);

        // A hardlinked folder still runs the bad bytes, and its manifest still vouches for them.
        storeIntegrity.MarkSuspect(store, new HashSet<string>(result.Corrupt, StringComparer.OrdinalIgnoreCase));

        return new StoreVerificationReport(result, FindAffectedFolders(store, result.Corrupt));
    }

    public async Task MoveAsync(
        ContentStore store,
        string destination,
        Action commit,
        IProgress<ContentStoreMoveProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null)
    {
        // Held until the new folder is written down and the old one is gone, so no sync reads from or
        // writes into either half of a store in motion.
        using var stop = LinkToSession(cancellationToken);
        using var lease = await Claim(store, "Moving", onWaiting, stop.Token);

        await Task.Run(
            () => new ContentStoreMove(store, destination, commit, progress, logger)
                .RunAsync(FileSystemHelper.CanRenameDirectory(store.RootPath, destination), stop.Token),
            stop.Token);
    }

    private CancellationTokenSource LinkToSession(CancellationToken cancellationToken)
        => CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Stopping);

    /// <summary>
    /// Takes the store to itself, for as long as the housekeeping runs.
    /// </summary>
    /// <param name="verb">
    /// What is being done, so a sync that ends up waiting for this can say what it is waiting for.
    /// </param>
    /// <param name="onWaiting">
    /// Called only where the claim could <em>not</em> be had at once, so a caller can say it is
    /// queueing behind an apply.
    /// </param>
    /// <remarks>
    /// <b>Tried first, then awaited</b>, purely so the waiting message is true when it is shown. A
    /// caller that announced the wait unconditionally would tell somebody watching a verification pass
    /// that it is waiting for an apply throughout the six minutes it is actually reading their disk,
    /// which is worse than saying nothing. The gap between the two calls can cost us the claim, which
    /// only means the message appears and the claim is then granted immediately - harmless, and rare.
    /// </remarks>
    private async Task<IResourceLease> Claim(
        ContentStore store,
        string verb,
        Action? onWaiting,
        CancellationToken cancellationToken)
    {
        var key = ResourceKeys.Store(store);
        var holder = $"{verb} the store on {store.VolumeRoot}";

        if (leases.TryAcquireExclusive(key, holder) is IResourceLease immediate)
        {
            return immediate;
        }

        onWaiting?.Invoke();

        return await leases.AcquireExclusiveAsync(key, holder, cancellationToken);
    }

    /// <summary>
    /// Which mod folders this store serves are running one of the bad addresses.
    /// </summary>
    /// <remarks>
    /// Every served game is asked, not only the drifted ones. A folder whose file still matches
    /// its manifest exactly is the <em>worst</em> case here, not the safe one: it means nothing has
    /// noticed, and under hardlinking that file is the blob that just failed.
    /// </remarks>
    private List<AffectedModFolder> FindAffectedFolders(ContentStore store, IReadOnlyList<string> corrupt)
    {
        if (corrupt.Count == 0)
        {
            return [];
        }

        var bad = new HashSet<string>(corrupt, StringComparer.OrdinalIgnoreCase);

        return [.. GetServedManifests(store)
            .Select(x => new AffectedModFolder(x.ModFolder, x.ProfileName, x.Entries.Count(entry => bad.Contains(entry.ContentHash))))
            .Where(x => x.Mods > 0)];
    }

    private IReadOnlySet<string> GetPinnedHashes(ContentStore store)
    {
        return new HashSet<string>(
            GetServedManifests(store).SelectMany(x => x.Entries).Select(x => x.ContentHash),
            StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<SyncManifest> GetServedManifests(ContentStore store)
    {
        var manifests = new List<SyncManifest>();

        foreach (var folder in modFolders.GetAll())
        {
            try
            {
                if (FileSystemHelper.ArePathsEqual(storeProvider.GetStoreServing(folder.ModFolder).RootPath, store.RootPath) is false)
                {
                    continue;
                }

                if (manifestStore.TryRead(folder.Target) is SyncManifest manifest)
                {
                    manifests.Add(manifest);
                }
            }
            catch (Exception exception)
            {
                // A folder that cannot be resolved to a store contributes no pins, which costs a
                // possible re-download rather than a failed sweep.
                logger.LogWarning(exception, "Could not read what target {Target} is running.", folder.Target);
            }
        }

        return manifests;
    }
}
