using ModsDude.Client.Core.Helpers;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>One blob to put into one store, for every target that needs it there.</summary>
internal sealed record DownloadAheadItem(ContentStore Store, Guid RepoId, ModFetch Fetch, long SizeBytes, IReadOnlySet<DownloadAheadKey> Keys)
{
    public (string Store, string Hash) Id { get; } =
        (FileSystemHelper.NormalizePathForComparison(Store.RootPath), Fetch.Hash.ToLowerInvariant());
}


/// <summary>A target, the mods its revision pins, and which of them its folders already hold.</summary>
/// <param name="InPlace">By mod folder path: the hashes an apply would find there and keep.</param>
internal sealed record DownloadAheadNeed(
    DownloadAheadTarget Target,
    IReadOnlyList<DesiredMod> Mods,
    IReadOnlyDictionary<string, IReadOnlySet<string>> InPlace);


/// <param name="Items">What an apply would have to download, sorted by store then hash.</param>
/// <param name="Reserved">Every hash the targets need, held, in place or missing, by store root.</param>
internal sealed record DownloadAheadPlan(
    IReadOnlyList<DownloadAheadItem> Items,
    IReadOnlyDictionary<string, IReadOnlySet<string>> Reserved)
{
    public static DownloadAheadPlan Empty { get; } = new([], new Dictionary<string, IReadOnlySet<string>>());

    /// <summary>
    /// Which blobs the targets need in which stores. Pure apart from asking the stores what they hold.
    /// </summary>
    /// <remarks>
    /// A blob the store lacks is still not an item where every folder it would serve holds the file.
    /// </remarks>
    /// <param name="notFound">Blobs the server said it doesn't have, per revision; the apply reports those.</param>
    public static DownloadAheadPlan Compute(
        IReadOnlyList<DownloadAheadNeed> needs,
        Func<string, ContentStore> storeServing,
        IReadOnlySet<(DownloadAheadKey Key, string Hash)> notFound)
    {
        var reserved = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var items = new Dictionary<(string, string), (DownloadAheadItem Item, HashSet<DownloadAheadKey> Keys)>();

        foreach (var (target, mods, inPlace) in needs)
        {
            var served = target.Folders
                .Select(x => (Store: storeServing(x.Path), InPlace: inPlace[x.Path]))
                .GroupBy(x => FileSystemHelper.NormalizePathForComparison(x.Store.RootPath));

            foreach (var folders in served)
            {
                var root = folders.Key;
                var store = folders.First().Store;

                if (reserved.TryGetValue(root, out var hashes) is false)
                {
                    reserved[root] = hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                foreach (var mod in mods.DistinctBy(x => x.ContentHash, StringComparer.OrdinalIgnoreCase))
                {
                    hashes.Add(mod.ContentHash);

                    if (notFound.Contains((target.Key, mod.ContentHash.ToLowerInvariant()))
                        || store.Contains(mod.ContentHash)
                        || folders.All(x => x.InPlace.Contains(mod.ContentHash)))
                    {
                        continue;
                    }

                    var item = new DownloadAheadItem(
                        store,
                        target.Key.RepoId,
                        new ModFetch(mod.ModId, mod.VersionId, mod.ContentHash, mod.DisplayName ?? mod.ModId.Value),
                        mod.SizeBytes,
                        new HashSet<DownloadAheadKey>());

                    if (items.TryGetValue(item.Id, out var existing) is false)
                    {
                        items[item.Id] = existing = (item, []);
                    }

                    existing.Keys.Add(target.Key);
                }
            }
        }

        return new DownloadAheadPlan(
            [.. items.Values
                .Select(x => x.Item with { Keys = x.Keys })
                .OrderBy(x => x.Id.Store, StringComparer.Ordinal)
                .ThenBy(x => x.Id.Hash, StringComparer.Ordinal)],
            reserved.ToDictionary(x => x.Key, x => (IReadOnlySet<string>)x.Value, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether <paramref name="neededBytes"/> more fit inside the store's limit once a sweep drops what
    /// nothing pins.
    /// </summary>
    public static bool Fits(IReadOnlyList<ContentStoreEntry> entries, IReadOnlySet<string> pinned, long maxSizeBytes, long neededBytes)
    {
        var room = maxSizeBytes - neededBytes;

        return room >= 0 && EvictionPlan.Compute(entries, pinned, room).OwnBytesAfter <= room;
    }
}
