using ModsDude.Client.Core.GameAdapters;

namespace ModsDude.Client.Core.Sync;

/// <summary>
/// What a store must keep through a sweep: what the mod folders it serves run, by their manifests,
/// and what downloading ahead has reserved for the next apply.
/// </summary>
public interface IStorePins
{
    /// <summary>The manifests of the mod folders <paramref name="store"/> serves, sorted by target.</summary>
    IReadOnlyList<SyncManifest> GetServedManifests(ContentStore store);

    /// <summary>Every hash a sweep of <paramref name="store"/> must skip.</summary>
    /// <param name="except">A folder whose manifest is about to be replaced, by the apply asking.</param>
    IReadOnlySet<string> GetPinned(ContentStore store, ModTargetRef? except = null);

    /// <summary>What downloading ahead has reserved in <paramref name="store"/>.</summary>
    IReadOnlySet<string> GetReserved(ContentStore store);

    /// <summary>Replaces every reservation, keyed by store root. In memory only.</summary>
    void Reserve(IReadOnlyDictionary<string, IReadOnlySet<string>> hashesByStoreRoot);
}
