using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Tests.Sync;

/// <summary>Store maintenance that only sweeps, and sweeps the way it is told.</summary>
internal sealed class FakeContentStoreMaintenance(Func<int, CancellationToken, Task<long>> sweep) : IContentStoreMaintenance
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<long> SweepAllAsync(CancellationToken cancellationToken)
        => sweep(Interlocked.Increment(ref _calls), cancellationToken);

    public IReadOnlyList<ContentStore> GetStores() => throw new NotSupportedException();

    public Task<StoreFreeResult> FreeAsync(
        ContentStore store,
        Func<IReadOnlyList<ContentStoreEntry>, IReadOnlyCollection<ContentStoreEntry>> select,
        IProgress<StoreFreeProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null)
        => throw new NotSupportedException();

    public Task<long?> RecycleQuarantineAsync(ContentStore store, CancellationToken cancellationToken, Action? onWaiting = null)
        => throw new NotSupportedException();

    public Task MoveAsync(ContentStore store, string destination, Action commit, IProgress<ContentStoreMoveProgress>? progress, CancellationToken cancellationToken, Action? onWaiting = null)
        => throw new NotSupportedException();

    public Task<StoreVerificationReport> VerifyAsync(
        ContentStore store,
        IProgress<ContentStoreVerificationProgress>? progress,
        CancellationToken cancellationToken,
        Action? onWaiting = null)
        => throw new NotSupportedException();
}
