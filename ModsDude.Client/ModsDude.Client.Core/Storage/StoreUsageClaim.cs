namespace ModsDude.Client.Core.Storage;

public enum StoreUsageClaimKind
{
    AppliedFolder,
    LiveProfile,
    ArchivedProfile,
    OlderRevisions,
    Registered
}

/// <summary>One thing that needs a blob.</summary>
/// <param name="Name">The profile for profile claims, the folder for applied ones, otherwise null.</param>
/// <param name="RepoName">The repo for repo claims, otherwise null.</param>
public sealed record StoreUsageClaim(StoreUsageClaimKind Kind, string? RepoName, string? Name);
