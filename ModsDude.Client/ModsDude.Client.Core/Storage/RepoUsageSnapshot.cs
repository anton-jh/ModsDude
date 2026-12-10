using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Storage;

public sealed record StoreProfile(string Name, bool IsArchived);

/// <summary>What one repo registers and what its profiles pin, read for attributing store blobs.</summary>
public sealed record RepoUsageSnapshot(
    Guid RepoId,
    string RepoName,
    IReadOnlyList<ModDto> Versions,
    IReadOnlyList<ModVersionUsage> Usage,
    IReadOnlyDictionary<Guid, StoreProfile> Profiles);
