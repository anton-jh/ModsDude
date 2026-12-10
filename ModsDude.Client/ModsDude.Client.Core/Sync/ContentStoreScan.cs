namespace ModsDude.Client.Core.Sync;

/// <param name="TemporaryBytes">Leftovers of writes that did not finish. Not part of the size limit.</param>
/// <param name="QuarantineBytes">
/// Files sync rescued because the Recycle Bin would not take them. Not part of the size limit, and not
/// downloadable again.
/// </param>
public sealed record ContentStoreScan(
    IReadOnlyList<ContentStoreEntry> Entries,
    long TemporaryBytes,
    long QuarantineBytes)
{
    public static ContentStoreScan Empty { get; } = new([], 0, 0);

    public long TotalBytes => Entries.Sum(x => x.Length);

    /// <summary>What the size limit counts: the blobs only the store holds.</summary>
    public long OwnBytes => Entries.Where(x => x.IsUniquelyHeld).Sum(x => x.Length);

    public long SharedBytes => Entries.Where(x => x.IsUniquelyHeld is false).Sum(x => x.Length);
}

/// <param name="FoldersScanned">Of the store's prefix folders, how many have been read.</param>
public sealed record ContentStoreScanProgress(int FoldersScanned, int TotalFolders);
