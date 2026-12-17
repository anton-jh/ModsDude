using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>
/// What to download ahead: for each game here following a profile at its head, the head revision,
/// where a mod folder was last applied from an older revision of the same profile.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only a moved head.</b> A pinned game (a savegame held in compatibility mode, or following a friend
/// who has one) is on a revision that never moves, and the check-out that pinned it fetched its mods.
/// A folder never applied, or applied from another profile, is left to the apply: nothing says the user
/// means to go there.
/// </para>
/// <para>
/// Pure: the same facts give the same targets in the same order.
/// </para>
/// </remarks>
public static class DownloadAheadTargets
{
    /// <param name="requiredRevision">The revision a game is pinned to for a profile, or null on head.</param>
    /// <param name="headRevision">The profile's head as this client last heard, or null where unknown.</param>
    /// <param name="isRepoGone">Whether the repo is gone or no longer reachable for this user.</param>
    /// <param name="manifest">What a mod folder was last applied from, or null where nothing was.</param>
    public static IReadOnlyList<DownloadAheadTarget> Compute(
        IReadOnlyList<DriftCandidate> candidates,
        Func<GameIdentity, Guid, int?> requiredRevision,
        Func<ActiveProfile, int?> headRevision,
        Func<Guid, bool> isRepoGone,
        Func<ModTargetRef, SyncManifest?> manifest)
    {
        var targets = new List<DownloadAheadTarget>();

        foreach (var candidate in candidates)
        {
            if (candidate.ActiveProfile is not ActiveProfile active
                || isRepoGone(active.RepoId)
                || requiredRevision(candidate.Identity, active.ProfileId) is not null
                || headRevision(active) is not int head)
            {
                continue;
            }

            var behind = candidate.Targets
                .Select(x => (x.ModFolder, Applied: manifest(x.Target)))
                .Where(x => x.Applied is { ProfileRevision: int revision }
                    && x.Applied.RepoId == active.RepoId
                    && x.Applied.ProfileId == active.ProfileId
                    && revision != head)
                .Select(x => new DownloadAheadFolder(x.ModFolder, x.Applied!))
                .DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (behind.Count > 0)
            {
                targets.Add(new DownloadAheadTarget(candidate.Identity, new DownloadAheadKey(active.RepoId, active.ProfileId, head), behind));
            }
        }

        return [.. targets.OrderBy(x => x.Game.ToString(), StringComparer.Ordinal)];
    }
}
