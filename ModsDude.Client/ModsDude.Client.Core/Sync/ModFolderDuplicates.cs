using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.GameProcesses;
using ModsDude.Client.Core.Helpers;

namespace ModsDude.Client.Core.Sync;

/// <inheritdoc cref="IModFolderDuplicates"/>
public sealed class ModFolderDuplicates(
    IStorePins storePins,
    IModTargetAdapters adapters,
    IDriftCandidateSource games,
    IGameRunningGuard runningGuard,
    IResourceLeases leases,
    ILogger<ModFolderDuplicates> logger) : IModFolderDuplicates
{
    /// <summary>Disk bound, like hashing a mod folder for an apply.</summary>
    private const int _concurrentFiles = 4;


    public IReadOnlyList<ModFolderDuplicate> Find(ContentStore store, IReadOnlyList<ContentStoreEntry> entries)
    {
        var blobs = entries
            .Where(x => x.IsUniquelyHeld)
            .ToDictionary(x => x.Hash, StringComparer.OrdinalIgnoreCase);
        var found = new List<ModFolderDuplicate>();

        foreach (var manifest in storePins.GetServedManifests(store).Where(x => CanLinkInto(x, store)))
        {
            foreach (var entry in manifest.Entries.Where(x => x.ContentSuspect is false).OrderBy(x => x.FileName, StringComparer.Ordinal))
            {
                var file = new FileInfo(Path.Combine(manifest.ModFolder, entry.FileName));

                // A file with another name besides this one frees nothing by being replaced.
                if (blobs.TryGetValue(entry.ContentHash, out var blob)
                    && file.Exists
                    && entry.Describes(file.Length, file.LastWriteTimeUtc)
                    && FileLinks.TryGetLinkCount(file.FullName) is 1)
                {
                    blobs.Remove(entry.ContentHash);
                    found.Add(new ModFolderDuplicate(blob, new GameModFolder(manifest.Target, manifest.ModFolder), file.FullName));
                }
            }
        }

        return found;
    }

    public async Task<DuplicateLinkResult> LinkAsync(
        ContentStore store,
        IReadOnlyList<ModFolderDuplicate> duplicates,
        Action finished,
        CancellationToken cancellationToken)
    {
        var linked = 0;
        var failed = 0;
        long freed = 0;
        var refusals = new List<string>();

        foreach (var folder in duplicates.GroupBy(x => x.Folder))
        {
            var result = await LinkFolderAsync(store, folder.Key, [.. folder], finished, cancellationToken);

            linked += result.Linked;
            failed += result.Failed;
            freed += result.BytesFreed;
            refusals.AddRange(result.Refusals);
        }

        return new DuplicateLinkResult(linked, freed, failed, [.. refusals.Distinct()]);
    }


    private async Task<DuplicateLinkResult> LinkFolderAsync(
        ContentStore store,
        GameModFolder folder,
        IReadOnlyList<ModFolderDuplicate> duplicates,
        Action finished,
        CancellationToken cancellationToken)
    {
        var gameName = games.GetDriftCandidates().FirstOrDefault(x => x.Identity == folder.Target.Game)?.Name ?? folder.Target.Game.ToString();

        // Tried, never awaited: an apply holding the folder may itself be waiting for this store.
        using var lease = leases.TryAcquireExclusive(ResourceKeys.Target(folder.Target), $"Freeing space in '{gameName}'");

        if (lease is null)
        {
            return new DuplicateLinkResult(0, 0, 0, [$"The mod folder of {gameName} is busy."]);
        }

        var linked = 0;
        var failed = 0;
        long freed = 0;
        string? refusal = null;

        await Parallel.ForEachAsync(
            duplicates,
            new ParallelOptions { MaxDegreeOfParallelism = _concurrentFiles, CancellationToken = cancellationToken },
            async (duplicate, ct) =>
            {
                // The game runs, or started while a file was being read: the rest of the folder stays as it is.
                if (Volatile.Read(ref refusal) is not null)
                {
                    return;
                }

                try
                {
                    runningGuard.EnsureNotRunning(folder.Target.Game, gameName);

                    await store.ReplaceWithLinkAsync(
                        duplicate.FilePath,
                        duplicate.Blob,
                        () => runningGuard.EnsureNotRunning(folder.Target.Game, gameName),
                        ct);

                    Interlocked.Increment(ref linked);
                    Interlocked.Add(ref freed, duplicate.Blob.Length);
                }
                catch (GameRunningException exception)
                {
                    Volatile.Write(ref refusal, exception.UserMessage);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ContentVerificationException)
                {
                    logger.LogWarning(exception, "Could not replace {File} with a link to the store.", duplicate.FilePath);

                    Interlocked.Increment(ref failed);
                }

                finished();
            });

        logger.LogInformation("Linked {Linked} files in {Folder} to the store, freeing {Bytes} bytes.", linked, folder.ModFolder, freed);

        return new DuplicateLinkResult(linked, freed, failed, refusal is null ? [] : [refusal]);
    }

    /// <summary>Whether an apply would hardlink into this folder too, and the manifest is still about it.</summary>
    private bool CanLinkInto(SyncManifest manifest, ContentStore store)
    {
        try
        {
            return adapters.Find(manifest.Target) is { Target: { SupportsHardlinks: true } target }
                && FileSystemHelper.ArePathsEqual(target.Path, manifest.ModFolder)
                && FileSystemHelper.AreOnSameVolume(target.Path, store.RootPath);
        }
        catch (UserFriendlyException exception)
        {
            logger.LogWarning(exception, "Could not build the adapter for {Target} to look for duplicates in its mod folder.", manifest.Target);

            return false;
        }
    }
}
