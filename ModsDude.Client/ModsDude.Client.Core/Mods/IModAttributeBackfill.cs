using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Mods;

/// <summary>
/// Re-reads the attributes of registered versions tagged by an older revision of their adapter's
/// attribute logic, from the files this machine's content stores hold, and sends them to the server.
/// </summary>
/// <remarks>
/// Only content-store files: they are addressed by hash, so the file is the registered version's
/// without hashing it again. A version nobody holds in a store keeps what it has.
/// </remarks>
public interface IModAttributeBackfill
{
    /// <summary>Every version to read again, ordered by repo, mod and version.</summary>
    Task<IReadOnlyList<ModAttributeBackfillItem>> PlanAsync(IReadOnlyList<ModAttributeBackfillRepo> repos, CancellationToken cancellationToken);

    /// <summary>
    /// Reads and sends every item. A version that can't be read, or that the server refuses, is
    /// logged and skipped; a failure to reach the server ends the run.
    /// </summary>
    Task RunAsync(IReadOnlyList<ModAttributeBackfillItem> items, IProgress<ModAttributeBackfillProgress> progress, CancellationToken cancellationToken);
}


/// <param name="ModAdapter">Null where the repo's game has no mods.</param>
public sealed record ModAttributeBackfillRepo(Guid Id, string Name, RepoMembershipLevel MembershipLevel, IBaseModAdapter? ModAdapter);

public sealed record ModAttributeBackfillItem(ModAttributeBackfillRepo Repo, ModDto Version, string FilePath);

public sealed record ModAttributeBackfillProgress(int Completed, int Total, string RepoName);
