using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.Repos;
using ModsDude.Client.Core.Sessions;
using ModsDude.Client.Core.Stores;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;

namespace ModsDude.Client.Wpf.Mods;

/// <summary>
/// One run at a time, bound to the session, and shown in the progress strip only when there is
/// something to read. Cancel in the strip stops the run in progress; a later request starts again.
/// </summary>
public sealed class ModMetadataBackfillRunner(
    IModMetadataBackfill backfill,
    IRepoStore repoStore,
    IStoreDispatcher dispatcher,
    IBackgroundTaskReporter backgroundTasks,
    ISessionWork session,
    ILogger<ModMetadataBackfillRunner> logger)
    : IModMetadataBackfillRunner
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _run = Task.CompletedTask;
    private bool _running;
    private bool _owed;
    private bool _disposed;


    /// <summary>The run in progress, or a completed task when there is none. Never faults.</summary>
    internal Task Current
    {
        get
        {
            lock (_lock)
            {
                return _run;
            }
        }
    }


    public void Request()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_running)
            {
                _owed = true;

                return;
            }

            _running = true;

            // Without the caller's context, so the run is a task of its own in the strip rather than
            // a step of whatever requested it - an apply, say.
            using (ExecutionContext.SuppressFlow())
            {
                _run = Task.Run(RunAsync, CancellationToken.None);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _stopping.Cancel();
        _stopping.Dispose();
    }


    private async Task RunAsync()
    {
        do
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, session.Stopping);

            try
            {
                await RunOnceAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                logger.LogDebug("The metadata backfill was stopped.");
            }
            catch (Exception exception)
            {
                // Whatever was not tagged stays at its old revision, and the next request plans it again.
                logger.LogWarning(exception, "Could not finish updating missing mod metadata.");
            }
        }
        while (TakeOwedRun());
    }

    private async Task RunOnceAsync(CancellationTokenSource stop)
    {
        var repos = await SnapshotReposAsync();
        var items = await backfill.PlanAsync(repos, stop.Token);

        if (items.Count == 0)
        {
            return;
        }

        logger.LogInformation("Updating the metadata of {Count} mod versions.", items.Count);

        using var task = backgroundTasks.Begin("Updating missing mod details", cancel: stop.Cancel);

        var progress = new InlineProgress<ModMetadataBackfillProgress>(x => task.Report(x.RepoName, x.Completed, x.Total));

        await backfill.RunAsync(items, progress, stop.Token);
    }

    /// <summary>On the UI thread, which owns the repo list.</summary>
    private async Task<IReadOnlyList<ModMetadataBackfillRepo>> SnapshotReposAsync()
    {
        IReadOnlyList<ModMetadataBackfillRepo> repos = [];

        await dispatcher.InvokeAsync(() => repos = [.. repoStore.Repos.Select(x => new ModMetadataBackfillRepo(
            x.Id,
            x.Name,
            x.MembershipLevel,
            x.Adapter.GetBaseCapabilityAdapterFactory<IBaseModAdapter>()?.Invoke()))]);

        return repos;
    }

    private bool TakeOwedRun()
    {
        lock (_lock)
        {
            _running = _owed && _disposed is false;
            _owed = false;

            return _running;
        }
    }
}
