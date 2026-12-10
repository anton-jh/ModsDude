using ModsDude.Client.Core.GameAdapters;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>One profile revision to download ahead.</summary>
public readonly record struct DownloadAheadKey(Guid RepoId, Guid ProfileId, int Revision);


/// <summary>A followed profile's new head revision, and the mod folders of the game still behind it.</summary>
/// <param name="ModFolders">Sorted. Their serving stores are what gets filled.</param>
public sealed record DownloadAheadTarget(GameIdentity Game, DownloadAheadKey Key, IReadOnlyList<string> ModFolders);
