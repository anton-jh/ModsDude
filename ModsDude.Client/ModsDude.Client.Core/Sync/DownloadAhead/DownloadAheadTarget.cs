using ModsDude.Client.Core.GameAdapters;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>One profile revision to download ahead.</summary>
public readonly record struct DownloadAheadKey(Guid RepoId, Guid ProfileId, int Revision);


/// <summary>A mod folder behind a followed profile's head, and what it was last applied from.</summary>
public sealed record DownloadAheadFolder(string Path, SyncManifest Applied);


/// <summary>A followed profile's new head revision, and the mod folders of the game still behind it.</summary>
/// <param name="Folders">Sorted by path. Their serving stores are what gets filled.</param>
public sealed record DownloadAheadTarget(GameIdentity Game, DownloadAheadKey Key, IReadOnlyList<DownloadAheadFolder> Folders);
