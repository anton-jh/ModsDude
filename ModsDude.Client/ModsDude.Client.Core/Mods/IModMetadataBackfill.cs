using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Mods;

/// <summary>
/// Re-reads the metadata (attributes and dependencies) of registered versions read by an older
/// revision of their adapter's metadata logic, from the files this machine's content stores hold, and
/// sends it to the server.
/// </summary>
/// <remarks>
/// Only content-store files: they are addressed by hash, so the file is the registered version's
/// without hashing it again. A version nobody holds in a store keeps what it has.
/// </remarks>
public interface IModMetadataBackfill
{
    /// <summary>Every version to read again, ordered by repo, mod and version.</summary>
    Task<IReadOnlyList<ModMetadataBackfillItem>> PlanAsync(IReadOnlyList<ModMetadataBackfillRepo> repos, CancellationToken cancellationToken);

    /// <summary>
    /// Reads and sends every item. A version that can't be read, or that the server refuses, is
    /// logged and skipped; a failure to reach the server ends the run.
    /// </summary>
    Task RunAsync(IReadOnlyList<ModMetadataBackfillItem> items, IProgress<ModMetadataBackfillProgress> progress, CancellationToken cancellationToken);
}


/// <param name="ModAdapter">Null where the repo's game has no mods.</param>
public sealed record ModMetadataBackfillRepo(Guid Id, string Name, RepoMembershipLevel MembershipLevel, IBaseModAdapter? ModAdapter);

public sealed record ModMetadataBackfillItem(ModMetadataBackfillRepo Repo, ModDto Version, string FilePath);

public sealed record ModMetadataBackfillProgress(int Completed, int Total, string RepoName);
