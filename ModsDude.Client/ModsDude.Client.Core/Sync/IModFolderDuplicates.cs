namespace ModsDude.Client.Core.Sync;

/// <summary>A mod-folder file and a store blob holding the same bytes as two separate files.</summary>
public sealed record ModFolderDuplicate(ContentStoreEntry Blob, GameModFolder Folder, string FilePath);


/// <param name="Failed">Files in use, or no longer holding what was recorded.</param>
/// <param name="Refusals">Why whole folders were left alone, for a sentence each.</param>
public sealed record DuplicateLinkResult(int Linked, long BytesFreed, int Failed, IReadOnlyList<string> Refusals);


/// <summary>
/// Mods on disk twice: once in a mod folder and once in the store serving it. An apply keeps a file that
/// already matches, so one that was never installed from the store stays a file of its own.
/// </summary>
public interface IModFolderDuplicates
{
    /// <summary>
    /// The duplicates that a hardlink could replace, sorted by folder and file name. At most one per
    /// blob. Opens no file to read it.
    /// </summary>
    IReadOnlyList<ModFolderDuplicate> Find(ContentStore store, IReadOnlyList<ContentStoreEntry> entries);

    /// <summary>
    /// Replaces each mod-folder copy with a hardlink to its blob. The caller holds the store's exclusive
    /// lease. A folder that is busy, or whose game is running, is left alone and named.
    /// </summary>
    /// <param name="finished">Called after each file, whether or not it was linked. From several threads.</param>
    Task<DuplicateLinkResult> LinkAsync(
        ContentStore store,
        IReadOnlyList<ModFolderDuplicate> duplicates,
        Action finished,
        CancellationToken cancellationToken);
}
