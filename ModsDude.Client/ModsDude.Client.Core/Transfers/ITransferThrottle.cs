namespace ModsDude.Client.Core.Transfers;

/// <summary>What a transfer pays into for every byte it moves and every connection it opens.</summary>
public interface ITransferThrottle
{
    /// <summary>Accounts for <paramref name="bytes"/> just moved, and returns once the limit allows more.</summary>
    ValueTask ConsumeAsync(int bytes, CancellationToken cancellationToken);

    /// <summary>Waits for a connection the limit allows. <b>Dispose the result</b> to hand it back.</summary>
    ValueTask<IDisposable> AcquireConnectionAsync(CancellationToken cancellationToken);
}
