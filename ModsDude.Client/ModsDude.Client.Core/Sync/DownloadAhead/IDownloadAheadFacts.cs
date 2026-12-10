using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>What downloading ahead reads about the games, profiles and repos here, and when it changes.</summary>
public interface IDownloadAheadFacts
{
    /// <summary>
    /// Raised when anything below may have changed: the profiles were read, a game, a savegame binding
    /// or a mod folder changed. From any thread.
    /// </summary>
    event EventHandler? Changed;

    IReadOnlyList<DriftCandidate> GetCandidates();

    /// <summary>The revision a game is pinned to for a profile, or null on head.</summary>
    int? GetRequiredRevision(GameIdentity game, Guid profileId);

    /// <summary>The profile's head as this client last heard, or null where unknown.</summary>
    int? GetHeadRevision(ActiveProfile profile);

    /// <summary>What the profile is called, or null where it isn't loaded.</summary>
    string? GetProfileName(Guid repoId, Guid profileId);

    bool IsRepoGone(Guid repoId);
}
