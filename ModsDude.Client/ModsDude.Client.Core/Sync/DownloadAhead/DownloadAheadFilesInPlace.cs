using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>
/// Which of a revision's files a mod folder already holds. The apply keeps those where they are, so
/// nothing has to be downloaded for them.
/// </summary>
/// <remarks>
/// A file the manifest still describes is not opened. Of the others, such as a mod installed in the
/// game, only one the size of a file still wanted is hashed, and once until it changes. Not
/// thread-safe: the download-ahead loop asks one folder at a time.
/// </remarks>
internal sealed class DownloadAheadFilesInPlace(ILogger logger)
{
    private readonly Dictionary<string, (long Size, DateTime ModifiedUtc, string Hash)> _hashed = new(StringComparer.OrdinalIgnoreCase);


    /// <returns>The hashes of <paramref name="wanted"/> the folder holds.</returns>
    /// <exception cref="IOException">The folder can't be listed.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder can't be listed.</exception>
    public async Task<IReadOnlySet<string>> FindAsync(DownloadAheadFolder folder, IReadOnlyList<DesiredMod> wanted, CancellationToken cancellationToken)
    {
        var missing = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in wanted)
        {
            missing[mod.ContentHash] = mod.SizeBytes;
        }

        var recorded = folder.Applied.Entries
            .Where(x => x.ContentSuspect is false)
            .ToDictionary(x => x.FileName, StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unrecorded = new List<FileInfo>();

        foreach (var file in new DirectoryInfo(folder.Path).EnumerateFiles().OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (recorded.TryGetValue(file.Name, out var entry) is false || entry.Describes(file.Length, file.LastWriteTimeUtc) is false)
            {
                unrecorded.Add(file);
            }
            else if (missing.Remove(entry.ContentHash))
            {
                found.Add(entry.ContentHash);
            }
        }

        // In a shared folder the rest belongs to other programs, and an apply leaves it alone.
        if (folder.Applied.Shared)
        {
            return found;
        }

        foreach (var file in unrecorded)
        {
            if (missing.ContainsValue(file.Length)
                && await TryHashAsync(file, cancellationToken) is string hash
                && missing.Remove(hash))
            {
                found.Add(hash);
            }
        }

        return found;
    }


    private async Task<string?> TryHashAsync(FileInfo file, CancellationToken cancellationToken)
    {
        if (_hashed.TryGetValue(file.FullName, out var known) && known.Size == file.Length && known.ModifiedUtc == file.LastWriteTimeUtc)
        {
            return known.Hash;
        }

        try
        {
            var hash = await ContentStore.HashFileAsync(file.FullName, cancellationToken);

            _hashed[file.FullName] = (file.Length, file.LastWriteTimeUtc, hash);

            return hash;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation(exception, "Could not read {File} to see whether it needs downloading ahead.", file.FullName);

            return null;
        }
    }
}
