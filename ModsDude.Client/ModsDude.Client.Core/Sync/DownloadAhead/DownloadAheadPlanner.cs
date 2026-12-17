using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Disks;
using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>
/// Works out what to download ahead: the targets, each revision's mods, and which stores have room.
/// </summary>
/// <remarks>
/// <b>A store that didn't fit isn't measured again for a while.</b> Measuring lists the whole store, and
/// the loop asks after every profile poll. The answer is kept for <see cref="_unfitFor"/>, or until what
/// is needed in that store changes.
/// </remarks>
internal sealed class DownloadAheadPlanner(
    IDownloadAheadFacts facts,
    ISyncManifestStore manifestStore,
    IProfileModPinsClient pinsClient,
    IContentStoreProvider storeProvider,
    IStorePins storePins,
    IDiskSpace diskSpace,
    TimeProvider time,
    ILogger logger)
{
    /// <summary>Kept free on top of the apply's own reserve: a background job must never fill a disk.</summary>
    private const long _diskReserveBytes = DiskSpaceGuard.ReserveBytes + 4L * 1024 * 1024 * 1024;

    private static readonly TimeSpan _unfitFor = TimeSpan.FromMinutes(15);

    private readonly DownloadAheadFilesInPlace _filesInPlace = new(logger);
    private readonly Lock _lock = new();
    private readonly Dictionary<DownloadAheadKey, IReadOnlyList<DesiredMod>> _desired = [];
    private readonly Dictionary<string, (long NeededBytes, DateTimeOffset Until)> _unfit = new(StringComparer.OrdinalIgnoreCase);


    public IReadOnlyList<DownloadAheadTarget> FindTargets()
    {
        var targets = DownloadAheadTargets.Compute(
            facts.GetCandidates(),
            facts.GetRequiredRevision,
            facts.GetHeadRevision,
            facts.IsRepoGone,
            manifestStore.TryRead);

        var keys = targets.Select(x => x.Key).ToHashSet();

        lock (_lock)
        {
            foreach (var gone in _desired.Keys.Where(x => keys.Contains(x) is false).ToList())
            {
                _desired.Remove(gone);
            }
        }

        return targets;
    }

    /// <param name="notFound">Blobs the server said it doesn't have, per revision.</param>
    /// <param name="running">Blobs already downloading; their stores were measured when they started.</param>
    /// <returns>The plan, and whether some revision couldn't be read and is worth asking for again.</returns>
    public async Task<(DownloadAheadPlan Plan, bool ReadFailed)> PlanAsync(
        IReadOnlyList<DownloadAheadTarget> targets,
        IReadOnlySet<(DownloadAheadKey, string)> notFound,
        IReadOnlySet<(string, string)> running,
        CancellationToken cancellationToken)
    {
        var needs = new List<DownloadAheadNeed>();
        var readFailed = false;

        foreach (var target in targets)
        {
            if (TryEnsureStoresUsable(target) is false)
            {
                continue;
            }

            if (await TryGetDesiredAsync(target.Key, cancellationToken) is not { } mods)
            {
                readFailed = true;

                continue;
            }

            if (await Task.Run(() => TryFindInPlaceAsync(target, mods, cancellationToken), cancellationToken) is { } inPlace)
            {
                needs.Add(new DownloadAheadNeed(target, mods, inPlace));
            }
        }

        var plan = DownloadAheadPlan.Compute(needs, storeProvider.GetStoreServing, notFound);

        return (await Task.Run(() => DropWhatDoesNotFit(plan, running, cancellationToken), cancellationToken), readFailed);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _desired.Clear();
            _unfit.Clear();
        }
    }


    private bool TryEnsureStoresUsable(DownloadAheadTarget target)
    {
        try
        {
            foreach (var folder in target.Folders)
            {
                storeProvider.GetStoreServing(folder.Path).EnsureUsable();
            }

            return true;
        }
        catch (Exception exception)
        {
            // An unplugged disk or a store folder that isn't one. The apply says so; nothing to do here.
            logger.LogInformation(exception, "Not downloading revision {Revision} of profile {Profile} ahead: a store can't be used.",
                target.Key.Revision, target.Key.ProfileId);

            return false;
        }
    }

    /// <returns>By mod folder, or null where one can't be listed: an apply would refuse it too.</returns>
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>?> TryFindInPlaceAsync(
        DownloadAheadTarget target,
        IReadOnlyList<DesiredMod> mods,
        CancellationToken cancellationToken)
    {
        var inPlace = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var folder in target.Folders)
            {
                var store = storeProvider.GetStoreServing(folder.Path);
                var missing = mods.Where(x => store.Contains(x.ContentHash) is false).ToList();

                inPlace[folder.Path] = await _filesInPlace.FindAsync(folder, missing, cancellationToken);
            }

            return inPlace;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation(exception, "Not downloading revision {Revision} of profile {Profile} ahead: a mod folder can't be read.",
                target.Key.Revision, target.Key.ProfileId);

            return null;
        }
    }

    /// <summary>The revision's mods, read once: a revision never changes.</summary>
    private async Task<IReadOnlyList<DesiredMod>?> TryGetDesiredAsync(DownloadAheadKey key, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_desired.TryGetValue(key, out var known))
            {
                return known;
            }
        }

        try
        {
            var (mods, _) = await ModSyncPlanBuilder.GetDesiredAsync(pinsClient, key.RepoId, key.ProfileId, key.Revision, cancellationToken);

            lock (_lock)
            {
                _desired[key] = mods;
            }

            return mods;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read revision {Revision} of profile {Profile} to download it ahead.", key.Revision, key.ProfileId);

            return null;
        }
    }

    /// <summary>Leaves out every store where the plan's missing blobs don't fit, by the store's limit or the disk.</summary>
    private DownloadAheadPlan DropWhatDoesNotFit(DownloadAheadPlan plan, IReadOnlySet<(string, string)> running, CancellationToken cancellationToken)
    {
        var dropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var store in plan.Items.GroupBy(x => x.Id.Store))
        {
            if (store.All(x => running.Contains(x.Id)))
            {
                continue;
            }

            var reserved = plan.Reserved.GetValueOrDefault(store.Key) ?? new HashSet<string>();

            if (Fits(store.First().Store, reserved, store.Sum(x => x.SizeBytes), cancellationToken) is false)
            {
                dropped.Add(store.Key);
            }
        }

        if (dropped.Count == 0)
        {
            return plan;
        }

        return new DownloadAheadPlan(
            [.. plan.Items.Where(x => dropped.Contains(x.Id.Store) is false)],
            plan.Reserved.Where(x => dropped.Contains(x.Key) is false).ToDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private bool Fits(ContentStore store, IReadOnlySet<string> reserved, long neededBytes, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();

        lock (_lock)
        {
            if (_unfit.TryGetValue(store.RootPath, out var unfit) && unfit.NeededBytes == neededBytes && unfit.Until > now)
            {
                return false;
            }
        }

        if (MeasureFits(store, reserved, neededBytes, cancellationToken))
        {
            return true;
        }

        lock (_lock)
        {
            _unfit[store.RootPath] = (neededBytes, now + _unfitFor);
        }

        return false;
    }

    private bool MeasureFits(ContentStore store, IReadOnlySet<string> reserved, long neededBytes, CancellationToken cancellationToken)
    {
        if (diskSpace.GetAvailableBytes(store.VolumeRoot) is long available && available - neededBytes < _diskReserveBytes)
        {
            logger.LogInformation("Not downloading ahead into {Store}: {Needed} bytes would leave too little free on the disk.",
                store.RootPath, neededBytes);

            return false;
        }

        var pinned = new HashSet<string>(storePins.GetPinned(store), StringComparer.OrdinalIgnoreCase);
        pinned.UnionWith(reserved);

        if (DownloadAheadPlan.Fits(store.Enumerate(null, cancellationToken), pinned, store.MaxSizeBytes, neededBytes) is false)
        {
            logger.LogInformation("Not downloading ahead into {Store}: {Needed} bytes don't fit inside its size limit.",
                store.RootPath, neededBytes);

            return false;
        }

        return true;
    }
}
