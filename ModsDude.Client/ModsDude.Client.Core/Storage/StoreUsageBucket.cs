namespace ModsDude.Client.Core.Storage;

/// <summary>
/// What still needs a blob, strongest first. A blob is in the first bucket that applies.
/// </summary>
public enum StoreUsageBucket
{
    /// <summary>A mod folder this store serves is running it, by its manifest.</summary>
    Applied,

    /// <summary>Shared with a file no manifest accounts for.</summary>
    LinkedElsewhere,

    /// <summary>The head revision of a live profile pins it.</summary>
    LiveProfile,

    /// <summary>Only the head revision of an archived profile pins it.</summary>
    ArchivedProfile,

    /// <summary>Only older revisions pin it.</summary>
    OlderRevisions,

    /// <summary>Registered in a repo, pinned by nothing.</summary>
    Unpinned,

    /// <summary>No repo the user is in has it. It may not be downloadable again.</summary>
    NotInRepos,

    /// <summary>Offline, so what the repos need of it is unknown.</summary>
    Unknown
}

public static class StoreUsageBuckets
{
    /// <summary>The buckets Free unused space empties.</summary>
    public static bool IsUnused(this StoreUsageBucket bucket)
        => bucket is StoreUsageBucket.ArchivedProfile
            or StoreUsageBucket.OlderRevisions
            or StoreUsageBucket.Unpinned
            or StoreUsageBucket.NotInRepos;
}
