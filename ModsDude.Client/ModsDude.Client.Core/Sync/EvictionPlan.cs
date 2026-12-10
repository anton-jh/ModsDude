namespace ModsDude.Client.Core.Sync;

/// <summary>
/// Which blobs a sweep drops to bring a store back inside its size limit.
/// </summary>
/// <remarks>
/// Only blobs the store alone holds count towards the limit or are dropped: deleting the store's name
/// for a blob a mod folder shares frees nothing. Least recently used go first, by hash on a tie, and
/// pinned ones are skipped.
/// </remarks>
/// <param name="OwnBytes">What the store alone holds before the sweep.</param>
public sealed record EvictionPlan(IReadOnlyList<ContentStoreEntry> Evict, long OwnBytes, long MaxSizeBytes)
{
    public long BytesFreed => Evict.Sum(x => x.Length);

    public long OwnBytesAfter => OwnBytes - BytesFreed;

    public bool IsOverLimit => OwnBytes > MaxSizeBytes;


    public static EvictionPlan Compute(IReadOnlyList<ContentStoreEntry> entries, IReadOnlySet<string> pinned, long maxSizeBytes)
    {
        var own = entries.Where(x => x.IsUniquelyHeld).ToList();
        var total = own.Sum(x => x.Length);
        var evict = new List<ContentStoreEntry>();
        var remaining = total;

        foreach (var entry in own.OrderBy(x => x.LastUsedUtc).ThenBy(x => x.Hash, StringComparer.Ordinal))
        {
            if (remaining <= maxSizeBytes)
            {
                break;
            }

            if (pinned.Contains(entry.Hash))
            {
                continue;
            }

            evict.Add(entry);
            remaining -= entry.Length;
        }

        return new EvictionPlan(evict, total, maxSizeBytes);
    }
}
