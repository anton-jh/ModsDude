using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Transfers;

namespace ModsDude.Client.Core.Sync;

/// <inheritdoc cref="IContentFetchGate"/>
/// <remarks>
/// <para>
/// <b>The run belongs to nobody in particular.</b> It has its own cancellation, fired when the last
/// caller stops waiting, so an apply that joins a download ahead keeps it going when the download
/// ahead is cancelled, and the other way round.
/// </para>
/// <para>
/// A run that everybody left is out of the table at once, and a finished one is never joined, so a
/// later caller starts afresh rather than inheriting its failure or its cancellation.
/// </para>
/// </remarks>
public sealed class ContentFetchGate : IContentFetchGate
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Store, string Hash), Run> _runs = [];


    public async Task RunAsync(
        string storeRoot,
        string hash,
        bool background,
        Func<ContentFetchContext, Task> fetch,
        IProgress<FetchedBytes>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var key = (FileSystemHelper.NormalizePathForComparison(storeRoot), hash.ToLowerInvariant());
        var waiter = new Waiter(background, progress);
        Run run;
        var started = false;

        lock (_gate)
        {
            if (_runs.TryGetValue(key, out var existing) && existing.IsFinished is false)
            {
                run = existing;
            }
            else
            {
                run = new Run();
                _runs[key] = run;
                started = true;
            }

            run.Join(waiter);
        }

        if (started)
        {
            var context = new ContentFetchContext(run.Priority, run, run.Cancellation.Token);

            // Started outside the lock, and on the thread pool so a fetch that runs synchronously for
            // a while cannot hold up the caller that happened to start it.
            run.Start(Task.Run(() => fetch(context), CancellationToken.None));
        }

        try
        {
            await (await run.Started).WaitAsync(cancellationToken);
        }
        finally
        {
            Leave(key, run, waiter);
        }
    }


    /// <summary>
    /// Takes the caller off the run, and the run out of the table once nobody waits on it - cancelled
    /// where it is still going.
    /// </summary>
    private void Leave((string, string) key, Run run, Waiter waiter)
    {
        bool empty;

        lock (_gate)
        {
            empty = run.Leave(waiter);

            if (empty && _runs.TryGetValue(key, out var current) && current == run)
            {
                _runs.Remove(key);
            }
        }

        if (empty && run.IsFinished is false)
        {
            run.Cancellation.Cancel();
        }
    }


    private sealed class Waiter(bool background, IProgress<FetchedBytes>? progress)
    {
        public bool Background { get; } = background;
        public IProgress<FetchedBytes>? Progress { get; } = progress;
    }

    /// <summary>One fetch, and who is waiting on it.</summary>
    private sealed class Run : IProgress<FetchedBytes>
    {
        private readonly Lock _lock = new();
        private readonly List<Waiter> _waiters = [];
        private readonly TaskCompletionSource<Task> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);


        public TransferPriority Priority { get; } = TransferPriority.Adjustable(background: true);

        // Never disposed: the fetch may still be reading the token after the last caller left.
        public CancellationTokenSource Cancellation { get; } = new();

        /// <summary>The fetch, once the caller that created the run has started it.</summary>
        public Task<Task> Started => _started.Task;

        public bool IsFinished => _started.Task.IsCompletedSuccessfully && _started.Task.Result.IsCompleted;


        public void Start(Task fetch) => _started.TrySetResult(fetch);

        public void Join(Waiter waiter)
        {
            lock (_lock)
            {
                _waiters.Add(waiter);
                Priority.Set(_waiters.All(x => x.Background));
            }
        }

        /// <returns>Whether nobody is waiting any more.</returns>
        public bool Leave(Waiter waiter)
        {
            lock (_lock)
            {
                _waiters.Remove(waiter);

                if (_waiters.Count == 0)
                {
                    return true;
                }

                Priority.Set(_waiters.All(x => x.Background));

                return false;
            }
        }

        public void Report(FetchedBytes value)
        {
            Waiter[] waiters;

            lock (_lock)
            {
                waiters = [.. _waiters];
            }

            foreach (var waiter in waiters)
            {
                waiter.Progress?.Report(value);
            }
        }
    }
}
