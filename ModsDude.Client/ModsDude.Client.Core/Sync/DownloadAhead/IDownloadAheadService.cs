using ModsDude.Client.Core.Services;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>
/// Downloads a followed profile's new head revision into the stores in the background, so the apply
/// only links files. Writes nothing but the stores.
/// </summary>
/// <remarks>
/// Runs while it is turned on in settings, the server answers and the connection isn't metered.
/// Reacts to the profile poll, local state, applies and settings on its own.
/// <para>
/// User-scoped: what it has learnt about revisions, failures and held-back downloads came from one
/// account's repos.
/// </para>
/// </remarks>
public interface IDownloadAheadService : IUserScopedState, IDisposable
{
    /// <summary>Raised when <see cref="Progress"/> or <see cref="FailedFiles"/> may have changed. From any thread.</summary>
    event EventHandler? Changed;

    /// <summary>One entry per revision being downloaded, sorted by profile name.</summary>
    IReadOnlyList<DownloadAheadProgress> Progress { get; }

    /// <summary>Files that failed and wait to be tried again. A file the server doesn't have isn't counted.</summary>
    int FailedFiles { get; }

    void Start();

    /// <summary>
    /// Stops downloading this revision ahead until the targets change: a newer revision, or the game
    /// applied or moved elsewhere.
    /// </summary>
    void HoldBack(DownloadAheadKey key);
}


/// <param name="Completed">Files done.</param>
/// <param name="Total">Files done, downloading and queued.</param>
public sealed record DownloadAheadProgress(
    DownloadAheadKey Key,
    string ProfileName,
    int Completed,
    int Total,
    long BytesTransferred,
    long TotalBytes);
