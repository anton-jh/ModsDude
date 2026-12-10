using ModsDude.Client.Core.Transfers;

namespace ModsDude.Client.Core.Sync;

/// <summary>
/// One fetch per blob per store at a time, however many callers want it. A second caller joins the
/// fetch already running instead of starting another.
/// </summary>
public interface IContentFetchGate
{
    /// <summary>
    /// Runs <paramref name="fetch"/> for this blob, or joins the run already going, and completes
    /// when it does.
    /// </summary>
    /// <param name="background">
    /// Whether this caller is downloading ahead. The run pays into the background limit only while
    /// every caller waiting on it is.
    /// </param>
    /// <param name="progress">Told every byte count the run reports, from when this caller joined.</param>
    /// <param name="cancellationToken">
    /// Stops this caller waiting. The run itself stops only once every caller has stopped waiting.
    /// </param>
    Task RunAsync(
        string storeRoot,
        string hash,
        bool background,
        Func<ContentFetchContext, Task> fetch,
        IProgress<FetchedBytes>? progress,
        CancellationToken cancellationToken);
}


/// <param name="Priority">Moves while the run goes, as callers join and leave.</param>
/// <param name="Progress">Where the run reports, to every caller at once.</param>
/// <param name="CancellationToken">Fires once nobody is waiting any more.</param>
public sealed record ContentFetchContext(
    TransferPriority Priority,
    IProgress<FetchedBytes> Progress,
    CancellationToken CancellationToken);


/// <param name="Total">Zero until the source says how big the blob is.</param>
public readonly record struct FetchedBytes(long Transferred, long Total);
