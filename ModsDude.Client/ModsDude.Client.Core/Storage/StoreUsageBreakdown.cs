using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Storage;

/// <summary>
/// Sorts a store's blobs by what still needs them. Pure: the same scan, manifests and repos always give
/// the same report in the same order.
/// </summary>
public static class StoreUsageBreakdown
{
    /// <param name="applied">The manifests of the mod folders this store serves.</param>
    /// <param name="duplicates">The blobs a mod folder holds a separate copy of.</param>
    /// <param name="reserved">What downloading ahead has reserved, which the next sweep keeps too.</param>
    /// <param name="repos">Every repo the user is in, or null offline.</param>
    public static StoreUsageReport Compute(
        ContentStoreScan scan,
        long maxSizeBytes,
        IReadOnlyList<SyncManifest> applied,
        IReadOnlyList<ModFolderDuplicate> duplicates,
        IReadOnlySet<string> reserved,
        IReadOnlyList<RepoUsageSnapshot>? repos)
    {
        var appliedClaims = IndexApplied(applied);
        var repoClaims = repos is null ? null : IndexRepos(repos);

        var items = scan.Entries
            .Select(entry => Classify(entry, appliedClaims.GetValueOrDefault(entry.Hash), repoClaims))
            .ToList();

        var rows = items
            .GroupBy(x => x.Bucket)
            .OrderBy(x => x.Key)
            .Select(x => new StoreUsageRow(x.Key, [.. x
                .OrderByDescending(item => item.Entry.Length)
                .ThenBy(item => item.ModName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Entry.Hash, StringComparer.Ordinal)]))
            .ToList();

        var pinned = new HashSet<string>(appliedClaims.Keys, StringComparer.OrdinalIgnoreCase);
        pinned.UnionWith(reserved);

        return new StoreUsageReport(
            scan,
            maxSizeBytes,
            rows,
            duplicates,
            EvictionPlan.Compute(scan.Entries, pinned, maxSizeBytes),
            repos is not null);
    }


    private static StoreUsageItem Classify(
        ContentStoreEntry entry,
        Named? applied,
        Dictionary<string, Named>? repos)
    {
        var fromRepos = repos?.GetValueOrDefault(entry.Hash);
        var claims = (applied?.Claims ?? []).Concat(fromRepos?.Claims ?? [])
            .Distinct()
            .OrderBy(x => x.Kind)
            .ThenBy(x => x.RepoName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var bucket = applied is not null ? StoreUsageBucket.Applied
            : entry.IsUniquelyHeld is false ? StoreUsageBucket.LinkedElsewhere
            : repos is null ? StoreUsageBucket.Unknown
            : fromRepos is null ? StoreUsageBucket.NotInRepos
            : fromRepos.Claims.Min(x => x.Kind) switch
            {
                StoreUsageClaimKind.LiveProfile => StoreUsageBucket.LiveProfile,
                StoreUsageClaimKind.ArchivedProfile => StoreUsageBucket.ArchivedProfile,
                StoreUsageClaimKind.OlderRevisions => StoreUsageBucket.OlderRevisions,
                _ => StoreUsageBucket.Unpinned
            };

        var name = applied ?? fromRepos;

        return new StoreUsageItem(entry, bucket, name?.ModName, name?.VersionId, claims);
    }

    private static Dictionary<string, Named> IndexApplied(IReadOnlyList<SyncManifest> manifests)
    {
        var index = new Dictionary<string, Named>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifest in manifests.OrderBy(x => x.ModFolder, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var entry in manifest.Entries.OrderBy(x => x.ModId, StringComparer.OrdinalIgnoreCase))
            {
                var named = index.TryGetValue(entry.ContentHash, out var existing)
                    ? existing
                    : index[entry.ContentHash] = new Named(entry.DisplayName ?? entry.ModId, entry.VersionId);

                named.Claims.Add(new StoreUsageClaim(StoreUsageClaimKind.AppliedFolder, null, manifest.ModFolder));
            }
        }

        return index;
    }

    private static Dictionary<string, Named> IndexRepos(IReadOnlyList<RepoUsageSnapshot> repos)
    {
        var index = new Dictionary<string, Named>(StringComparer.OrdinalIgnoreCase);

        foreach (var repo in repos.OrderBy(x => x.RepoName, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.RepoId))
        {
            var usage = new Dictionary<(string ModId, string VersionId), ModVersionUsage>(new VersionKeyComparer());

            foreach (var entry in repo.Usage)
            {
                usage.TryAdd((entry.ModId, entry.VersionId), entry);
            }

            foreach (var version in repo.Versions
                .OrderBy(x => x.ModId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.VersionId, StringComparer.OrdinalIgnoreCase))
            {
                var named = index.TryGetValue(version.ContentHash, out var existing)
                    ? existing
                    : index[version.ContentHash] = new Named(version.DisplayName, version.VersionId);

                named.Claims.AddRange(ClaimsOf(repo, usage.GetValueOrDefault((version.ModId, version.VersionId))));
            }
        }

        return index;
    }

    private static IEnumerable<StoreUsageClaim> ClaimsOf(RepoUsageSnapshot repo, ModVersionUsage? usage)
    {
        // A profile missing from the snapshot counts as live, so its pins are never freed on a guess.
        var heads = (usage?.HeadProfileIds ?? [])
            .Select(id => repo.Profiles.TryGetValue(id, out var profile)
                ? new StoreUsageClaim(
                    profile.IsArchived ? StoreUsageClaimKind.ArchivedProfile : StoreUsageClaimKind.LiveProfile,
                    repo.RepoName,
                    profile.Name)
                : new StoreUsageClaim(StoreUsageClaimKind.LiveProfile, repo.RepoName, null))
            .ToList();

        if (heads.Count > 0)
        {
            return heads;
        }

        return usage is { PastProfileCount: > 0 }
            ? [new StoreUsageClaim(StoreUsageClaimKind.OlderRevisions, repo.RepoName, null)]
            : [new StoreUsageClaim(StoreUsageClaimKind.Registered, repo.RepoName, null)];
    }


    private sealed record Named(string ModName, string VersionId)
    {
        public List<StoreUsageClaim> Claims { get; } = [];
    }

    private sealed class VersionKeyComparer : IEqualityComparer<(string ModId, string VersionId)>
    {
        public bool Equals((string ModId, string VersionId) x, (string ModId, string VersionId) y)
            => StringComparer.OrdinalIgnoreCase.Equals(x.ModId, y.ModId)
                && StringComparer.OrdinalIgnoreCase.Equals(x.VersionId, y.VersionId);

        public int GetHashCode((string ModId, string VersionId) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ModId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.VersionId));
    }
}
