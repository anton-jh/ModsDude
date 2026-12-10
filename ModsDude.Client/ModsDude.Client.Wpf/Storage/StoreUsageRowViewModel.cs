using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Storage;

namespace ModsDude.Client.Wpf.Storage;

/// <summary>One bucket of a store's blobs, as a row that opens into its files.</summary>
/// <param name="expanded">The buckets open on this store, kept across measurements.</param>
public sealed class StoreUsageRowViewModel(StoreUsageRow row, ISet<StoreUsageBucket> expanded)
{
    public StoreUsageBucket Bucket => row.Bucket;

    public string Label => LabelOf(Bucket);

    public bool IsExpanded
    {
        get => expanded.Contains(Bucket);
        set
        {
            if (value)
            {
                expanded.Add(Bucket);
            }
            else
            {
                expanded.Remove(Bucket);
            }
        }
    }

    public static string LabelOf(StoreUsageBucket bucket) => bucket switch
    {
        StoreUsageBucket.Applied => "Applied in mod folders",
        StoreUsageBucket.LinkedElsewhere => "Linked elsewhere",
        StoreUsageBucket.LiveProfile => "Live profiles",
        StoreUsageBucket.ArchivedProfile => "Archived profiles only",
        StoreUsageBucket.OlderRevisions => "Older revisions only",
        StoreUsageBucket.Unpinned => "In a repo, not pinned",
        StoreUsageBucket.NotInRepos => "Not in your repos",
        StoreUsageBucket.Unknown => "Unknown while offline",
        _ => bucket.ToString()
    };

    public bool IsUnused => Bucket.IsUnused();

    public string Files => row.Files.ToString("N0");

    public string OwnBytes => row.OwnBytes > 0 ? ByteSize.Describe(row.OwnBytes) : "–";

    public string SharedBytes => row.SharedBytes > 0 ? ByteSize.Describe(row.SharedBytes) : "–";

    public IReadOnlyList<StoreUsageItemViewModel> Items { get; } = [.. row.Items.Select(x => new StoreUsageItemViewModel(x))];
}


public sealed class StoreUsageItemViewModel(StoreUsageItem item)
{
    public string Name => item.ModName ?? item.Entry.Hash[..12];

    public string? Version => item.VersionId;

    public bool HasVersion => item.VersionId is not null;

    public string Size => ByteSize.Describe(item.Entry.Length);

    public bool IsShared => item.IsShared;

    public string NeededBy => item.Claims.Count == 0
        ? "Nothing"
        : string.Join(", ", item.Claims.Select(Describe));


    private static string Describe(StoreUsageClaim claim) => claim.Kind switch
    {
        StoreUsageClaimKind.AppliedFolder => claim.Name ?? "",
        StoreUsageClaimKind.LiveProfile => $"{claim.RepoName} › {claim.Name ?? "Unknown profile"}",
        StoreUsageClaimKind.ArchivedProfile => $"{claim.RepoName} › {claim.Name} (archived)",
        StoreUsageClaimKind.OlderRevisions => $"{claim.RepoName} · older revisions",
        _ => $"{claim.RepoName} · not pinned"
    };
}
