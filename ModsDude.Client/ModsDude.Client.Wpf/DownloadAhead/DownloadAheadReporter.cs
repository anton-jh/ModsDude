using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Sync.DownloadAhead;
using ModsDude.Client.Core.Transfers;
using ModsDude.Client.Wpf.Mods;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Notices;

namespace ModsDude.Client.Wpf.DownloadAhead;

/// <inheritdoc cref="IDownloadAheadReporter"/>
/// <remarks>
/// <para>
/// Owns the service's lifetime: starting this starts it, and disposing this stops it.
/// </para>
/// <para>
/// <b>Cancel holds the revision back</b> until the targets change, rather than turning downloading
/// ahead off. What was stored stays stored.
/// </para>
/// <para>
/// <b>Redrawn at most four times a second.</b> The service says something changed for every slice of
/// every file.
/// </para>
/// </remarks>
public sealed class DownloadAheadReporter(
    IDownloadAheadService service,
    IBackgroundTaskReporter backgroundTasks,
    IBackgroundProblemReporter problems,
    IModMetadataBackfillRunner metadataBackfill,
    TimeProvider time)
    : IDownloadAheadReporter
{
    private static readonly TimeSpan _redrawInterval = TimeSpan.FromMilliseconds(250);

    private readonly Lock _lock = new();
    private readonly Dictionary<DownloadAheadKey, IBackgroundTask> _tasks = [];
    private ITimer? _redraw;
    private bool _disposed;


    public void Start()
    {
        service.Changed += OnChanged;
        service.Start();
    }

    public void Dispose()
    {
        service.Changed -= OnChanged;
        service.Dispose();

        lock (_lock)
        {
            _disposed = true;
            _redraw?.Dispose();

            foreach (var task in _tasks.Values)
            {
                task.Dispose();
            }

            _tasks.Clear();
        }
    }


    private void OnChanged(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (_disposed || _redraw is not null)
            {
                return;
            }

            // Not flowed: the strip nests a task begun inside another's async flow under it, and this
            // belongs to no gesture.
            using (ExecutionContext.SuppressFlow())
            {
                _redraw = time.CreateTimer(_ => Redraw(), null, _redrawInterval, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void Redraw()
    {
        var progress = service.Progress;
        var finished = false;

        lock (_lock)
        {
            _redraw?.Dispose();
            _redraw = null;

            if (_disposed)
            {
                return;
            }

            foreach (var key in _tasks.Keys.Where(x => progress.All(entry => entry.Key != x)).ToList())
            {
                _tasks[key].Dispose();
                _tasks.Remove(key);
                finished = true;
            }

            foreach (var entry in progress)
            {
                if (_tasks.TryGetValue(entry.Key, out var task) is false)
                {
                    var key = entry.Key;

                    using (ExecutionContext.SuppressFlow())
                    {
                        task = backgroundTasks.Begin($"Downloading ahead for '{entry.ProfileName}'", cancel: () => service.HoldBack(key));
                    }

                    task.DeclareTransfers(TransferDirection.Download);
                    _tasks[key] = task;
                }

                task.Report(
                    $"{entry.Completed} of {entry.Total} files",
                    entry.BytesTransferred,
                    entry.TotalBytes,
                    ByteSize.Describe(entry.BytesTransferred, entry.TotalBytes));
            }
        }

        problems.SetCount(BackgroundProblem.DownloadAhead, service.FailedFiles);

        if (finished)
        {
            // Whatever reached the stores may be a version still to tag.
            metadataBackfill.Request();
        }
    }
}
