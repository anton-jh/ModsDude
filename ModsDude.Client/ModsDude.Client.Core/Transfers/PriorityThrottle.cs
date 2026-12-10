namespace ModsDude.Client.Core.Transfers;

/// <summary>
/// The download limit, plus the background limit while <see cref="TransferPriority.IsBackground"/>.
/// </summary>
/// <remarks>
/// <b>The background connection is taken first.</b> A download waiting for the background limit then
/// holds none of the download limit's connections, so it can't hold up a download somebody is waiting
/// for.
/// </remarks>
internal sealed class PriorityThrottle(TransferRateLimiter download, TransferRateLimiter background, TransferPriority priority)
    : ITransferThrottle
{
    public async ValueTask ConsumeAsync(int bytes, CancellationToken cancellationToken)
    {
        if (priority.IsBackground)
        {
            await background.ConsumeAsync(bytes, cancellationToken);
        }

        await download.ConsumeAsync(bytes, cancellationToken);
    }

    public async ValueTask<IDisposable> AcquireConnectionAsync(CancellationToken cancellationToken)
    {
        var backgroundConnection = priority.IsBackground
            ? await background.AcquireConnectionAsync(cancellationToken)
            : null;

        try
        {
            var downloadConnection = await download.AcquireConnectionAsync(cancellationToken);

            return backgroundConnection is null
                ? downloadConnection
                : new BothConnections(backgroundConnection, downloadConnection);
        }
        catch
        {
            backgroundConnection?.Dispose();
            throw;
        }
    }


    private sealed class BothConnections(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            second.Dispose();
            first.Dispose();
        }
    }
}
