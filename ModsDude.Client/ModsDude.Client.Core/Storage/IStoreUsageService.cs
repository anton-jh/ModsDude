using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Storage;

public interface IStoreUsageService
{
    /// <summary>
    /// Scans the store and sorts its blobs by what needs them. Offline, only what this machine knows is
    /// attributed.
    /// </summary>
    Task<StoreUsageReport> MeasureAsync(
        ContentStore store,
        IProgress<ContentStoreScanProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the store's own blobs that no live profile or applied mod folder needs, and its temporary
    /// files, and replaces mod-folder copies of the rest with links. The repos are read first, the blobs
    /// listed again under the store's exclusive lease.
    /// </summary>
    /// <exception cref="Exceptions.UserFriendlyException">Offline.</exception>
    Task<StoreFreeResult> FreeUnusedAsync(
        ContentStore store,
        IProgress<StoreFreeProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null);
}
