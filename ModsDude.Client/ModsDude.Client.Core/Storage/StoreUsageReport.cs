using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Storage;

/// <param name="ModName">From a manifest or a repo; null when nothing names the blob.</param>
/// <param name="IsShared">
/// Another name points at the same bytes, so deleting the store's name frees nothing.
/// </param>
/// <param name="Claims">Every claim, sorted by kind, repo and name.</param>
public sealed record StoreUsageItem(
    ContentStoreEntry Entry,
    StoreUsageBucket Bucket,
    string? ModName,
    string? VersionId,
    IReadOnlyList<StoreUsageClaim> Claims)
{
    public bool IsShared => Entry.IsUniquelyHeld is false;
}

public sealed record StoreUsageRow(StoreUsageBucket Bucket, IReadOnlyList<StoreUsageItem> Items)
{
    public int Files => Items.Count;

    public long OwnBytes => Items.Where(x => x.IsShared is false).Sum(x => x.Entry.Length);

    public long SharedBytes => Items.Where(x => x.IsShared).Sum(x => x.Entry.Length);
}

/// <param name="Rows">One per bucket that holds anything, in bucket order.</param>
/// <param name="Duplicates">Mod-folder copies of blobs, which Free unused space replaces with links.</param>
/// <param name="Eviction">What the next sweep would drop.</param>
/// <param name="IsAttributed">Whether the repos were read; false offline.</param>
public sealed record StoreUsageReport(
    ContentStoreScan Scan,
    long MaxSizeBytes,
    IReadOnlyList<StoreUsageRow> Rows,
    IReadOnlyList<ModFolderDuplicate> Duplicates,
    EvictionPlan Eviction,
    bool IsAttributed)
{
    /// <summary>What Free unused space would delete: the store's own blobs nothing current needs.</summary>
    public IReadOnlyList<StoreUsageItem> Unused => [.. Rows
        .Where(x => x.Bucket.IsUnused())
        .SelectMany(x => x.Items)
        .Where(x => x.IsShared is false)];

    public long UnusedBytes => Unused.Sum(x => x.Entry.Length);

    public long DuplicateBytes => Duplicates.Sum(x => x.Blob.Length);

    /// <summary>What Free unused space gives back, apart from temporary files.</summary>
    public long FreeableBytes => UnusedBytes + DuplicateBytes;
}
