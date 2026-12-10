using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Mods;

/// <param name="HeadProfileIds">Profiles, live or archived, whose newest revision pins the version.</param>
public sealed record ModVersionUsage(string ModId, string VersionId, IReadOnlyList<Guid> HeadProfileIds, int PastProfileCount);

public static class ModUsageListing
{
    /// <summary>
    /// Reads a repo's whole usage listing. A version missing from it is unused, which only holds once
    /// every page has been read.
    /// </summary>
    public static async Task<IReadOnlyList<ModVersionUsage>> ReadAllAsync(
        IModsClient modsClient,
        Guid repoId,
        CancellationToken cancellationToken)
    {
        var usage = new List<ModVersionUsage>();
        string? cursor = null;

        do
        {
            var page = await modsClient.GetModUsageV1Async(repoId, cursor, null, cancellationToken);
            var profiles = page.Profiles.ToList();

            usage.AddRange(page.Usage.Select(x => new ModVersionUsage(
                x.ModId,
                x.VersionId,
                [.. x.HeadProfiles.Select(position => profiles[position])],
                x.PastProfileCount)));

            cursor = page.NextCursor;
        }
        while (string.IsNullOrEmpty(cursor) is false);

        return usage;
    }
}
