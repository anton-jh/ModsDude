using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Helpers;

namespace ModsDude.Client.Core.Sync;

/// <inheritdoc cref="IStorePins"/>
/// <remarks>
/// <b>Reservations live in memory only.</b> After a restart, blobs downloaded ahead are still the most
/// recently used in their store, so a sweep drops them last, and downloading ahead reserves them again
/// as soon as it next looks.
/// </remarks>
public sealed class StorePins(
    IModFolders modFolders,
    IContentStoreProvider storeProvider,
    ISyncManifestStore manifestStore,
    ILogger<StorePins> logger) : IStorePins
{
    private readonly Lock _lock = new();
    private Dictionary<string, IReadOnlySet<string>> _reserved = [];


    public IReadOnlyList<SyncManifest> GetServedManifests(ContentStore store) => GetServedManifests(store, except: null);

    public IReadOnlySet<string> GetPinned(ContentStore store, ModTargetRef? except = null)
    {
        var pinned = new HashSet<string>(
            GetServedManifests(store, except).SelectMany(x => x.Entries).Select(x => x.ContentHash),
            StringComparer.OrdinalIgnoreCase);

        pinned.UnionWith(GetReserved(store));

        return pinned;
    }

    public IReadOnlySet<string> GetReserved(ContentStore store)
    {
        lock (_lock)
        {
            return _reserved.GetValueOrDefault(FileSystemHelper.NormalizePathForComparison(store.RootPath))
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Reserve(IReadOnlyDictionary<string, IReadOnlySet<string>> hashesByStoreRoot)
    {
        var reserved = hashesByStoreRoot.ToDictionary(
            x => FileSystemHelper.NormalizePathForComparison(x.Key),
            x => (IReadOnlySet<string>)new HashSet<string>(x.Value, StringComparer.OrdinalIgnoreCase));

        lock (_lock)
        {
            _reserved = reserved;
        }
    }


    private List<SyncManifest> GetServedManifests(ContentStore store, ModTargetRef? except)
    {
        var manifests = new List<SyncManifest>();

        foreach (var folder in modFolders.GetAll())
        {
            if (folder.Target == except)
            {
                continue;
            }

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

        return [.. manifests.OrderBy(x => x.Target.ToString(), StringComparer.Ordinal)];
    }
}
