using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Notices;
using ModsDude.Client.Core.Storage;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Modals;
using System.Windows;

namespace ModsDude.Client.Wpf.Storage;

/// <summary>
/// One store's usage: measured when the page opens and again shortly after anything changes it.
/// Everything shown derives from the last report.
/// </summary>
public sealed partial class StoreUsageViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan _settleDelay = TimeSpan.FromSeconds(1);

    private readonly IStoreUsageService _usage;
    private readonly IBackgroundTaskReporter _backgroundTasks;
    private readonly IErrorReporter _errors;
    private readonly TimeProvider _time;
    private readonly LatestLoad _load;
    private readonly CancellationTokenSource _disposed = new();
    private readonly HashSet<StoreUsageBucket> _expanded = [];
    private CancellationTokenSource? _pending;


    public StoreUsageViewModel(
        ContentStore store,
        IStoreUsageService usage,
        IBackgroundTaskReporter backgroundTasks,
        IErrorReporter errors,
        TimeProvider time,
        ILogger logger)
    {
        Store = store;
        _usage = usage;
        _backgroundTasks = backgroundTasks;
        _errors = errors;
        _time = time;
        _load = new LatestLoad(x => IsMeasuring = x, logger, _disposed.Token);
    }


    public ContentStore Store { get; }

    public string VolumeRoot => Store.VolumeRoot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMeasured))]
    [NotifyPropertyChangedFor(nameof(Rows))]
    [NotifyPropertyChangedFor(nameof(Facts))]
    [NotifyPropertyChangedFor(nameof(HasQuarantine))]
    [NotifyPropertyChangedFor(nameof(CanFreeUnused))]
    [NotifyPropertyChangedFor(nameof(FreeUnusedLabel))]
    [NotifyPropertyChangedFor(nameof(NeededWidth))]
    [NotifyPropertyChangedFor(nameof(UnusedWidth))]
    [NotifyPropertyChangedFor(nameof(RoomWidth))]
    private StoreUsageReport? _report;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isMeasuring;

    /// <summary>An action on this store is running; its other actions are disabled until it ends.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFreeUnused))]
    [NotifyPropertyChangedFor(nameof(CanAct))]
    private bool _isBusy;

    public bool IsMeasured => Report is not null;

    public string StatusText => IsMeasuring ? "Measuring…" : string.Empty;

    public bool CanAct => IsBusy is false;

    public IReadOnlyList<StoreUsageRowViewModel> Rows => [.. (Report?.Rows ?? []).Select(x => new StoreUsageRowViewModel(x, _expanded))];

    public IReadOnlyList<NoticeFact> Facts => Report is not StoreUsageReport report
        ? [new NoticeFact("Folder", Store.RootPath)]
        : [.. DescribeFacts(report)];

    public bool HasQuarantine => Report?.Scan.QuarantineBytes > 0;

    public bool CanFreeUnused => IsBusy is false && Report is { IsAttributed: true } report && (report.UnusedBytes > 0 || report.Scan.TemporaryBytes > 0);

    public string FreeUnusedLabel => Report is { UnusedBytes: > 0 } report
        ? $"Free {ByteSize.Describe(report.UnusedBytes)}"
        : "Free unused space";

    // The bar: what is needed, what is unused, and the room left under the limit, as shares of
    // whichever is larger of the limit and what the store alone holds.
    public GridLength NeededWidth => Share(Report is { } report ? report.Scan.OwnBytes - report.UnusedBytes : 0);

    public GridLength UnusedWidth => Share(Report?.UnusedBytes ?? 0);

    public GridLength RoomWidth => Share(Report is { } report ? Math.Max(0, report.MaxSizeBytes - report.Scan.OwnBytes) : 1);


    /// <summary>Measures now, replacing any measurement still running.</summary>
    public Task MeasureAsync()
    {
        CancelPending();

        return _load.RunAsync(
            MeasureWithProgressAsync,
            report => Report = report,
            exception => _errors.ShowAsync(exception, $"measuring the store on {VolumeRoot}"));
    }

    /// <summary>
    /// Measures once things have been quiet for a moment, so a burst of changes such as an apply
    /// fetching files costs one measurement. Callable from any thread.
    /// </summary>
    public void MeasureSoon()
    {
        // Owned here: MeasureAsync reports its own failures, and a cancelled wait just ends.
        _ = Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            CancelPending();

            var pending = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
            _pending = pending;

            try
            {
                await Task.Delay(_settleDelay, _time, pending.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await MeasureAsync();
        });
    }

    public void Dispose()
    {
        CancelPending();
        _disposed.Cancel();
        _disposed.Dispose();
    }


    private async Task<StoreUsageReport> MeasureWithProgressAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var task = _backgroundTasks.Begin($"Measuring the store on {VolumeRoot}", cancel: stop.Cancel);

        var progress = new Progress<ContentStoreScanProgress>(x => task.Report(
            null,
            x.FoldersScanned,
            x.TotalFolders,
            $"{x.FoldersScanned} of {x.TotalFolders} folders"));

        return await _usage.MeasureAsync(Store, progress, stop.Token);
    }

    private void CancelPending()
    {
        _pending?.Cancel();
        _pending = null;
    }

    private GridLength Share(long bytes)
    {
        var whole = Report is { } report ? Math.Max(report.MaxSizeBytes, report.Scan.OwnBytes) : 1;

        return new GridLength(whole <= 0 ? 0 : Math.Max(0, bytes) / (double)whole, GridUnitType.Star);
    }

    private IEnumerable<NoticeFact> DescribeFacts(StoreUsageReport report)
    {
        yield return new NoticeFact("Folder", Store.RootPath);
        yield return new NoticeFact("Limit", ByteSize.Describe(report.MaxSizeBytes));
        yield return new NoticeFact("Store's own", ByteSize.Describe(report.Scan.OwnBytes));
        yield return new NoticeFact("Shared with mod folders", ByteSize.Describe(report.Scan.SharedBytes));

        if (report.IsAttributed)
        {
            yield return new NoticeFact("Unused", ByteSize.Describe(report.UnusedBytes));
        }

        yield return new NoticeFact(
            "Next sweep",
            report.Eviction.IsOverLimit
                ? $"Frees {ByteSize.Describe(report.Eviction.BytesFreed)} in {report.Eviction.Evict.Count:N0} files"
                : $"Nothing, {ByteSize.Describe(report.MaxSizeBytes - report.Scan.OwnBytes)} below the limit");

        if (report.Scan.TemporaryBytes > 0)
        {
            yield return new NoticeFact("Temporary files", ByteSize.Describe(report.Scan.TemporaryBytes));
        }

        if (report.Scan.QuarantineBytes > 0)
        {
            yield return new NoticeFact("Rescued files", $"{ByteSize.Describe(report.Scan.QuarantineBytes)} · not in any repo");
        }
    }
}
