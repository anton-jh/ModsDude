using ModsDude.Client.Core.Connectivity;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Repos;
using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Storage;

public sealed class StoreUsageService(
    IContentStoreMaintenance maintenance,
    IStorePins storePins,
    IModFolderDuplicates duplicates,
    IRepoStore repoStore,
    IProfileStore profileStore,
    IModStore modStore,
    IModsClient modsClient,
    IServerConnection serverConnection)
    : IStoreUsageService
{
    public async Task<StoreUsageReport> MeasureAsync(
        ContentStore store,
        IProgress<ContentStoreScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var local = Task.Run(
            () =>
            {
                var scan = store.Scan(progress, cancellationToken);

                return (Scan: scan, Applied: storePins.GetServedManifests(store), Duplicates: duplicates.Find(store, scan.Entries));
            },
            cancellationToken);
        var repos = serverConnection.IsOnline ? ReadReposAsync(cancellationToken) : Task.FromResult<IReadOnlyList<RepoUsageSnapshot>?>(null);

        await Task.WhenAll(local, repos);

        var (scan, applied, copies) = await local;

        return StoreUsageBreakdown.Compute(scan, store.MaxSizeBytes, applied, copies, storePins.GetReserved(store), await repos);
    }

    public async Task<StoreFreeResult> FreeUnusedAsync(
        ContentStore store,
        IProgress<StoreFreeProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null)
    {
        if (serverConnection.IsOnline is false)
        {
            throw new UserFriendlyException(
                "Can't free space while offline",
                $"Refused to free unused space in {store.RootPath}: the server is unreachable, so what the repos need is unknown.");
        }

        var repos = await ReadReposAsync(cancellationToken);

        return await maintenance.FreeAsync(
            store,
            entries =>
            {
                var scan = new ContentStoreScan(entries, 0, 0);
                var report = StoreUsageBreakdown.Compute(
                    scan, store.MaxSizeBytes, storePins.GetServedManifests(store), [], storePins.GetReserved(store), repos);

                return [.. report.Unused.Select(x => x.Entry)];
            },
            progress,
            cancellationToken,
            onWaiting);
    }


    private async Task<IReadOnlyList<RepoUsageSnapshot>?> ReadReposAsync(CancellationToken cancellationToken)
    {
        if (repoStore.HasLoaded is false)
        {
            await repoStore.RefreshRepos(cancellationToken);
        }

        var repos = repoStore.Repos.Select(x => (x.Id, x.Name))
            .Concat(repoStore.UnsupportedRepos.Select(x => (x.Id, x.Name)))
            .DistinctBy(x => x.Id)
            .ToList();

        return await Task.WhenAll(repos.Select(x => ReadRepoAsync(x.Id, x.Name, cancellationToken)));
    }

    private async Task<RepoUsageSnapshot> ReadRepoAsync(Guid repoId, string repoName, CancellationToken cancellationToken)
    {
        var versions = modStore.GetAsync(repoId, cancellationToken);
        var usage = ModUsageListing.ReadAllAsync(modsClient, repoId, cancellationToken);
        var live = profileStore.EnsureLoadedAsync(repoId, cancellationToken);
        var archived = profileStore.EnsureArchivedLoadedAsync(repoId, cancellationToken);

        await Task.WhenAll(versions, usage, live, archived);

        var profiles = new Dictionary<Guid, StoreProfile>();

        foreach (var profile in profileStore.Live(repoId).ToList())
        {
            profiles[profile.Id] = new StoreProfile(profile.Name, IsArchived: false);
        }

        foreach (var profile in profileStore.Archived(repoId))
        {
            profiles.TryAdd(profile.Id, new StoreProfile(profile.Name, IsArchived: true));
        }

        return new RepoUsageSnapshot(repoId, repoName, await versions, await usage, profiles);
    }
}
