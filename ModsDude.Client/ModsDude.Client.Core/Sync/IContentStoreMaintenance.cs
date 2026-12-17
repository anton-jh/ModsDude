namespace ModsDude.Client.Core.Sync;

/// <summary>What freeing space gave back: blobs deleted, and mod-folder copies replaced with links.</summary>
public sealed record StoreFreeResult(ContentStoreFreeResult Deleted, DuplicateLinkResult Linked)
{
    public long BytesFreed => Deleted.BytesFreed + Linked.BytesFreed;

    public int Failed => Deleted.Failed + Linked.Failed;
}

public sealed record StoreFreeProgress(int Files, int TotalFiles);


public interface IContentStoreMaintenance
{
    /// <summary>
    /// Every store on this machine: the ones serving a mod folder now, under defaults or settings, and
    /// the ones settings still name.
    /// </summary>
    IReadOnlyList<ContentStore> GetStores();

    /// <summary>
    /// Trims every store back inside its size limit. Runs unasked, on startup, after an import and after
    /// settings are saved, to cover what the sweep after each apply misses.
    /// </summary>
    /// <remarks>
    /// Skips a busy store rather than waiting: the next trigger sweeps it. Pins come from
    /// <see cref="IStorePins"/>, so this works offline.
    /// </remarks>
    /// <returns>How many bytes were freed, across every store.</returns>
    Task<long> SweepAllAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the blobs <paramref name="select"/> picks from a fresh listing taken under the store's
    /// exclusive lease, then the store's temporary files, and replaces mod-folder copies of the blobs that
    /// stay with links (<see cref="IModFolderDuplicates"/>).
    /// </summary>
    /// <remarks>
    /// The selection runs inside the lease, so no apply can link or fetch a blob between the listing and
    /// the deletes. Waits for the lease, since someone asked; <paramref name="onWaiting"/> says so.
    /// </remarks>
    Task<StoreFreeResult> FreeAsync(
        ContentStore store,
        Func<IReadOnlyList<ContentStoreEntry>, IReadOnlyCollection<ContentStoreEntry>> select,
        IProgress<StoreFreeProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null);

    /// <summary>
    /// Sends the store's quarantine folder, files nothing else has a copy of, to the Recycle Bin.
    /// </summary>
    /// <returns>
    /// The bytes it held, or null where the Recycle Bin would not take it; the folder is then left as it was.
    /// </returns>
    Task<long?> RecycleQuarantineAsync(
        ContentStore store,
        CancellationToken cancellationToken,
        Action? onWaiting = null);

    /// <summary>
    /// Reads every blob in a store, drops the ones that no longer match their address, and says which
    /// mod folders are still running them.
    /// </summary>
    /// <remarks>
    /// Removing a bad blob does not repair a mod folder it was linked into; only re-applying its profile
    /// does, so the report names those folders. Answered from the manifests, so it works offline.
    /// </remarks>
    Task<StoreVerificationReport> VerifyAsync(
        ContentStore store,
        IProgress<ContentStoreVerificationProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null);

    /// <summary>
    /// Moves the store to <paramref name="destination"/>, calling <paramref name="commit"/> to write the
    /// new folder down once everything is there and before the old folder is removed.
    /// </summary>
    /// <exception cref="Exceptions.UserFriendlyException">The destination holds other files, or lies inside the store.</exception>
    Task MoveAsync(
        ContentStore store,
        string destination,
        Action commit,
        IProgress<ContentStoreMoveProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null);
}
